using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SqlSugar;
using web_core_V2.Application.Parents.Dto;
using web_core_V2.Core.Common.Attributes;
using web_core_V2.Core.Common;
using web_core_V2.Core.Common.Exceptions;
using web_core_V2.Core.Common.Results;
using web_core_V2.Core.Domain.Constants;
using web_core_V2.Core.Domain.Entities;
using web_core_V2.Core.Domain.Enums;
using web_core_V2.Core.Infrastructure.Repositories;

namespace web_core_V2.Application.Parents;

/// <summary>家长管理服务（doc 3）</summary>
[ApiDescriptionSettings("Default")]
[Authorize]
public sealed class ParentAppService : IParentAppService, IDynamicApiController, IScoped
{
    private readonly IRepository<Parent> _parentRepo;
    private readonly IRepository<ParentStudent> _parentStudentRepo;
    private readonly IRepository<StudentCourseAccount> _studentCourseAccountRepo;
    private readonly IRepository<SysRole> _sysRoleRepo;
    private readonly IRepository<SysUser> _sysUserRepo;
    private readonly IRepository<SysUserRole> _sysUserRoleRepo;

    public ParentAppService(
        IRepository<Parent> parentRepo,
        IRepository<ParentStudent> parentStudentRepo,
        IRepository<StudentCourseAccount> studentCourseAccountRepo,
        IRepository<SysRole> sysRoleRepo,
        IRepository<SysUser> sysUserRepo,
        IRepository<SysUserRole> sysUserRoleRepo)
    {
        _parentRepo = parentRepo;
        _parentStudentRepo = parentStudentRepo;
        _studentCourseAccountRepo = studentCourseAccountRepo;
        _sysRoleRepo = sysRoleRepo;
        _sysUserRepo = sysUserRepo;
        _sysUserRoleRepo = sysUserRoleRepo;

    }

    [Route("/api/parents")]
    [HttpGet]
    [RequireMenu("parents")]
    public async Task<PagedResult<ParentListDto>> GetPagedAsync([FromQuery] PagedRequest query)
    {

        RefAsync<int> total = 0;

        var items = await _parentRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .WhereIF(!string.IsNullOrWhiteSpace(query.Keyword),
                x => x.RealName.Contains(query.Keyword!) || (x.Mobile != null && x.Mobile.Contains(query.Keyword!)))
            .OrderByDescending(x => x.CreatedTime)
            .Select(x => new ParentListDto
            {
                Id = x.Id,
                UserId = x.UserId,
                RealName = x.RealName,
                Mobile = x.Mobile,
                RelationDefault = x.RelationDefault,
                StudentCount = SqlFunc.Subqueryable<ParentStudent>()
                    .Where(ps => ps.ParentId == x.Id && ps.IsDeleted == false)
                    .Count(),
                CreatedTime = x.CreatedTime
            })
            .ToPageListAsync(query.Page, query.Take, total);

        if (items.Count > 0)
        {
            var parentIds = items.Select(x => x.Id).ToList();
            var rels = await _parentStudentRepo.AsQueryable()
                .InnerJoin<Student>((ps, s) => ps.StudentId == s.Id)
                .LeftJoin<SysUser>((ps, s, u) => s.UserId == u.Id && u.IsDeleted == false)
                .Where((ps, s, u) => parentIds.Contains(ps.ParentId) && ps.IsDeleted == false && s.IsDeleted == false)
                .Select((ps, s, u) => new
                {
                    ps.ParentId,
                    ps.StudentId,
                    s.StudentNo,
                    s.RealName,
                    s.Gender,
                    AvatarUrl = u.AvatarUrl,
                    s.Grade,
                    s.SchoolName,
                    s.Mobile,
                    ps.Relation,
                    ps.IsDefault
                })
                .ToListAsync();

            var map = rels.GroupBy(x => x.ParentId).ToDictionary(
                g => g.Key,
                g => g.Select(x => new ParentBoundStudentDto
                {
                    StudentId = x.StudentId,
                    StudentNo = x.StudentNo,
                    RealName = x.RealName,
                    Gender = x.Gender,
                    AvatarUrl = x.AvatarUrl,
                    Grade = x.Grade,
                    SchoolName = x.SchoolName,
                    Mobile = x.Mobile,
                    Relation = x.Relation,
                    IsDefault = x.IsDefault
                }).ToList());

            foreach (var item in items)
            {
                if (map.TryGetValue(item.Id, out var bound))
                {
                    item.Students = bound;
                    item.StudentCount = bound.Count;
                }
            }
        }

        return new PagedResult<ParentListDto>
        {
            Items = items,
            Page = query.Page,
            PageSize = query.Take,
            Total = total.Value
        };
    }

