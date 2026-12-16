using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using SqlSugar;
using web_core_V2.Application.System.Dto;
using web_core_V2.Core.Common.Attributes;
using web_core_V2.Core.Common;
using web_core_V2.Core.Common.Exceptions;
using web_core_V2.Core.Common.Results;
using web_core_V2.Core.Domain.Constants;
using web_core_V2.Core.Domain.Entities;
using web_core_V2.Core.Domain.Enums;
using web_core_V2.Core.Infrastructure.Repositories;
using web_core_V2.Core.Infrastructure.Support;

namespace web_core_V2.Application.System;

/// <summary>系统管理服务（doc 3）</summary>
[ApiDescriptionSettings("Default")]
[Authorize]
public sealed class SystemAppService : ISystemAppService, IDynamicApiController, IScoped
{
    private readonly IRepository<OperationLog> _operationLogRepo;
    private readonly IRepository<Parent> _parentRepo;
    private readonly IRepository<SysRole> _sysRoleRepo;
    private readonly IRepository<SysRoleMenu> _sysRoleMenuRepo;
    private readonly IRepository<SysRolePermission> _sysRolePermissionRepo;
    private readonly IRepository<SysTenant> _sysTenantRepo;
    private readonly IRepository<SysUser> _sysUserRepo;
    private readonly IRepository<SysUserRole> _sysUserRoleRepo;
    private readonly IMemoryCache? _memoryCache;

    public SystemAppService(
        IRepository<OperationLog> operationLogRepo,
        IRepository<Parent> parentRepo,
        IRepository<SysRole> sysRoleRepo,
        IRepository<SysRoleMenu> sysRoleMenuRepo,
        IRepository<SysRolePermission> sysRolePermissionRepo,
        IRepository<SysTenant> sysTenantRepo,
        IRepository<SysUser> sysUserRepo,
        IRepository<SysUserRole> sysUserRoleRepo,
        IMemoryCache? memoryCache = null)
    {
        _operationLogRepo = operationLogRepo;
        _parentRepo = parentRepo;
        _sysRoleRepo = sysRoleRepo;
        _sysRoleMenuRepo = sysRoleMenuRepo;
        _sysRolePermissionRepo = sysRolePermissionRepo;
        _sysTenantRepo = sysTenantRepo;
        _sysUserRepo = sysUserRepo;
        _sysUserRoleRepo = sysUserRoleRepo;
        _memoryCache = memoryCache;

    }

    [Route("/api/system/users")]
    [RequireMenu("system.users")]
    [HttpGet]
    public async Task<PagedResult<UserListDto>> GetUsersAsync([FromQuery] UserQueryInput query)
    {

        RefAsync<int> total = 0;

        var items = await _sysUserRepo.AsQueryable()
            .LeftJoin<Parent>((u, p) => p.UserId == u.Id && p.IsDeleted == false)
            .Where((u, p) => u.TenantId == CurrentUser.TenantId && u.IsDeleted == false)
            .WhereIF(!string.IsNullOrWhiteSpace(query.Keyword),
                (u, p) => u.Nickname.Contains(query.Keyword!) || (u.Mobile != null && u.Mobile.Contains(query.Keyword!)))
            .WhereIF(query.UserType.HasValue, (u, p) => u.UserType == query.UserType!.Value)
            .WhereIF(query.Status.HasValue, (u, p) => u.Status == query.Status!.Value)
            .OrderByDescending((u, p) => u.CreatedTime)
            .Select((u, p) => new UserListDto
            {
                Id = u.Id,
                TenantId = u.TenantId,
                Nickname = u.Nickname,
                Mobile = u.Mobile,
                AvatarUrl = u.AvatarUrl,
                UserType = u.UserType,
                Status = u.Status,
                LastLoginTime = u.LastLoginTime,
                CreatedTime = u.CreatedTime,
                RelationDefault = p.RelationDefault
            })
            .ToPageListAsync(query.Page, query.Take, total);

        if (items.Count > 0)
        {
            var userIds = items.Select(x => x.Id).ToList();
            var db = _sysUserRepo.AsSugarClient();
            var tid = CurrentUser.TenantId;

            var roles = await _sysUserRoleRepo.AsQueryable()
                .InnerJoin<SysRole>((ur, r) => ur.RoleId == r.Id)
                .Where((ur, r) => userIds.Contains(ur.UserId))
                .Select((ur, r) => new { ur.UserId, r.RoleCode })
                .ToListAsync();

            // 批量关联老师与学生档案补齐真实性别（1=男，2=女），家长按默认称谓推断性别
            var teacherGenders = await db.Queryable<Teacher>()
                .Where(t => t.TenantId == tid && t.IsDeleted == false && userIds.Contains(t.UserId) && t.Gender > 0)
                .Select(t => new { t.UserId, t.Gender })
                .ToListAsync();
            var studentGenders = await db.Queryable<Student>()
                .Where(s => s.TenantId == tid && s.IsDeleted == false && s.UserId != null && userIds.Contains(s.UserId.Value) && s.Gender > 0)
                .Select(s => new { UserId = s.UserId!.Value, s.Gender })
                .ToListAsync();

            var teacherGenderMap = teacherGenders.GroupBy(x => x.UserId).ToDictionary(g => g.Key, g => g.First().Gender);
            var studentGenderMap = studentGenders.GroupBy(x => x.UserId).ToDictionary(g => g.Key, g => g.First().Gender);

            foreach (var item in items)
            {
                item.Roles = roles.Where(x => x.UserId == item.Id).Select(x => x.RoleCode).ToList();
                if (teacherGenderMap.TryGetValue(item.Id, out var tg))
                {
                    item.Gender = tg;
                }
                else if (studentGenderMap.TryGetValue(item.Id, out var sg))
                {
                    item.Gender = sg;
                }
                else if (!string.IsNullOrWhiteSpace(item.RelationDefault))
                {
                    var rel = item.RelationDefault.Trim();
                    if (rel.Contains('母') || rel.Contains('妈') || rel.Contains('奶') || rel.Contains('姥') || rel.Contains('姨') || rel.Contains('姐') || rel.Contains('姑') || rel.Contains('女'))
                    {
                        item.Gender = 2;
                    }
                    else if (rel.Contains('父') || rel.Contains('爸') || rel.Contains('爷') || rel.Contains('公') || rel.Contains('叔') || rel.Contains('伯') || rel.Contains('舅') || rel.Contains('哥') || rel.Contains('男'))
                    {
                        item.Gender = 1;
                    }
                }
            }
        }

        return new PagedResult<UserListDto>
        {
            Items = items,
            Page = query.Page,
            PageSize = query.Take,
            Total = total.Value
        };
    }

