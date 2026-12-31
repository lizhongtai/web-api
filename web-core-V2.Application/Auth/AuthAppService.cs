using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using SqlSugar;
using web_core_V2.Application.Auth.Dto;
using web_core_V2.Core.Common;
using web_core_V2.Core.Common.Exceptions;
using web_core_V2.Core.Common.Security;
using web_core_V2.Core.Domain.Constants;
using web_core_V2.Core.Domain.Entities;
using web_core_V2.Core.Domain.Enums;
using web_core_V2.Core.Infrastructure.Repositories;
using web_core_V2.Core.Infrastructure.Support;
using web_core_V2.Core.Infrastructure.WeChat;

namespace web_core_V2.Application.Auth;

/// <summary>登录与鉴权服务（doc 23）</summary>
[ApiDescriptionSettings("Default")]
public sealed class AuthAppService : IAuthAppService, IDynamicApiController, IScoped
{
    private readonly IWeChatService _weChat;
    private readonly IJwtTokenService _jwt;
    private readonly IRedisService _redis;
    private readonly ILogger<AuthAppService> _logger;

    private readonly IRepository<Student> _studentRepo;
    private readonly IRepository<SysRole> _sysRoleRepo;
    private readonly IRepository<SysRoleMenu> _sysRoleMenuRepo;
    private readonly IRepository<SysTenant> _sysTenantRepo;
    private readonly IRepository<SysUser> _sysUserRepo;
    private readonly IRepository<SysUserRole> _sysUserRoleRepo;
    private readonly IRepository<Teacher> _teacherRepo;

    public AuthAppService(
        IWeChatService weChat,
        IJwtTokenService jwt,
        IRedisService redis,
        ILogger<AuthAppService> logger,
        IRepository<Student> studentRepo,
        IRepository<SysRole> sysRoleRepo,
        IRepository<SysRoleMenu> sysRoleMenuRepo,
        IRepository<SysTenant> sysTenantRepo,
        IRepository<SysUser> sysUserRepo,
        IRepository<SysUserRole> sysUserRoleRepo,
        IRepository<Teacher> teacherRepo)
    {
        _studentRepo = studentRepo;
        _sysRoleRepo = sysRoleRepo;
        _sysRoleMenuRepo = sysRoleMenuRepo;
        _sysTenantRepo = sysTenantRepo;
        _sysUserRepo = sysUserRepo;
        _sysUserRoleRepo = sysUserRoleRepo;
        _teacherRepo = teacherRepo;

        _weChat = weChat;
        _jwt = jwt;
        _redis = redis;
        _logger = logger;
    }