    [Route("/api/parents")]
    [HttpPost]
    [OperationLog("Parent", "Create")]
    [RequireMenu("parents")]
    public async Task<long> CreateAsync([FromBody] ParentInput input)
    {

        // 新建账号时手机号必填：手机号即小程序登录账号，留空 = 建了家长却登不进去
        if (!input.UserId.HasValue && string.IsNullOrWhiteSpace(input.Mobile))
        {
            throw BusinessException.Param("请填写家长手机号（将作为小程序登录账号）");
        }

        if (!string.IsNullOrWhiteSpace(input.Mobile) && !global::System.Text.RegularExpressions.Regex.IsMatch(input.Mobile.Trim(), @"^1\d{10}$"))
        {
            throw BusinessException.Param("手机号格式不正确");
        }

        var now = DateTime.UtcNow;
        var mobile = input.Mobile!.Trim();
        var userId = input.UserId ?? 0;
        var parentId = 0L;

        var tran = await _parentRepo.AsSugarClient().Ado.UseTranAsync(async () =>
        {
            if (userId == 0)
            {
                var existing = await _sysUserRepo.AsQueryable()
                    .Where(x => x.TenantId == CurrentUser.TenantId && x.IsDeleted == false && x.Mobile == mobile)
                    .OrderBy(x => x.Id)
                    .FirstAsync();

                if (existing is not null)
                {
                    if (existing.UserType != (int)UserType.Parent)
                    {
                        throw BusinessException.Param("该手机号已被非家长账号使用，无法作为家长登录账号");
                    }

                    var dupParent = await _parentRepo.AsQueryable()
                        .AnyAsync(x => x.TenantId == CurrentUser.TenantId && x.IsDeleted == false && x.UserId == existing.Id);
                    if (dupParent)
                    {
                        throw new BusinessException(ErrorCode.AlreadyExists, "该手机号已登记过家长档案");
                    }

                    userId = existing.Id;

                    if (existing.Nickname != input.RealName || existing.Status != (int)CommonStatus.Enabled)
                    {
                        existing.Nickname = input.RealName;
                        existing.Status = (int)CommonStatus.Enabled;
                        CurrentUser.FillUpdate(existing, CurrentUser.UserId);
                        await _sysUserRepo.Updateable(existing)
                            .UpdateColumns(x => new { x.Nickname, x.Status, x.UpdatedTime, x.UpdatedUserId })
                            .ExecuteCommandAsync();
                    }

                    var hasRole = await _sysUserRoleRepo.AsQueryable()
                        .InnerJoin<SysRole>((ur, r) => ur.RoleId == r.Id)
                        .Where((ur, r) => ur.UserId == userId && ur.TenantId == CurrentUser.TenantId &&
                                           r.RoleCode == AppConstants.Role.Parent && r.IsDeleted == false)
                        .AnyAsync();

                    if (!hasRole)
                    {
                        var parentRole = await _sysRoleRepo.AsQueryable()
                            .Where(x => x.TenantId == CurrentUser.TenantId && x.RoleCode == AppConstants.Role.Parent)
                            .FirstAsync();

                        if (parentRole is not null)
                        {
                            await _sysUserRoleRepo.Insertable(new SysUserRole
                            {
                                TenantId = CurrentUser.TenantId,
                                UserId = userId,
                                RoleId = parentRole.Id,
                                CreatedTime = now
                            }).ExecuteCommandAsync();
                        }
                    }
                }
                else
                {
                    var user = new SysUser
                    {
                        TenantId = CurrentUser.TenantId,
                        Nickname = input.RealName,
                        Mobile = mobile,
                        UserType = (int)UserType.Parent,
                        PasswordHash = Auth.AuthAppService.Hash(AppConstants.DefaultPassword),
                        Status = (int)CommonStatus.Enabled,
                        CreatedTime = now
                    };
                    userId = await _sysUserRepo.Insertable(user).ExecuteReturnBigIdentityAsync();

                    var role = await _sysRoleRepo.AsQueryable()
                        .Where(x => x.TenantId == CurrentUser.TenantId && x.RoleCode == AppConstants.Role.Parent)
                        .FirstAsync();

                    if (role is not null)
                    {
                        await _sysUserRoleRepo.Insertable(new SysUserRole
                        {
                            TenantId = CurrentUser.TenantId,
                            UserId = userId,
                            RoleId = role.Id,
                            CreatedTime = now
                        }).ExecuteCommandAsync();
                    }
                }
            }

            var entity = new Parent
            {
                UserId = userId,
                RealName = input.RealName,
                Mobile = mobile,
                RelationDefault = input.RelationDefault,
                Remark = input.Remark
            };
            CurrentUser.FillCreate(entity, CurrentUser.TenantId, CurrentUser.UserId);

            entity.Id = await _parentRepo.Insertable(entity).ExecuteReturnBigIdentityAsync();
            parentId = entity.Id;

            foreach (var studentId in input.StudentIds.Distinct())
            {
                await _parentStudentRepo.Insertable(new ParentStudent
                {
                    TenantId = CurrentUser.TenantId,
                    ParentId = entity.Id,
                    StudentId = studentId,
                    Relation = input.RelationDefault ?? "家长",
                    IsDefault = true,
                    Status = (int)CommonStatus.Enabled,
                    CreatedTime = now
                }).ExecuteCommandAsync();
            }
        });

        if (!tran.IsSuccess)
        {
            throw tran.ErrorException ?? BusinessException.Internal("创建家长失败");
        }

        return parentId;
    }