    /// <summary>家长档案默认关系的合法值（新增/编辑用户的「父亲/母亲」下拉）</summary>
    private static readonly string[] ParentRelations = ["父亲", "母亲"];

    /// <summary>新建用户：初始密码取全局默认值（演示环境用微信登录，密码仅作兜底），
    /// 并按身份自动挂默认角色；家长身份同步建家长档案（默认关系 = 父亲/母亲）。</summary>
    [Route("/api/system/users")]
    [RequireMenu("system.users")]
    [HttpPost]
    [OperationLog("System", "CreateUser")]
    public async Task<long> CreateUserAsync([FromBody] SysUserInput input)
    {
        if (AppConstants.IsBuiltInAdmin(input.Nickname, input.Mobile))
        {
            throw BusinessException.Param("admin 为系统内置保留账号，不能重复创建");
        }

        if (!CurrentUser.IsSuperAdmin && (UserType)input.UserType == UserType.SuperAdmin)
        {
            throw BusinessException.Forbidden("仅超级管理员可创建超级管理员账号");
        }

        await EnsureMobileAvailableAsync(input.Mobile);
        var relation = NormalizeRelation(input.UserType, input.RelationDefault);
        var now = DateTime.UtcNow;

        var user = new SysUser
        {
            Nickname = input.Nickname.Trim(),
            Mobile = input.Mobile,
            UserType = input.UserType,
            PasswordHash = Auth.AuthAppService.Hash(AppConstants.DefaultPassword),
            Status = input.Status
        };
        CurrentUser.FillCreate(user, CurrentUser.TenantId, CurrentUser.UserId);
        var userId = await _sysUserRepo.Insertable(user).ExecuteReturnBigIdentityAsync();

        await AssignDefaultRoleAsync(userId, (UserType)input.UserType, now);

        if ((UserType)input.UserType == UserType.Parent)
        {
            await UpsertParentProfileAsync(userId, input.Nickname.Trim(), input.Mobile, relation);
        }

        return userId;
    }

    /// <summary>编辑用户：基本字段 + 家长身份时同步家长档案的默认关系。
    /// 身份从家长改为其他类型时保留旧档案（含绑定关系），不做破坏性删除。</summary>
    [Route("/api/system/users/{id:long}")]
    [RequireMenu("system.users")]
    [HttpPut]
    [OperationLog("System", "UpdateUser")]
    public async Task<long> UpdateUserApiAsync(long id, [FromBody] SysUserInput input)
    {

        var user = await _sysUserRepo.AsQueryable()
            .Where(x => x.Id == id && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("用户不存在");

        if (AppConstants.IsBuiltInAdmin(user.Nickname, user.Mobile))
        {
            throw BusinessException.Forbidden("内置管理员账号 admin 不允许修改或停用");
        }

        if (AppConstants.IsBuiltInAdmin(input.Nickname, input.Mobile))
        {
            throw BusinessException.Param("admin 为系统内置保留账号，不允许占用");
        }

        if (!CurrentUser.IsSuperAdmin &&
            ((UserType)user.UserType == UserType.SuperAdmin || (UserType)input.UserType == UserType.SuperAdmin))
        {
            throw BusinessException.Forbidden("仅超级管理员可修改或设置超级管理员账号");
        }

        await EnsureMobileAvailableAsync(input.Mobile, excludeUserId: id);
        var relation = NormalizeRelation(input.UserType, input.RelationDefault);

        user.Nickname = input.Nickname.Trim();
        user.Mobile = input.Mobile;
        user.UserType = input.UserType;
        user.Status = input.Status;
        CurrentUser.FillUpdate(user, CurrentUser.UserId);
        await _sysUserRepo.Updateable(user)
            .UpdateColumns(x => new { x.Nickname, x.Mobile, x.UserType, x.Status, x.UpdatedTime, x.UpdatedUserId })
            .ExecuteCommandAsync();

        if ((UserType)input.UserType == UserType.Parent)
        {
            await UpsertParentProfileAsync(id, input.Nickname.Trim(), input.Mobile, relation);
        }
            return id;
    }

    /** 手机号在同租户内必须唯一：登录按「手机号 + 密码哈希」匹配，重复会让登录命中错人 */
    private async Task EnsureMobileAvailableAsync(string? mobile, long? excludeUserId = null)
    {
        if (string.IsNullOrWhiteSpace(mobile))
        {
            return;
        }

        var exists = await _sysUserRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.IsDeleted == false && x.Mobile == mobile)
            .WhereIF(excludeUserId.HasValue, x => x.Id != excludeUserId!.Value)
            .AnyAsync();

        if (exists)
        {
            throw BusinessException.Param("该手机号已被其他用户使用");
        }
    }