    /// <summary>微信快捷登录（严格校验系统内是否存在该手机号账号，不存在直接报错，禁止自动建号）</summary>
    [Route("/api/auth/wechat-login")]
    [HttpPost]
    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    public async Task<LoginResultDto> WechatLoginAsync([FromBody] WechatLoginInput input)
    {
        var session = await _weChat.Code2SessionAsync(input.Code);

        if (string.IsNullOrWhiteSpace(session.OpenId))
        {
            throw new BusinessException(ErrorCode.WeChatError, "获取微信 OpenId 失败");
        }

        var tenantId = ResolveLoginTenantId(input.TenantId);
        SysUser? user;

        if (!string.IsNullOrWhiteSpace(input.PhoneCode))
        {
            // 手机号快捷登录：用微信授权 phoneCode 换取真实手机号，严格匹配系统已有账号
            var phone = await _weChat.GetPhoneNumberAsync(input.PhoneCode);

            var candidates = await _sysUserRepo.AsQueryable()
                .Where(x => x.IsDeleted == false && x.Mobile == phone)
                .WhereIF(tenantId > 0, x => x.TenantId == tenantId)
                .ToListAsync();

            if (candidates.Count == 0)
            {
                throw new BusinessException(
                    ErrorCode.Unauthorized,
                    $"该手机号（{phone}）未在系统中注册，无法快捷登录，请联系老师或管理员先录入账号",
                    401);
            }

            user = await SelectBestLoginCandidateAsync(candidates);

            // 首次用该微信登录或换绑手机号时，先解绑同租户下占用该 OpenId 的旧账号，防止静默登录串号或撞唯一索引
            var needBind = string.IsNullOrWhiteSpace(user.OpenId) || user.OpenId != session.OpenId;
            if (needBind)
            {
                await _sysUserRepo.Updateable()
                    .SetColumns(x => new SysUser { OpenId = null, UnionId = null, UpdatedTime = DateTime.UtcNow, UpdatedUserId = user.Id })
                    .Where(x => x.TenantId == user.TenantId &&
                                x.OpenId == session.OpenId &&
                                x.Id != user.Id &&
                                x.IsDeleted == false)
                    .ExecuteCommandAsync();

                user.OpenId = session.OpenId;
                if (!string.IsNullOrWhiteSpace(session.UnionId))
                {
                    user.UnionId = session.UnionId;
                }
                CurrentUser.FillUpdate(user, user.Id);
                await _sysUserRepo.Updateable(user)
                    .UpdateColumns(x => new { x.OpenId, x.UnionId, x.UpdatedTime, x.UpdatedUserId })
                    .ExecuteCommandAsync();
            }
        }
        else
        {
            // 未传 phoneCode 的兜底路径：仅允许已绑定微信且系统中登记了手机号的既有账号登录，禁止自动建号
            var openIdUsers = await _sysUserRepo.AsQueryable()
                .Where(x => x.IsDeleted == false && x.OpenId == session.OpenId)
                .WhereIF(tenantId > 0, x => x.TenantId == tenantId)
                .ToListAsync();

            if (openIdUsers.Count == 0 && tenantId > 0)
            {
                // 跨租户或超管切换机构后回退按 OpenId 全局匹配，避免静默登录误报未绑定
                openIdUsers = await _sysUserRepo.AsQueryable()
                    .Where(x => x.IsDeleted == false && x.OpenId == session.OpenId)
                    .ToListAsync();
            }

            if (openIdUsers.Count == 0)
            {
                throw new BusinessException(
                    ErrorCode.Unauthorized,
                    "当前微信未绑定系统手机号账号，请使用已登记的手机号快捷登录或联系管理员开通",
                    401);
            }

            user = await SelectBestLoginCandidateAsync(openIdUsers);

            if (string.IsNullOrWhiteSpace(user.Mobile))
            {
                throw new BusinessException(
                    ErrorCode.Unauthorized,
                    "当前微信未绑定系统手机号账号，请使用已登记的手机号快捷登录或联系管理员开通",
                    401);
            }

            long? overrideTenantId = null;
            if (tenantId > 0 && user.TenantId != tenantId)
            {
                if ((UserType)user.UserType == UserType.SuperAdmin)
                {
                    var targetTenantExists = await _sysTenantRepo.AsQueryable()
                        .Where(t => t.Id == tenantId && t.IsDeleted == false)
                        .AnyAsync();
                    if (targetTenantExists)
                    {
                        overrideTenantId = tenantId;
                    }
                }
                else
                {
                    var targetUser = await _sysUserRepo.AsQueryable()
                        .Where(x => x.TenantId == tenantId &&
                                    x.Mobile == user.Mobile &&
                                    x.Status == (int)CommonStatus.Enabled &&
                                    x.IsDeleted == false)
                        .OrderBy(x => x.Id)
                        .FirstAsync();
                    if (targetUser is not null)
                    {
                        user = targetUser;
                    }
                }
            }

            return await ApplyWechatProfileAndBuildLoginResultAsync(user, input, overrideTenantId);
        }

        return await ApplyWechatProfileAndBuildLoginResultAsync(user, input, null);
    }

    private async Task<LoginResultDto> ApplyWechatProfileAndBuildLoginResultAsync(SysUser user, WechatLoginInput input, long? overrideTenantId)
    {
        // 仅当账号尚未设置真实昵称或头像时才补全微信资料，避免覆盖系统已登记的真实姓名
        var incomingNickname = input.Nickname?.Trim();
        var shouldUpdateNickname = !string.IsNullOrWhiteSpace(incomingNickname) &&
                                   (string.IsNullOrWhiteSpace(user.Nickname) ||
                                    string.Equals(user.Nickname, "微信用户", StringComparison.OrdinalIgnoreCase));
        var shouldUpdateAvatar = string.IsNullOrWhiteSpace(user.AvatarUrl) && !string.IsNullOrWhiteSpace(input.AvatarUrl);
        if (shouldUpdateNickname || shouldUpdateAvatar)
        {
            if (shouldUpdateNickname)
            {
                user.Nickname = incomingNickname!;
            }
            if (shouldUpdateAvatar)
            {
                user.AvatarUrl = input.AvatarUrl!.Trim();
            }
            CurrentUser.FillUpdate(user, user.Id);
            await _sysUserRepo.Updateable(user)
                .UpdateColumns(x => new { x.Nickname, x.AvatarUrl, x.UpdatedTime, x.UpdatedUserId })
                .ExecuteCommandAsync();
        }

        return await BuildLoginResultAsync(user, isNewUser: false, overrideTenantId: overrideTenantId);
    }