    /// <summary>编辑家长资料（doc 3 教学管理）</summary>
    [Route("/api/parents/{id:long}")]
    [HttpPut]
    [OperationLog("Parent", "Update")]
    [RequireMenu("parents")]
    public async Task<long> UpdateParentAsync(long id, [FromBody] ParentInput input)
    {

        var entity = await _parentRepo.AsQueryable()
            .Where(x => x.Id == id && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("家长不存在");

        var oldRelationDefault = (entity.RelationDefault ?? string.Empty).Trim();
        var newRelationDefault = (input.RelationDefault ?? string.Empty).Trim();
        var newMobile = input.Mobile?.Trim();
        if (!string.IsNullOrWhiteSpace(newMobile) &&
            !global::System.Text.RegularExpressions.Regex.IsMatch(newMobile, @"^1\d{10}$"))
        {
            throw BusinessException.Param("手机号格式不正确");
        }

        if (!string.IsNullOrWhiteSpace(newMobile) && entity.UserId > 0)
        {
            var occupied = await _sysUserRepo.AsQueryable()
                .AnyAsync(x => x.TenantId == CurrentUser.TenantId && x.IsDeleted == false &&
                               x.Mobile == newMobile && x.Id != entity.UserId);
            if (occupied)
            {
                throw BusinessException.Param("该手机号已被其他账号使用");
            }
        }

        entity.RealName = input.RealName;
        entity.Mobile = newMobile ?? entity.Mobile;
        entity.RelationDefault = string.IsNullOrEmpty(newRelationDefault) ? null : newRelationDefault;
        entity.Remark = input.Remark;
        CurrentUser.FillUpdate(entity, CurrentUser.UserId);

        await _parentRepo.Updateable(entity)
            .UpdateColumns(x => new { x.RealName, x.Mobile, x.RelationDefault, x.Remark, x.UpdatedTime, x.UpdatedUserId })
            .ExecuteCommandAsync();

        if (entity.UserId > 0)
        {
            var boundUser = await _sysUserRepo.AsQueryable()
                .Where(x => x.Id == entity.UserId && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
                .FirstAsync();
            if (boundUser is not null &&
                ((!string.IsNullOrWhiteSpace(newMobile) && boundUser.Mobile != newMobile) || boundUser.Nickname != input.RealName))
            {
                if (!string.IsNullOrWhiteSpace(newMobile))
                {
                    boundUser.Mobile = newMobile;
                }
                boundUser.Nickname = input.RealName;
                CurrentUser.FillUpdate(boundUser, CurrentUser.UserId);
                await _sysUserRepo.Updateable(boundUser)
                    .UpdateColumns(x => new { x.Mobile, x.Nickname, x.UpdatedTime, x.UpdatedUserId })
                    .ExecuteCommandAsync();
            }
        }

        // 若修改了家长默认称谓（如「父亲」改为「监护人」），同步更新该家长名下所有生效中的亲子绑定称谓，保持列表与详情一致
        if (!string.IsNullOrEmpty(newRelationDefault) && newRelationDefault != oldRelationDefault)
        {
            var now = DateTime.UtcNow;
            await _parentStudentRepo.Updateable()
                .SetColumns(x => new ParentStudent
                {
                    Relation = newRelationDefault,
                    UpdatedTime = now,
                    UpdatedUserId = CurrentUser.UserId
                })
                .Where(x => x.ParentId == id
                    && x.TenantId == CurrentUser.TenantId
                    && x.IsDeleted == false)
                .ExecuteCommandAsync();
        }

        return id;
    }

    /// <summary>删除家长（软删；亲子绑定关系一并解绑，家长端「我的孩子」不再出现）</summary>
    [Route("/api/parents/{id:long}")]
    [HttpDelete]
    [OperationLog("Parent", "Delete")]
    [RequireMenu("parents")]
    public async Task<bool> DeleteParentAsync(long id)
    {

        var entity = await _parentRepo.AsQueryable()
            .Where(x => x.Id == id && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("家长不存在");

        entity.IsDeleted = true;
        CurrentUser.FillUpdate(entity, CurrentUser.UserId);

        await _parentRepo.Updateable(entity)
            .UpdateColumns(x => new { x.IsDeleted, x.UpdatedTime, x.UpdatedUserId })
            .ExecuteCommandAsync();

        await _parentStudentRepo.Updateable()
            .SetColumns(x => x.IsDeleted == true)
            .Where(x => x.ParentId == id && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .ExecuteCommandAsync();
            return true;
    }

    /// <summary>绑定孩子（doc 17：家长只能查绑定学生）</summary>
    [Route("/api/parents/{id:long}/students")]
    [HttpGet]
    [RequireMenu("parents")]
    public async Task<List<ParentBoundStudentDto>> GetBoundStudentsAsync(long id)
    {
        return await _parentStudentRepo.AsQueryable()
            .InnerJoin<Student>((ps, s) => ps.StudentId == s.Id)
            .LeftJoin<SysUser>((ps, s, u) => s.UserId == u.Id && u.IsDeleted == false)
            .Where((ps, s, u) => ps.ParentId == id && ps.TenantId == CurrentUser.TenantId && ps.IsDeleted == false && s.IsDeleted == false)
            .OrderByDescending((ps, s, u) => ps.IsDefault)
            .Select((ps, s, u) => new ParentBoundStudentDto
            {
                StudentId = ps.StudentId,
                StudentNo = s.StudentNo,
                RealName = s.RealName,
                Gender = s.Gender,
                AvatarUrl = u.AvatarUrl,
                Grade = s.Grade,
                SchoolName = s.SchoolName,
                Mobile = s.Mobile,
                Relation = ps.Relation,
                IsDefault = ps.IsDefault
            })
            .ToListAsync();
    }

    [Route("/api/parents/{id:long}/students")]
    [HttpPost]
    [OperationLog("Parent", "BindStudent")]
    [RequireMenu("parents")]
    public async Task<bool> BindStudentAsync(long id, [FromBody] BindStudentInput input)
    {
        var parentId = id;

        var parent = await _parentRepo.AsQueryable()
            .Where(x => x.Id == parentId && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("家长不存在");

        var studentExists = await _parentRepo.AsSugarClient().Queryable<Student>()
            .AnyAsync(s => s.Id == input.StudentId && s.TenantId == CurrentUser.TenantId && s.IsDeleted == false);
        if (!studentExists)
        {
            throw BusinessException.NotFound("学生不存在或不属于当前机构");
        }

        var relText = string.IsNullOrWhiteSpace(input.Relation)
            ? (string.IsNullOrWhiteSpace(parent.RelationDefault) ? "监护人" : parent.RelationDefault.Trim())
            : input.Relation.Trim();

        // 幂等绑定：若当前有效绑定已存在，则平滑更新关系称谓，避免批量多选绑定时因包含已绑学生而报错中断
        var existing = await _parentStudentRepo.AsQueryable()
            .Where(x => x.ParentId == parentId
                && x.StudentId == input.StudentId
                && x.TenantId == CurrentUser.TenantId
                && x.IsDeleted == false)
            .FirstAsync();

        if (existing is not null)
        {
            if (!string.Equals(existing.Relation, relText, StringComparison.Ordinal) || existing.IsDefault != input.IsDefault)
            {
                existing.Relation = relText;
                existing.IsDefault = input.IsDefault || existing.IsDefault;
                CurrentUser.FillUpdate(existing, CurrentUser.UserId);
                await _parentStudentRepo.Updateable(existing)
                    .UpdateColumns(x => new { x.Relation, x.IsDefault, x.UpdatedTime, x.UpdatedUserId })
                    .ExecuteCommandAsync();
            }
            if (!string.Equals(parent.RelationDefault, relText, StringComparison.Ordinal))
            {
                parent.RelationDefault = relText;
                CurrentUser.FillUpdate(parent, CurrentUser.UserId);
                await _parentRepo.Updateable(parent)
                    .UpdateColumns(x => new { x.RelationDefault, x.UpdatedTime, x.UpdatedUserId })
                    .ExecuteCommandAsync();
            }
            return true;
        }

        var entity = new ParentStudent
        {
            ParentId = parentId,
            StudentId = input.StudentId,
            Relation = relText,
            IsDefault = input.IsDefault,
            Status = (int)CommonStatus.Enabled
        };
        CurrentUser.FillCreate(entity, CurrentUser.TenantId, CurrentUser.UserId);

        await _parentStudentRepo.Insertable(entity).ExecuteCommandAsync();
        if (!string.IsNullOrWhiteSpace(input.Relation) && !string.Equals(parent.RelationDefault, relText, StringComparison.Ordinal))
        {
            parent.RelationDefault = relText;
            CurrentUser.FillUpdate(parent, CurrentUser.UserId);
            await _parentRepo.Updateable(parent)
                .UpdateColumns(x => new { x.RelationDefault, x.UpdatedTime, x.UpdatedUserId })
                .ExecuteCommandAsync();
        }
        return true;
    }

    [Route("/api/parents/{id:long}/students/{studentId:long}")]
    [HttpDelete]
    [OperationLog("Parent", "UnbindStudent")]
    [RequireMenu("parents")]
    public async Task<bool> UnbindStudentAsync(long id, long studentId)
    {
        var parentId = id;
        var now = DateTime.UtcNow;

        // 必须带 IsDeleted == false 过滤并直接批量软删，避免命中历史已软删旧记录导致有效绑定未被解除
        var affected = await _parentStudentRepo.Updateable()
            .SetColumns(x => new ParentStudent
            {
                IsDeleted = true,
                Status = (int)CommonStatus.Disabled,
                UpdatedTime = now,
                UpdatedUserId = CurrentUser.UserId
            })
            .Where(x => x.ParentId == parentId
                && x.StudentId == studentId
                && x.TenantId == CurrentUser.TenantId
                && x.IsDeleted == false)
            .ExecuteCommandAsync();

        if (affected == 0)
        {
            throw BusinessException.NotFound("绑定关系不存在");
        }

        return true;
    }

    /// <summary>家长视角：我的孩子（小程序家长端）</summary>
    [Route("/api/parents/my-children")]
    [HttpGet]
    public async Task<List<MyChildDto>> GetMyChildrenAsync()
    {
        var rows = await _parentStudentRepo.AsQueryable()
            .InnerJoin<Parent>((ps, p) => ps.ParentId == p.Id)
            .InnerJoin<Student>((ps, p, s) => ps.StudentId == s.Id)
            .Where((ps, p, s) => p.UserId == CurrentUser.UserId && ps.TenantId == CurrentUser.TenantId &&
                                 p.TenantId == CurrentUser.TenantId && p.IsDeleted == false &&
                                 s.TenantId == CurrentUser.TenantId && s.IsDeleted == false &&
                                 ps.IsDeleted == false && ps.Status == (int)CommonStatus.Enabled)
            .Select((ps, p, s) => new MyChildDto
            {
                StudentId = s.Id,
                RealName = s.RealName,
                Grade = s.Grade,
                Relation = ps.Relation
            })
            .ToListAsync();

        foreach (var row in rows)
        {
            row.RemainingHours = (await _studentCourseAccountRepo.AsQueryable()
                .Where(x => x.StudentId == row.StudentId && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
                .Select(x => x.RemainingHours)
                .ToListAsync()).Sum();
        }

        return rows;
    }
}