    /** 家长默认关系白名单：仅支持「父亲 / 母亲」，非家长身份忽略该字段 */
    private static string NormalizeRelation(int userType, string? relation)
    {
        if ((UserType)userType != UserType.Parent)
        {
            return relation ?? string.Empty;
        }

        if (string.IsNullOrWhiteSpace(relation))
        {
            return ParentRelations[0];
        }

        return ParentRelations.Contains(relation)
            ? relation
            : throw BusinessException.Param("家长默认关系仅支持「父亲」或「母亲」");
    }

    /** 按身份自动挂默认角色（与老师/家长档案创建链路同一模式），角色缺失时静默跳过 */
    private async Task AssignDefaultRoleAsync(long userId, UserType type, DateTime now)
    {
        var roleCode = type switch
        {
            UserType.SuperAdmin => AppConstants.Role.SuperAdmin,
            UserType.TenantAdmin => AppConstants.Role.TenantAdmin,
            UserType.Teacher => AppConstants.Role.Teacher,
            UserType.Student => AppConstants.Role.Student,
            UserType.Parent => AppConstants.Role.Parent,
            _ => null
        };

        if (roleCode is null)
        {
            return;
        }

        var role = await _sysRoleRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.RoleCode == roleCode)
            .FirstAsync();

        if (role is null)
        {
            return;
        }