    /// <summary>账号密码登录（PBKDF2 校验 + 历史哈希无感升级 + 连续失败锁定）</summary>
    [Route("/api/auth/login")]
    [HttpPost]
    [AllowAnonymous]
    [EnableRateLimiting("auth")]
    public async Task<LoginResultDto> AccountLoginAsync([FromBody] AccountLoginInput input)
    {
        var account = string.IsNullOrWhiteSpace(input.Account) ? string.Empty : input.Account.Trim();
        if (string.IsNullOrEmpty(account) || string.IsNullOrEmpty(input.Password))
        {
            throw new BusinessException(ErrorCode.Unauthorized, "账号或密码不能为空", 401);
        }

        var failKey = $"auth:login_fail:{account.ToLowerInvariant()}";
        var failCountRaw = await _redis.GetAsync(failKey);
        if (int.TryParse(failCountRaw, out var failCount) && failCount >= 5)
        {
            throw new BusinessException(ErrorCode.Forbidden, "密码连续错误次数过多，请 15 分钟后再试", 429);
        }

        var tenantId = ResolveLoginTenantId(input.TenantId);
        var mobileCandidates = await _sysUserRepo.AsQueryable()
            .Where(x => x.IsDeleted == false && x.Mobile == account)
            .WhereIF(tenantId > 0, x => x.TenantId == tenantId)
            .ToListAsync();

        List<SysUser> candidates = mobileCandidates;
        if (candidates.Count == 0)
        {
            var nickMatches = await _sysUserRepo.AsQueryable()
                .Where(x => x.IsDeleted == false && x.Nickname == account)
                .WhereIF(tenantId > 0, x => x.TenantId == tenantId)
                .ToListAsync();

            if (nickMatches.Select(x => x.TenantId).Distinct().Count() == 1 && nickMatches.Count > 1)
            {
                throw new BusinessException(ErrorCode.ParamError, "该昵称存在多个账号，请使用手机号登录", 400);
            }

            candidates = nickMatches;
        }

        if (candidates.Count == 0)
        {
            await _redis.IncrementAsync(failKey, TimeSpan.FromMinutes(15));
            throw new BusinessException(ErrorCode.Unauthorized, "账号或密码错误，请联系管理员核对或重置密码", 401);
        }

        var passwordMatched = candidates.Where(c => PasswordHasher.Verify(input.Password, c.PasswordHash)).ToList();
        if (passwordMatched.Count == 0)
        {
            await _redis.IncrementAsync(failKey, TimeSpan.FromMinutes(15));
            throw new BusinessException(ErrorCode.Unauthorized, "账号或密码错误，请联系管理员核对或重置密码", 401);
        }

        var candidate = await SelectBestLoginCandidateAsync(passwordMatched);

        await _redis.RemoveAsync(failKey);

        // 历史 SHA-256 密码哈希无感升级为 PBKDF2-HMAC-SHA512 随机盐
        if (PasswordHasher.NeedsRehash(candidate.PasswordHash))
        {
            candidate.PasswordHash = PasswordHasher.Hash(input.Password);
            await _sysUserRepo.Updateable(candidate).UpdateColumns(x => new { x.PasswordHash }).ExecuteCommandAsync();
        }

        // 小程序账号密码登录时附带 wx.login() code，自动绑定 OpenId 以便接收「服务通知」订阅消息
        if (!string.IsNullOrWhiteSpace(input.WxCode) && _weChat.IsConfigured)
        {
            try
            {
                var session = await _weChat.Code2SessionAsync(input.WxCode.Trim());
                if (!string.IsNullOrWhiteSpace(session.OpenId) && candidate.OpenId != session.OpenId)
                {
                    await _sysUserRepo.Updateable()
                        .SetColumns(x => new SysUser { OpenId = null, UnionId = null, UpdatedTime = DateTime.UtcNow, UpdatedUserId = candidate.Id })
                        .Where(x => x.TenantId == candidate.TenantId &&
                                    x.OpenId == session.OpenId &&
                                    x.Id != candidate.Id &&
                                    x.IsDeleted == false)
                        .ExecuteCommandAsync();

                    candidate.OpenId = session.OpenId;
                    if (!string.IsNullOrWhiteSpace(session.UnionId))
                    {
                        candidate.UnionId = session.UnionId;
                    }
                    CurrentUser.FillUpdate(candidate, candidate.Id);
                    await _sysUserRepo.Updateable(candidate)
                        .UpdateColumns(x => new { x.OpenId, x.UnionId, x.UpdatedTime, x.UpdatedUserId })
                        .ExecuteCommandAsync();
                }
            }
            catch
            {
                // 静默补绑 OpenId 失败不阻断账号密码登录
            }
        }

        return await BuildLoginResultAsync(candidate, false);
    }

    [Route("/api/auth/refresh")]
    [HttpPost]
    [AllowAnonymous]
    public async Task<LoginResultDto> RefreshAsync([FromBody] RefreshTokenInput input)
    {
        if (string.IsNullOrWhiteSpace(input.RefreshToken))
        {
            throw new BusinessException(ErrorCode.TokenExpired, "RefreshToken 无效", 401);
        }

        var tokenPayload = await _redis.GetAsync($"refresh_token_identity:{input.RefreshToken}");
        if (string.IsNullOrEmpty(tokenPayload))
        {
            throw new BusinessException(ErrorCode.TokenExpired, "RefreshToken 已失效，请重新登录", 401);
        }

        var parts = tokenPayload.Split('|');
        if (!long.TryParse(parts[0], out var userId) || userId <= 0)
        {
            throw new BusinessException(ErrorCode.TokenExpired, "RefreshToken 已失效，请重新登录", 401);
        }

        bool hasIssuedUnix = false;
        long parsedIssuedUnix = 0;
        if (parts.Length >= 2)
        {
            hasIssuedUnix = long.TryParse(parts[1], out parsedIssuedUnix);
        }

        long storedTenantId = 0;
        if (parts.Length >= 3)
        {
            long.TryParse(parts[2], out storedTenantId);
        }

        var validAfterRaw = await _redis.GetAsync($"auth:rt_valid_after:{userId}");
        if (!string.IsNullOrEmpty(validAfterRaw) &&
            long.TryParse(validAfterRaw, out var validAfterUnix) &&
            (!hasIssuedUnix || parsedIssuedUnix < validAfterUnix))
        {
            await _redis.RemoveAsync($"refresh_token_identity:{input.RefreshToken}");
            throw new BusinessException(ErrorCode.TokenExpired, "RefreshToken 已失效，请重新登录", 401);
        }

        var user = await _sysUserRepo.AsQueryable()
            .Where(x => x.Id == userId && x.IsDeleted == false)
            .FirstAsync();

        if (user is null || user.Status != (int)CommonStatus.Enabled)
        {
            throw new BusinessException(ErrorCode.TokenExpired, "用户不存在或已停用", 401);
        }

        long? overrideTenantId = null;
        if (storedTenantId > 0 && storedTenantId != user.TenantId && (UserType)user.UserType == UserType.SuperAdmin)
        {
            overrideTenantId = storedTenantId;
        }

        await _redis.RemoveAsync($"refresh_token_identity:{input.RefreshToken}");
        return await BuildLoginResultAsync(user, false, overrideTenantId);
    }

    [Route("/api/auth/logout")]
    [HttpPost]
    [Authorize]
    public async Task LogoutAsync([FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] LogoutInput? input = null)
    {
        if (!string.IsNullOrWhiteSpace(input?.RefreshToken))
        {
            await _redis.RemoveAsync($"refresh_token_identity:{input.RefreshToken.Trim()}");
        }

        var authHeader = Furion.App.HttpContext?.Request.Headers.Authorization.ToString();
        if (!string.IsNullOrWhiteSpace(authHeader) && authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var rawToken = authHeader["Bearer ".Length..].Trim();
            if (!string.IsNullOrEmpty(rawToken))
            {
                var hash = Convert.ToHexString(global::System.Security.Cryptography.SHA256.HashData(global::System.Text.Encoding.UTF8.GetBytes(rawToken)));
                await _redis.SetAsync($"auth:token_blacklist:{hash}", "1", TimeSpan.FromHours(2));
            }
        }
    }