        await _sysUserRoleRepo.Insertable(new SysUserRole
        {
            TenantId = CurrentUser.TenantId,
            UserId = userId,
            RoleId = role.Id,
            CreatedTime = now
        }).ExecuteCommandAsync();
    }

    /** 家长档案同步：不存在则创建（家长管理页可见），存在则同步姓名/手机/默认关系 */
    private async Task UpsertParentProfileAsync(long userId, string realName, string? mobile, string relation)
    {
        var profile = await _parentRepo.AsQueryable()
            .Where(x => x.UserId == userId && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync();

        if (profile is null)
        {
            var entity = new Parent
            {
                UserId = userId,
                RealName = realName,
                Mobile = mobile,
                RelationDefault = relation
            };
            CurrentUser.FillCreate(entity, CurrentUser.TenantId, CurrentUser.UserId);
            entity.Id = await _parentRepo.Insertable(entity).ExecuteReturnBigIdentityAsync();
            return;
        }

        profile.RealName = realName;
        profile.Mobile = mobile;
        profile.RelationDefault = relation;
        CurrentUser.FillUpdate(profile, CurrentUser.UserId);
        await _parentRepo.Updateable(profile)
            .UpdateColumns(x => new { x.RealName, x.Mobile, x.RelationDefault, x.UpdatedTime, x.UpdatedUserId })
            .ExecuteCommandAsync();
    }

    [Route("/api/system/roles")]
    [HttpGet]
    [RequireMenu("system.roles", "system.users")]
    public async Task<List<RoleDto>> GetRolesAsync()
    {

        var roles = await _sysRoleRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .ToListAsync();

        var result = new List<RoleDto>();

        foreach (var role in roles)
        {
            var permissions = await _sysRolePermissionRepo.AsQueryable()
                .InnerJoin<SysPermission>((rp, p) => rp.PermissionId == p.Id)
                .Where((rp, p) => rp.RoleId == role.Id)
                .Select((rp, p) => p.PermissionCode)
                .ToListAsync();

            result.Add(new RoleDto
            {
                Id = role.Id,
                RoleCode = role.RoleCode,
                RoleName = role.RoleName,
                Status = role.Status,
                Description = role.Description,
                Permissions = permissions
            });
        }

        return result;
    }

    /// <summary>新增角色：编码/名称同租户唯一，创建后可在角色页继续配置可见菜单</summary>
    [Route("/api/system/roles")]
    [HttpPost]
    [RequireMenu("system.roles")]
    [OperationLog("System", "CreateRole")]
    public async Task<long> CreateRoleAsync([FromBody] RoleInput input)
    {

        var code = input.RoleCode.Trim();
        var name = input.RoleName.Trim();
        if (code.Length == 0) throw BusinessException.Param("角色编码不能为空");
        if (!CurrentUser.IsSuperAdmin &&
            string.Equals(code, AppConstants.Role.SuperAdmin, StringComparison.OrdinalIgnoreCase))
        {
            throw BusinessException.Forbidden("仅超级管理员可创建超级管理员角色");
        }
        if (name.Length == 0) throw BusinessException.Param("角色名称不能为空");
        if (code.Length > 50) throw BusinessException.Param("角色编码最长 50 个字符");
        if (name.Length > 100) throw BusinessException.Param("角色名称最长 100 个字符");

        var exists = await _sysRoleRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .Where(x => x.RoleCode == code || x.RoleName == name)
            .AnyAsync();
        if (exists) throw BusinessException.Param("角色编码或名称已存在");

        var role = new SysRole
        {
            RoleCode = code,
            RoleName = name,
            Status = input.Status,
            Description = string.IsNullOrWhiteSpace(input.Description) ? null : input.Description.Trim()
        };
        CurrentUser.FillCreate(role, CurrentUser.TenantId, CurrentUser.UserId);
        return await _sysRoleRepo.Insertable(role).ExecuteReturnBigIdentityAsync();
    }

    /// <summary>编辑角色：允许修改角色名称、描述与状态；系统内置角色编码受保护不可修改，SUPER_ADMIN 不可停用</summary>
    [Route("/api/system/roles/{id:long}")]
    [HttpPut]
    [RequireMenu("system.roles")]
    [OperationLog("System", "UpdateRole")]
    public async Task<long> UpdateRoleAsync(long id, [FromBody] RoleInput input)
    {
        var role = await _sysRoleRepo.AsQueryable()
            .Where(x => x.Id == id && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("角色不存在");

        var name = input.RoleName.Trim();
        if (name.Length == 0) throw BusinessException.Param("角色名称不能为空");
        if (name.Length > 100) throw BusinessException.Param("角色名称最长 100 个字符");

        var builtInCodes = new[]
        {
            AppConstants.Role.SuperAdmin,
            AppConstants.Role.TenantAdmin,
            AppConstants.Role.Teacher,
            AppConstants.Role.Student,
            AppConstants.Role.Parent
        };
        var isBuiltIn = builtInCodes.Contains(role.RoleCode, StringComparer.OrdinalIgnoreCase);

        var newCode = string.IsNullOrWhiteSpace(input.RoleCode) ? role.RoleCode : input.RoleCode.Trim();
        if (isBuiltIn && !string.Equals(newCode, role.RoleCode, StringComparison.OrdinalIgnoreCase))
        {
            throw BusinessException.Param("系统内置角色编码受保护，不能修改");
        }
        if (string.Equals(role.RoleCode, AppConstants.Role.SuperAdmin, StringComparison.OrdinalIgnoreCase) &&
            input.Status != (int)CommonStatus.Enabled)
        {
            throw BusinessException.Forbidden("超级管理员角色不允许停用");
        }
        if (!CurrentUser.IsSuperAdmin &&
            string.Equals(newCode, AppConstants.Role.SuperAdmin, StringComparison.OrdinalIgnoreCase))
        {
            throw BusinessException.Forbidden("仅超级管理员可设置超级管理员角色编码");
        }

        var dup = await _sysRoleRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.IsDeleted == false && x.Id != id)
            .Where(x => x.RoleCode == newCode || x.RoleName == name)
            .AnyAsync();
        if (dup) throw BusinessException.Param("角色编码或名称已存在");

        role.RoleCode = newCode;
        role.RoleName = name;
        role.Status = input.Status;
        role.Description = string.IsNullOrWhiteSpace(input.Description) ? null : input.Description.Trim();
        CurrentUser.FillUpdate(role, CurrentUser.UserId);

        await _sysRoleRepo.Updateable(role)
            .UpdateColumns(x => new { x.RoleCode, x.RoleName, x.Status, x.Description, x.UpdatedTime, x.UpdatedUserId })
            .ExecuteCommandAsync();

        return id;
    }

    [Route("/api/system/users/{userId:long}/roles")]
    [RequireMenu("system.users")]
    [HttpPost]
    [OperationLog("System", "AssignRoles")]
    public async Task<bool> AssignRolesAsync(long userId, [FromBody] AssignRoleInput input)
    {
        var user = await _sysUserRepo.AsQueryable()
            .Where(x => x.Id == userId && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("用户不存在");

        if (AppConstants.IsBuiltInAdmin(user.Nickname, user.Mobile))
        {
            throw BusinessException.Forbidden("内置管理员账号 admin 的角色受系统保护，不允许变更");
        }

        if (!CurrentUser.IsSuperAdmin && (UserType)user.UserType == UserType.SuperAdmin)
        {
            throw BusinessException.Forbidden("无权修改超级管理员的角色");
        }

        var distinctRoleIds = (input.RoleIds ?? []).Distinct().ToList();
        if (distinctRoleIds.Count > 0)
        {
            var validRoles = await _sysRoleRepo.AsQueryable()
                .Where(x => x.TenantId == CurrentUser.TenantId && x.IsDeleted == false && distinctRoleIds.Contains(x.Id))
                .ToListAsync();

            if (validRoles.Count != distinctRoleIds.Count)
            {
                throw BusinessException.Forbidden("包含不存在或非本租户的角色，无法分配");
            }

            if (!CurrentUser.IsSuperAdmin &&
                validRoles.Any(r => string.Equals(r.RoleCode, AppConstants.Role.SuperAdmin, StringComparison.OrdinalIgnoreCase)))
            {
                throw BusinessException.Forbidden("仅超级管理员可分配超级管理员角色");
            }
        }

        var tran = await _sysUserRoleRepo.AsSugarClient().Ado.UseTranAsync(async () =>
        {
            await _sysUserRoleRepo.Deleteable()
                .Where(x => x.UserId == userId && x.TenantId == CurrentUser.TenantId)
                .ExecuteCommandAsync();

            if (distinctRoleIds.Count > 0)
            {
                var now = DateTime.UtcNow;
                var rows = distinctRoleIds.Select(roleId => new SysUserRole
                {
                    TenantId = CurrentUser.TenantId,
                    UserId = userId,
                    RoleId = roleId,
                    CreatedTime = now
                }).ToList();
                await _sysUserRoleRepo.Insertable(rows).ExecuteCommandAsync();
            }
        });

        if (!tran.IsSuccess)
        {
            throw tran.ErrorException ?? BusinessException.Internal("分配角色失败");
        }

        return true;
    }

    /// <summary>删除用户（软删；内置管理员 admin 禁止删除）</summary>
    [Route("/api/system/users/{id:long}")]
    [RequireMenu("system.users")]
    [HttpDelete]
    [OperationLog("System", "DeleteUser")]
    public async Task<bool> DeleteUserAsync(long id)
    {
        var user = await _sysUserRepo.AsQueryable()
            .Where(x => x.Id == id && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("用户不存在");

        if (AppConstants.IsBuiltInAdmin(user.Nickname, user.Mobile))
        {
            throw BusinessException.Forbidden("内置管理员账号 admin 不允许删除");
        }

        if (!CurrentUser.IsSuperAdmin && (UserType)user.UserType == UserType.SuperAdmin)
        {
            throw BusinessException.Forbidden("仅超级管理员可删除超级管理员账号");
        }

        user.IsDeleted = true;
        user.Status = (int)CommonStatus.Disabled;
        CurrentUser.FillUpdate(user, CurrentUser.UserId);
        await _sysUserRepo.Updateable(user)
            .UpdateColumns(x => new { x.IsDeleted, x.Status, x.UpdatedTime, x.UpdatedUserId })
            .ExecuteCommandAsync();
        return true;
    }

    [Route("/api/system/operation-logs")]
    [RequireMenu("system.logs")]
    [HttpGet]
    public async Task<PagedResult<OperationLogDto>> GetLogsAsync([FromQuery] OperationLogQueryInput query)
    {

        RefAsync<int> total = 0;

        var kw = query.Keyword?.Trim();
        var expandedTerms = string.IsNullOrWhiteSpace(kw)
            ? new List<string>()
            : OperationLogLocalizer.ExpandSearchTerms(kw);

        var items = await _operationLogRepo.AsQueryable()
            .LeftJoin<SysUser>((l, u) => l.UserId == u.Id)
            .Where((l, u) => l.TenantId == CurrentUser.TenantId)
            .WhereIF(!string.IsNullOrWhiteSpace(kw),
                (l, u) => l.Module.Contains(kw!) || l.Action.Contains(kw!) ||
                          expandedTerms.Contains(l.Module) || expandedTerms.Contains(l.Action) ||
                          (l.RequestPath != null && l.RequestPath.Contains(kw!)))
            .WhereIF(!string.IsNullOrWhiteSpace(query.Module), (l, u) => l.Module == query.Module)
            .WhereIF(query.Result.HasValue, (l, u) => l.Result == query.Result!.Value)
            .OrderByDescending((l, u) => l.CreatedTime)
            .Select((l, u) => new OperationLogDto
            {
                Id = l.Id,
                UserId = l.UserId,
                UserName = u.Nickname,
                Module = l.Module,
                Action = l.Action,
                BusinessType = l.BusinessType,
                BusinessId = l.BusinessId,
                RequestPath = l.RequestPath,
                RequestMethod = l.RequestMethod,
                RequestIp = l.RequestIp,
                UserAgent = l.UserAgent,
                OldValue = l.OldValue,
                NewValue = l.NewValue,
                Result = l.Result,
                ErrorMessage = l.ErrorMessage,
                CreatedTime = l.CreatedTime
            })
            .ToPageListAsync(query.Page, query.Take, total);

        // 兼容历史英文日志，返回前统一转换为中文展示
        foreach (var item in items)
        {
            item.Module = OperationLogLocalizer.TranslateModule(item.Module);
            item.Action = OperationLogLocalizer.TranslateAction(item.Action);
            if (!string.IsNullOrWhiteSpace(item.BusinessType))
            {
                item.BusinessType = OperationLogLocalizer.TranslateModule(item.BusinessType);
            }
        }

        return new PagedResult<OperationLogDto>
        {
            Items = items,
            Page = query.Page,
            PageSize = query.Take,
            Total = total.Value
        };
    }

    // ------------------------------------------------------------------
    // 菜单分配给角色（需求 4）
    // ------------------------------------------------------------------

    /// <summary>菜单目录（角色管理页左侧勾选树）</summary>
    [Route("/api/system/menus")]
    [RequireMenu("system.roles")]
    [HttpGet]
    public Task<List<MenuNodeDto>> GetMenusAsync()
    {

        var nodes = MenuCatalog.All
            .Select(x => new MenuNodeDto
            {
                Code = x.Code,
                Name = x.Name,
                Path = x.Path,
                Icon = x.Icon,
                Group = x.Group,
                GroupName = x.GroupName,
                DefaultRoles = [.. x.DefaultRoles]
            })
            .ToList();

        return Task.FromResult(nodes);
    }

    /// <summary>全部角色的菜单分配（一次拉齐，角色管理页无需 N+1 请求）</summary>
    [Route("/api/system/role-menus")]
    [RequireMenu("system.roles")]
    [HttpGet]
    public async Task<List<RoleMenuDto>> GetRoleMenusAsync()
    {

        var roles = await _sysRoleRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .OrderBy(x => x.Id)
            .Select(x => new { x.Id, x.RoleCode, x.RoleName })
            .ToListAsync();

        if (roles.Count == 0)
        {
            return [];
        }

        var roleIds = roles.Select(x => x.Id).ToList();
        var assignments = await _sysRoleMenuRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.IsDeleted == false && roleIds.Contains(x.RoleId))
            .Select(x => new { x.RoleId, x.MenuCode })
            .ToListAsync();

        return roles.Select(role =>
        {
            var mine = assignments.Where(x => x.RoleId == role.Id).Select(x => x.MenuCode).ToList();
            return new RoleMenuDto
            {
                RoleId = role.Id,
                RoleCode = role.RoleCode,
                RoleName = role.RoleName,
                Configured = mine.Count > 0,
                // 未配置时回显默认可见范围，避免角色管理页出现「全空」的误解
                MenuCodes = mine.Count > 0 ? MenuCatalog.Normalize(mine) : MenuCatalog.DefaultsFor(role.RoleCode)
            };
        }).ToList();
    }

    /// <summary>保存某角色的可见菜单</summary>
    [Route("/api/system/roles/{roleId:long}/menus")]
    [RequireMenu("system.roles")]
    [HttpPut]
    [OperationLog("System", "AssignRoleMenus")]
    public async Task<bool> AssignRoleMenusAsync(long roleId, [FromBody] AssignRoleMenuInput input)
    {

        var role = await _sysRoleRepo.AsQueryable()
            .Where(x => x.Id == roleId && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("角色不存在");

        var menuCodes = MenuCatalog.Normalize(input.MenuCodes);
        var now = DateTime.UtcNow;

        await _sysRoleMenuRepo.Deleteable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.RoleId == roleId)
            .ExecuteCommandAsync();

        if (menuCodes.Count == 0)
        {
            // 显式「不给任何菜单」：写一条哨兵记录，使该角色不再回落默认可见范围。
            // 哨兵编码不是合法菜单，因此不会被解析进可见集合。
            await _sysRoleMenuRepo.Insertable(new SysRoleMenu
            {
                TenantId = CurrentUser.TenantId,
                RoleId = roleId,
                MenuCode = SentinelMenuCode,
                CreatedTime = now,
                CreatedUserId = CurrentUser.UserId
            }).ExecuteCommandAsync();

            return true;
        }

        foreach (var code in menuCodes)
        {
            await _sysRoleMenuRepo.Insertable(new SysRoleMenu
            {
                TenantId = CurrentUser.TenantId,
                RoleId = roleId,
                MenuCode = code,
                CreatedTime = now,
                CreatedUserId = CurrentUser.UserId
            }).ExecuteCommandAsync();
        }

        _ = role;
        return true;
    }

    /// <summary>「已显式配置但一个菜单都不给」的哨兵编码（非合法菜单，解析时天然被过滤）</summary>
    private const string SentinelMenuCode = "__none__";

    #region 所属机构（租户）维护

    /// <summary>获取当前登录账号所属机构详情</summary>
    [Route("/api/system/tenant")]
    [HttpGet]
    [RequireMenu("system.tenants")]
    public async Task<TenantDto> GetCurrentTenantAsync()
    {
        var tenant = await _sysTenantRepo.AsQueryable()
            .Where(x => x.Id == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("当前所属机构不存在");

        return ToTenantDto(tenant);
    }

    /// <summary>修改当前登录账号所属机构信息（名称 / 联系人 / 联系电话）</summary>
    [Route("/api/system/tenant")]
    [HttpPut]
    [RequireMenu("system.tenants")]
    [OperationLog("System", "UpdateCurrentTenant")]
    public async Task<TenantDto> UpdateCurrentTenantAsync([FromBody] TenantInput input)
    {
        var tenant = await _sysTenantRepo.AsQueryable()
            .Where(x => x.Id == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("当前所属机构不存在");

        var name = input.TenantName.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            throw BusinessException.Param("机构名称不能为空");
        }

        tenant.TenantName = name;
        tenant.ContactName = string.IsNullOrWhiteSpace(input.ContactName) ? null : input.ContactName.Trim();
        tenant.ContactPhone = string.IsNullOrWhiteSpace(input.ContactPhone) ? null : input.ContactPhone.Trim();
        CurrentUser.FillUpdate(tenant, CurrentUser.UserId);

        await _sysTenantRepo.Updateable(tenant)
            .UpdateColumns(x => new { x.TenantName, x.ContactName, x.ContactPhone, x.UpdatedTime, x.UpdatedUserId })
            .ExecuteCommandAsync();

        return ToTenantDto(tenant);
    }

    /// <summary>机构列表：超级管理员看全部机构，普通机构管理员仅看本机构</summary>
    [Route("/api/system/tenants")]
    [HttpGet]
    [RequireMenu("system.tenants")]
    public async Task<List<TenantDto>> GetTenantsAsync([FromQuery] string? keyword = null)
    {
        var kw = keyword?.Trim();
        var stmt = _sysTenantRepo.AsQueryable()
            .Where(x => x.IsDeleted == false)
            .WhereIF(!CurrentUser.IsSuperAdmin, x => x.Id == CurrentUser.TenantId)
            .WhereIF(!string.IsNullOrWhiteSpace(kw), x =>
                x.TenantName.Contains(kw!) ||
                x.TenantCode.Contains(kw!) ||
                (x.ContactName != null && x.ContactName.Contains(kw!)) ||
                (x.ContactPhone != null && x.ContactPhone.Contains(kw!)));

        var rows = await stmt.OrderBy(x => x.Id).ToListAsync();
        return rows.Select(ToTenantDto).ToList();
    }

    /// <summary>新增机构（仅超级管理员）：自动初始化该机构的角色、菜单与初始工作室管理员账号</summary>
    [Route("/api/system/tenants")]
    [HttpPost]
    [RequireMenu("system.tenants")]
    [OperationLog("System", "CreateTenant")]
    public async Task<long> CreateTenantAsync([FromBody] TenantInput input)
    {
        CurrentUser.RequireSuperAdmin();

        var name = input.TenantName.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            throw BusinessException.Param("机构名称不能为空");
        }

        var adminMobile = (input.AdminMobile ?? input.ContactPhone)?.Trim();
        if (string.IsNullOrWhiteSpace(adminMobile))
        {
            throw BusinessException.Param("请填写工作室管理员手机号");
        }
        if (!global::System.Text.RegularExpressions.Regex.IsMatch(adminMobile, @"^1\d{10}$"))
        {
            throw BusinessException.Param("工作室管理员手机号格式不正确（需为 11 位手机号）");
        }

        var adminName = (input.AdminName ?? input.ContactName)?.Trim();
        if (string.IsNullOrWhiteSpace(adminName))
        {
            adminName = $"{name}管理员";
        }

        var code = string.IsNullOrWhiteSpace(input.TenantCode)
            ? $"ORG{DateTime.UtcNow:yyyyMMddHHmmss}"
            : input.TenantCode.Trim().ToUpperInvariant();

        var exists = await _sysTenantRepo.AsQueryable()
            .AnyAsync(x => x.IsDeleted == false && (x.TenantCode == code || x.TenantName == name));
        if (exists)
        {
            throw BusinessException.Param("机构编码或机构名称已存在");
        }

        var now = DateTime.UtcNow;
        var db = _sysTenantRepo.AsSugarClient();
        var newTenantId = 0L;

        var tran = await db.Ado.UseTranAsync(async () =>
        {
            var entity = new SysTenant
            {
                TenantCode = code,
                TenantName = name,
                ContactName = string.IsNullOrWhiteSpace(input.ContactName) ? adminName : input.ContactName.Trim(),
                ContactPhone = string.IsNullOrWhiteSpace(input.ContactPhone) ? adminMobile : input.ContactPhone.Trim(),
                Status = input.Status,
                ExpireTime = input.ExpireTime ?? DateTime.UtcNow.AddYears(5)
            };
            CurrentUser.FillCreate(entity, CurrentUser.TenantId, CurrentUser.UserId);
            newTenantId = await _sysTenantRepo.Insertable(entity).ExecuteReturnBigIdentityAsync();

            // 1. 为新机构初始化 4 套基础角色及对应权限与菜单
            var roleNames = new Dictionary<string, string>
            {
                [AppConstants.Role.TenantAdmin] = "工作室管理员",
                [AppConstants.Role.Teacher] = "老师",
                [AppConstants.Role.Student] = "学生",
                [AppConstants.Role.Parent] = "家长"
            };

            var allPermissions = await db.Queryable<SysPermission>().ToListAsync();
            long tenantAdminRoleId = 0;

            foreach (var item in roleNames)
            {
                var role = new SysRole
                {
                    TenantId = newTenantId,
                    RoleCode = item.Key,
                    RoleName = item.Value,
                    Status = (int)CommonStatus.Enabled,
                    Description = item.Value,
                    CreatedTime = now,
                    CreatedUserId = CurrentUser.UserId
                };
                role.Id = await _sysRoleRepo.Insertable(role).ExecuteReturnBigIdentityAsync();

                if (item.Key == AppConstants.Role.TenantAdmin)
                {
                    tenantAdminRoleId = role.Id;
                    foreach (var p in allPermissions)
                    {
                        await _sysRolePermissionRepo.Insertable(new SysRolePermission
                        {
                            TenantId = newTenantId,
                            RoleId = role.Id,
                            PermissionId = p.Id,
                            CreatedTime = now
                        }).ExecuteCommandAsync();
                    }
                }
                else if (item.Key == AppConstants.Role.Teacher)
                {
                    var teacherPerms = allPermissions.Where(x =>
                        x.PermissionCode.StartsWith("schedule:") ||
                        x.PermissionCode.StartsWith("student:") ||
                        x.PermissionCode.StartsWith("attendance:") ||
                        x.PermissionCode.StartsWith("homework:") ||
                        x.PermissionCode.StartsWith("study:"));
                    foreach (var p in teacherPerms)
                    {
                        await _sysRolePermissionRepo.Insertable(new SysRolePermission
                        {
                            TenantId = newTenantId,
                            RoleId = role.Id,
                            PermissionId = p.Id,
                            CreatedTime = now
                        }).ExecuteCommandAsync();
                    }
                }

                foreach (var menuCode in MenuCatalog.DefaultsFor(item.Key))
                {
                    await _sysRoleMenuRepo.Insertable(new SysRoleMenu
                    {
                        TenantId = newTenantId,
                        RoleId = role.Id,
                        MenuCode = menuCode,
                        CreatedTime = now,
                        CreatedUserId = CurrentUser.UserId
                    }).ExecuteCommandAsync();
                }
            }

            // 2. 为新机构创建初始工作室管理员账号（允许该手机号在其他机构已存在）
            var adminUser = new SysUser
            {
                TenantId = newTenantId,
                Nickname = adminName,
                Mobile = adminMobile,
                UserType = (int)UserType.TenantAdmin,
                PasswordHash = Auth.AuthAppService.Hash(AppConstants.DefaultPassword),
                Status = (int)CommonStatus.Enabled,
                CreatedTime = now,
                CreatedUserId = CurrentUser.UserId
            };
            adminUser.Id = await _sysUserRepo.Insertable(adminUser).ExecuteReturnBigIdentityAsync();

            if (tenantAdminRoleId > 0)
            {
                await _sysUserRoleRepo.Insertable(new SysUserRole
                {
                    TenantId = newTenantId,
                    UserId = adminUser.Id,
                    RoleId = tenantAdminRoleId,
                    CreatedTime = now
                }).ExecuteCommandAsync();
            }
        });

        if (!tran.IsSuccess)
        {
            throw tran.ErrorException ?? BusinessException.Internal("创建机构失败");
        }

        return newTenantId;
    }

    /// <summary>编辑机构信息（非超管仅允许编辑当前所属机构）</summary>
    [Route("/api/system/tenants/{id:long}")]
    [HttpPut]
    [RequireMenu("system.tenants")]
    [OperationLog("System", "UpdateTenant")]
    public async Task<long> UpdateTenantAsync(long id, [FromBody] TenantInput input)
    {
        if (!CurrentUser.IsSuperAdmin && id != CurrentUser.TenantId)
        {
            throw BusinessException.Forbidden("无权修改其他机构信息");
        }

        var tenant = await _sysTenantRepo.AsQueryable()
            .Where(x => x.Id == id && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("机构不存在");

        var name = input.TenantName.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            throw BusinessException.Param("机构名称不能为空");
        }

        var dupName = await _sysTenantRepo.AsQueryable()
            .AnyAsync(x => x.IsDeleted == false && x.TenantName == name && x.Id != id);
        if (dupName)
        {
            throw BusinessException.Param("该机构名称已存在");
        }

        if (!string.IsNullOrWhiteSpace(input.TenantCode))
        {
            var newCode = input.TenantCode.Trim().ToUpperInvariant();
            if (!string.Equals(newCode, tenant.TenantCode, StringComparison.OrdinalIgnoreCase))
            {
                var dupCode = await _sysTenantRepo.AsQueryable()
                    .AnyAsync(x => x.IsDeleted == false && x.TenantCode == newCode && x.Id != id);
                if (dupCode)
                {
                    throw BusinessException.Param("该机构编码已被其他机构使用");
                }
                tenant.TenantCode = newCode;
            }
        }

        if (id == AppConstants.DefaultTenantId && input.Status != (int)CommonStatus.Enabled)
        {
            throw BusinessException.Forbidden("系统默认主机构不允许停用");
        }

        tenant.TenantName = name;
        tenant.ContactName = string.IsNullOrWhiteSpace(input.ContactName) ? null : input.ContactName.Trim();
        tenant.ContactPhone = string.IsNullOrWhiteSpace(input.ContactPhone) ? null : input.ContactPhone.Trim();
        if (CurrentUser.IsSuperAdmin)
        {
            tenant.Status = input.Status;
            if (input.ExpireTime.HasValue)
            {
                tenant.ExpireTime = input.ExpireTime.Value;
            }
        }
        CurrentUser.FillUpdate(tenant, CurrentUser.UserId);

        await _sysTenantRepo.Updateable(tenant)
            .UpdateColumns(x => new { x.TenantCode, x.TenantName, x.ContactName, x.ContactPhone, x.Status, x.ExpireTime, x.UpdatedTime, x.UpdatedUserId })
            .ExecuteCommandAsync();

        // 实时失效机构状态缓存，停用/启用秒级生效
        _memoryCache?.Remove($"tenant:status:{id}");

        return id;
    }

    private static TenantDto ToTenantDto(SysTenant t) => new()
    {
        Id = t.Id,
        TenantCode = t.TenantCode,
        TenantName = t.TenantName,
        ContactName = t.ContactName,
        ContactPhone = t.ContactPhone,
        Status = t.Status,
        ExpireTime = t.ExpireTime,
        CreatedTime = t.CreatedTime
    };

    #endregion
}