    [Route("/api/auth/me")]
    [HttpGet]
    [Authorize]
    public async Task<CurrentUserDto> GetMeAsync()
    {
        var user = await _sysUserRepo.AsQueryable()
            .Where(x => x.Id == CurrentUser.UserId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.Unauthorized();

        var roles = await GetRolesAsync(user.Id);
        if (roles.Count == 0)
        {
            roles = [RoleOf((UserType)user.UserType)];
        }

        var roleNames = await GetRoleNamesAsync(user.Id);
        var activeTenantId = CurrentUser.TenantId > 0 ? CurrentUser.TenantId : user.TenantId;
        var tenant = await _sysTenantRepo.AsQueryable()
            .Where(x => x.Id == activeTenantId && x.IsDeleted == false)
            .FirstAsync();
        var teacher = await _teacherRepo.AsQueryable()
            .Where(x => x.TenantId == activeTenantId && x.UserId == user.Id && x.IsDeleted == false)
            .FirstAsync();
        var student = await _studentRepo.AsQueryable()
            .Where(x => x.TenantId == activeTenantId && x.UserId == user.Id && x.IsDeleted == false)
            .FirstAsync();

        // 后台可见菜单：管理员看全部，其余按「角色 → 菜单分配」解析（未配置的角色走默认可见范围）
        var isAdmin = MenuResolver.IsMenuAdmin(CurrentUser.IsSuperAdmin, roles);
        var menuCodes = await MenuResolver.ResolveAsync(_sysRoleRepo, _sysRoleMenuRepo, activeTenantId, roles, isAdmin);

        return new CurrentUserDto
        {
            Id = user.Id,
            TenantId = activeTenantId,
            TenantName = tenant?.TenantName,
            Nickname = user.Nickname,
            AvatarUrl = user.AvatarUrl,
            Mobile = user.Mobile,
            UserType = user.UserType,
            UserTypeName = UserTypeText((UserType)user.UserType),
            Status = user.Status,
            StatusName = user.Status == (int)CommonStatus.Enabled ? "正常" : "停用",
            CreatedTime = user.CreatedTime,
            LastLoginTime = user.LastLoginTime,
            Roles = roles,
            RoleNames = roleNames,
            TeacherId = teacher?.Id,
            StudentId = student?.Id,
            RealName = teacher?.RealName ?? student?.RealName,
            IsAdmin = isAdmin,
            MenuCodes = menuCodes
        };
    }

    /// <summary>
    /// 修改本人资料（昵称 / 头像）。小程序「个人资料」页使用。
    /// 仅更新传入的字段；未传的字段保持原值。
    /// </summary>
    [Route("/api/auth/profile")]
    [HttpPut]
    [Authorize]
    public async Task<CurrentUserDto> UpdateProfileAsync([FromBody] ProfileUpdateInput input)
    {
        var user = await _sysUserRepo.AsQueryable()
            .Where(x => x.Id == CurrentUser.UserId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.Unauthorized();

        var nickname = input.Nickname?.Trim();
        if (string.IsNullOrWhiteSpace(nickname) && string.IsNullOrWhiteSpace(input.AvatarUrl))
        {
            throw BusinessException.Param("没有需要更新的内容");
        }

        if (!string.IsNullOrWhiteSpace(nickname))
        {
            if (AppConstants.IsBuiltInAdmin(user.Nickname, user.Mobile) &&
                !string.Equals(nickname, AppConstants.AdminAccount, StringComparison.OrdinalIgnoreCase))
            {
                throw BusinessException.Forbidden("内置管理员账号 admin 不允许修改名称");
            }

            user.Nickname = nickname;
        }

        if (!string.IsNullOrWhiteSpace(input.AvatarUrl))
        {
            user.AvatarUrl = input.AvatarUrl.Trim();
        }

        CurrentUser.FillUpdate(user, CurrentUser.UserId);
        await _sysUserRepo.Updateable(user)
            .UpdateColumns(x => new { x.Nickname, x.AvatarUrl, x.UpdatedTime, x.UpdatedUserId })
            .ExecuteCommandAsync();

        return await GetMeAsync();
    }

    /// <summary>修改本人密码</summary>
    [Route("/api/auth/change-password")]
    [HttpPost]
    [Authorize]
    public async Task<bool> ChangePasswordAsync([FromBody] ChangePasswordInput input)
    {
        if (string.IsNullOrWhiteSpace(input.OldPassword) || string.IsNullOrWhiteSpace(input.NewPassword))
        {
            throw BusinessException.Param("原密码和新密码不能为空");
        }

        if (input.NewPassword.Length < 6)
        {
            throw BusinessException.Param("新密码长度不能少于 6 位");
        }

        var user = await _sysUserRepo.AsQueryable()
            .Where(x => x.Id == CurrentUser.UserId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.Unauthorized();

        if (AppConstants.IsBuiltInAdmin(user.Nickname, user.Mobile))
        {
            throw BusinessException.Forbidden("内置管理员账号 admin 不允许修改密码");
        }

        if (!PasswordHasher.Verify(input.OldPassword, user.PasswordHash))
        {
            throw BusinessException.Param("当前密码不正确");
        }

        user.PasswordHash = PasswordHasher.Hash(input.NewPassword);
        user.UpdatedTime = DateTime.UtcNow;
        user.UpdatedUserId = CurrentUser.UserId;

        await _sysUserRepo.Updateable(user)
            .UpdateColumns(x => new { x.PasswordHash, x.UpdatedTime, x.UpdatedUserId })
            .ExecuteCommandAsync();

        // 标记改密时间戳，全端所有历史 RefreshToken 立即作废（同时清理旧单端 key 兼容过渡期）
        await _redis.SetAsync(
            $"auth:rt_valid_after:{CurrentUser.UserId}",
            DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(),
            TimeSpan.FromDays(35));

        var existingToken = await _redis.GetAsync($"refresh_token:{CurrentUser.UserId}");
        if (!string.IsNullOrWhiteSpace(existingToken))
        {
            await _redis.RemoveAsync($"refresh_token_identity:{existingToken}");
        }
        await _redis.RemoveAsync($"refresh_token:{CurrentUser.UserId}");

        return true;
    }

    /// <summary>查询当前账号可切换的所属机构列表（超管默认拥有全部机构，普通用户返回同手机号名下所有启用机构）</summary>
    [Route("/api/auth/my-tenants")]
    [HttpGet]
    [Authorize]
    public async Task<List<MyTenantDto>> GetMyTenantsAsync()
    {
        var currentTenantId = CurrentUser.TenantId;
        var now = DateTime.UtcNow;

        if (CurrentUser.IsSuperAdmin)
        {
            var allTenants = await _sysTenantRepo.AsQueryable()
                .Where(x => x.IsDeleted == false)
                .OrderByDescending(x => x.Status == (int)CommonStatus.Enabled)
                .OrderBy(x => x.Id)
                .ToListAsync();

            return allTenants.Select(t => new MyTenantDto
            {
                TenantId = t.Id,
                TenantCode = t.TenantCode,
                TenantName = t.TenantName,
                Status = t.Status,
                IsCurrent = t.Id == currentTenantId,
                UserType = (int)UserType.SuperAdmin,
                UserTypeName = "超级管理员"
            }).ToList();
        }

        var me = await _sysUserRepo.AsQueryable()
            .Where(x => x.Id == CurrentUser.UserId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.Unauthorized();

        var myAccounts = string.IsNullOrWhiteSpace(me.Mobile)
            ? [me]
            : await _sysUserRepo.AsQueryable()
                .Where(x => x.IsDeleted == false && x.Mobile == me.Mobile && x.Status == (int)CommonStatus.Enabled)
                .OrderBy(x => x.TenantId)
                .ToListAsync();

        var tenantIds = myAccounts.Select(x => x.TenantId).Distinct().ToList();
        var tenants = await _sysTenantRepo.AsQueryable()
            .Where(t => t.IsDeleted == false && tenantIds.Contains(t.Id) &&
                        t.Status == (int)CommonStatus.Enabled &&
                        (t.ExpireTime == null || t.ExpireTime >= now))
            .OrderBy(t => t.Id)
            .ToListAsync();
        var tenantMap = tenants.ToDictionary(t => t.Id);

        var list = new List<MyTenantDto>();
        foreach (var acc in myAccounts.GroupBy(x => x.TenantId).Select(g => g.First()))
        {
            if (!tenantMap.TryGetValue(acc.TenantId, out var t)) continue;
            list.Add(new MyTenantDto
            {
                TenantId = t.Id,
                TenantCode = t.TenantCode,
                TenantName = t.TenantName,
                Status = t.Status,
                IsCurrent = t.Id == currentTenantId,
                UserType = acc.UserType,
                UserTypeName = UserTypeText((UserType)acc.UserType)
            });
        }

        return list;
    }

    /// <summary>切换当前所属机构（换签目标机构的新 Token，并记录 LastLoginTime 以便下次自动进入）</summary>
    [Route("/api/auth/switch-tenant")]
    [HttpPost]
    [Authorize]
    public async Task<LoginResultDto> SwitchTenantAsync([FromBody] SwitchTenantInput input)
    {
        if (input.TenantId <= 0)
        {
            throw BusinessException.Param("请选择要切换的机构");
        }

        var now = DateTime.UtcNow;
        var targetTenant = await _sysTenantRepo.AsQueryable()
            .Where(x => x.Id == input.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("目标机构不存在");

        if (!CurrentUser.IsSuperAdmin)
        {
            if (targetTenant.Status != (int)CommonStatus.Enabled)
            {
                throw BusinessException.Forbidden("目标机构已停用，无法切换");
            }
            if (targetTenant.ExpireTime.HasValue && targetTenant.ExpireTime.Value < now)
            {
                throw BusinessException.Forbidden("目标机构服务已到期，无法切换");
            }
        }

        var me = await _sysUserRepo.AsQueryable()
            .Where(x => x.Id == CurrentUser.UserId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.Unauthorized();

        if (CurrentUser.IsSuperAdmin)
        {
            return await BuildLoginResultAsync(me, isNewUser: false, overrideTenantId: targetTenant.Id);
        }

        if (string.IsNullOrWhiteSpace(me.Mobile))
        {
            throw BusinessException.Forbidden("当前账号未绑定手机号，无法跨机构切换");
        }

        var targetUser = await _sysUserRepo.AsQueryable()
            .Where(x => x.TenantId == targetTenant.Id && x.Mobile == me.Mobile && x.IsDeleted == false)
            .OrderByDescending(x => x.Status == (int)CommonStatus.Enabled)
            .OrderBy(x => x.Id)
            .FirstAsync() ?? throw BusinessException.Forbidden("您的手机号在该机构下没有账号");

        if (targetUser.Status != (int)CommonStatus.Enabled)
        {
            throw BusinessException.Forbidden("您在该机构下的账号已停用");
        }

        return await BuildLoginResultAsync(targetUser, isNewUser: false);
    }

    private async Task<SysUser> SelectBestLoginCandidateAsync(List<SysUser> candidates)
    {
        var now = DateTime.UtcNow;
        var tenantIds = candidates.Select(x => x.TenantId).Distinct().ToList();
        var tenants = await _sysTenantRepo.AsQueryable()
            .Where(t => t.IsDeleted == false && tenantIds.Contains(t.Id))
            .ToListAsync();
        var tenantMap = tenants.ToDictionary(t => t.Id);

        // 优先过滤出所属机构处于启用且未过期（或超管账号）的候选
        var activeTenantCandidates = candidates.Where(u =>
        {
            if ((UserType)u.UserType == UserType.SuperAdmin) return true;
            if (!tenantMap.TryGetValue(u.TenantId, out var t)) return false;
            return t.Status == (int)CommonStatus.Enabled && (!t.ExpireTime.HasValue || t.ExpireTime.Value >= now);
        }).ToList();

        if (activeTenantCandidates.Count == 0)
        {
            throw new BusinessException(ErrorCode.Forbidden, "所属机构已停用或已到期，所属数据暂不可使用", 403);
        }

        var enabledUsers = activeTenantCandidates
            .Where(u => u.Status == (int)CommonStatus.Enabled)
            .ToList();

        if (enabledUsers.Count == 0)
        {
            throw new BusinessException(ErrorCode.Forbidden, "账号已停用", 403);
        }

        // 多机构选号规则：有登录/切换历史（LastLoginTime 非空）按最近一次优先；首次登录（全为空）按 TenantId 升序取第 1 个机构
        return enabledUsers
            .OrderByDescending(u => u.LastLoginTime.HasValue)
            .ThenByDescending(u => u.LastLoginTime)
            .ThenBy(u => u.TenantId)
            .ThenBy(u => u.Id)
            .First();
    }

    private async Task<LoginResultDto> BuildLoginResultAsync(SysUser user, bool isNewUser, long? overrideTenantId = null)
    {
        var effectiveTenantId = overrideTenantId ?? user.TenantId;
        var roles = await GetRolesAsync(user.Id);
        if (roles.Count == 0)
        {
            // 未分配角色时按用户主类型兜底
            roles = [RoleOf((UserType)user.UserType)];
        }

        var teacher = await _teacherRepo.AsQueryable()
            .Where(x => x.TenantId == effectiveTenantId && x.UserId == user.Id && x.IsDeleted == false)
            .FirstAsync();
        var student = await _studentRepo.AsQueryable()
            .Where(x => x.TenantId == effectiveTenantId && x.UserId == user.Id && x.IsDeleted == false)
            .FirstAsync();

        var tokenUser = overrideTenantId.HasValue
            ? new SysUser
            {
                Id = user.Id,
                TenantId = effectiveTenantId,
                UserType = user.UserType,
                Nickname = user.Nickname,
                AvatarUrl = user.AvatarUrl
            }
            : user;

        var token = _jwt.CreateToken(tokenUser, roles, teacher?.Id, student?.Id);

        // 多端独立持久化 RefreshToken（避免电脑 Web 后台与手机小程序互踢）
        var issuedUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await _redis.SetAsync(
            $"refresh_token_identity:{token.RefreshToken}",
            $"{user.Id}|{issuedUnix}|{effectiveTenantId}",
            token.RefreshTokenExpires - DateTime.UtcNow);

        // 先留存「上次登录时间」，再覆盖为本次登录时间（登录后欢迎提示用）
        var previousLoginTime = user.LastLoginTime;

        user.LastLoginTime = DateTime.UtcNow;
        await _sysUserRepo.Updateable(user).UpdateColumns(x => new { x.LastLoginTime }).ExecuteCommandAsync();

        return new LoginResultDto
        {
            AccessToken = token.AccessToken,
            RefreshToken = token.RefreshToken,
            AccessTokenExpires = token.AccessTokenExpires,
            RefreshTokenExpires = token.RefreshTokenExpires,
            UserId = user.Id,
            TenantId = effectiveTenantId,
            UserType = user.UserType,
            Nickname = user.Nickname,
            AvatarUrl = user.AvatarUrl,
            Roles = roles,
            TeacherId = teacher?.Id,
            StudentId = student?.Id,
            IsNewUser = isNewUser,
            PreviousLoginTime = previousLoginTime
        };
    }

    [NonAction]
    public async Task<IReadOnlyList<string>> GetRolesAsync(long userId)
    {
        var roles = await _sysUserRoleRepo.AsQueryable()
            .InnerJoin<SysRole>((ur, r) => ur.RoleId == r.Id)
            .Where((ur, r) => ur.UserId == userId && ur.IsDeleted == false && r.IsDeleted == false && r.Status == (int)CommonStatus.Enabled)
            .Select((ur, r) => r.RoleCode)
            .ToListAsync();

        return roles;
    }

    /// <summary>角色中文名（个人信息弹窗展示用）</summary>
    [NonAction]
    public async Task<IReadOnlyList<string>> GetRoleNamesAsync(long userId)
    {
        return await _sysUserRoleRepo.AsQueryable()
            .InnerJoin<SysRole>((ur, r) => ur.RoleId == r.Id)
            .Where((ur, r) => ur.UserId == userId && ur.IsDeleted == false && r.IsDeleted == false && r.Status == (int)CommonStatus.Enabled)
            .Select((ur, r) => r.RoleName)
            .ToListAsync();
    }

    /// <summary>用户主类型的中文名（身份）</summary>
    private static string UserTypeText(UserType userType) => userType switch
    {
        UserType.SuperAdmin => "超级管理员",
        UserType.TenantAdmin => "机构管理员",
        UserType.Teacher => "教师",
        UserType.Student => "学生",
        UserType.Parent => "家长",
        _ => "成员"
    };

    private static string RoleOf(UserType userType) => userType switch
    {
        UserType.SuperAdmin => AppConstants.Role.SuperAdmin,
        UserType.TenantAdmin => AppConstants.Role.TenantAdmin,
        UserType.Teacher => AppConstants.Role.Teacher,
        UserType.Parent => AppConstants.Role.Parent,
        _ => AppConstants.Role.Student
    };

    private static long ResolveLoginTenantId(long? inputTenantId)
    {
        if (inputTenantId.HasValue && inputTenantId.Value > 0)
        {
            return inputTenantId.Value;
        }

        var headerVal = Furion.App.HttpContext?.Request.Headers["X-Tenant-Id"].ToString();
        if (!string.IsNullOrWhiteSpace(headerVal) && long.TryParse(headerVal.Trim(), out var headerTenantId) && headerTenantId > 0)
        {
            return headerTenantId;
        }

        return CurrentUser.TenantId;
    }

    public static string Hash(string password) => PasswordHasher.Hash(password);
}
