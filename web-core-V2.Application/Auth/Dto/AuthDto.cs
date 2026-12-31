using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using web_core_V2.Core.Domain.Enums;

namespace web_core_V2.Application.Auth.Dto;

public sealed class WechatLoginInput
{
    [Required(ErrorMessage = "缺少微信登录 code")]
    public string Code { get; set; } = string.Empty;

    public string? Nickname { get; set; }

    public string? AvatarUrl { get; set; }

    /// <summary>微信手机号快捷登录授权 code（来自 button open-type="getPhoneNumber"）</summary>
    public string? PhoneCode { get; set; }

    /// <summary>多租户场景可选指定租户 ID（匿名登录态无法从 JWT 解析 TenantId）</summary>
    public long? TenantId { get; set; }
}

public sealed class AccountLoginInput
{
    [Required(ErrorMessage = "请输入手机号")]
    public string Account { get; set; } = string.Empty;

    [Required(ErrorMessage = "请输入密码")]
    public string Password { get; set; } = string.Empty;

    /// <summary>多租户场景可选指定租户 ID</summary>
    public long? TenantId { get; set; }

    /// <summary>可选微信小程序 wx.login() code，用于在账号密码登录时静默绑定 OpenId 以便接收服务通知</summary>
    public string? WxCode { get; set; }
}

public sealed class RefreshTokenInput
{
    [Required]
    public string RefreshToken { get; set; } = string.Empty;
}

public sealed class LogoutInput
{
    public string? RefreshToken { get; set; }
}

/// <summary>
/// 修改本人资料（小程序「个人资料」页）。
/// 只开放昵称与头像 —— 手机号是登录账号，变更需走管理端，避免绕过校验改掉登录凭据。
/// </summary>
public sealed class ProfileUpdateInput
{
    [StringLength(50, MinimumLength = 1, ErrorMessage = "昵称长度需在 1~50 之间")]
    public string? Nickname { get; set; }

    [StringLength(500, ErrorMessage = "头像地址过长")]
    public string? AvatarUrl { get; set; }

    /// <summary>微信手机号快捷登录授权 code（来自 button open-type="getPhoneNumber"）</summary>
    public string? PhoneCode { get; set; }
}

/// <summary>修改本人登录密码</summary>
public sealed class ChangePasswordInput
{
    [Required(ErrorMessage = "请输入当前密码")]
    public string OldPassword { get; set; } = string.Empty;

    [Required(ErrorMessage = "请输入新密码")]
    [StringLength(64, MinimumLength = 6, ErrorMessage = "新密码长度需在 6~64 位之间")]
    public string NewPassword { get; set; } = string.Empty;
}

public sealed class BindRoleInput
{
    [Required]
    public string RoleCode { get; set; } = string.Empty;
}

public sealed class LoginResultDto
{
    public string AccessToken { get; set; } = string.Empty;

    public string RefreshToken { get; set; } = string.Empty;

    public DateTime AccessTokenExpires { get; set; }

    public DateTime RefreshTokenExpires { get; set; }

    public long UserId { get; set; }

    public long TenantId { get; set; }

    public int UserType { get; set; }

    public string Nickname { get; set; } = string.Empty;

    public string? AvatarUrl { get; set; }

    public IReadOnlyList<string> Roles { get; set; } = [];

    public long? TeacherId { get; set; }

    public long? StudentId { get; set; }

    public bool IsNewUser { get; set; }

    /// <summary>
    /// 上次登录时间（本次登录之前的最后一次登录；首次登录为 null）。用于登录后欢迎提示。
    /// 强制序列化：全局策略是「null 不输出」，若此处也省略，前端将无法区分
    /// 「本人首次登录」与「服务端版本过旧没有该字段」，故用 Never 覆盖。
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public DateTime? PreviousLoginTime { get; set; }
}

public sealed class CurrentUserDto
{
    public long Id { get; set; }

    public long TenantId { get; set; }

    /// <summary>所属机构名称（SYS_TENANT.TenantName）</summary>
    public string? TenantName { get; set; }

    public string Nickname { get; set; } = string.Empty;

    public string? AvatarUrl { get; set; }

    public string? Mobile { get; set; }

    public int UserType { get; set; }

    /// <summary>身份中文名（超级管理员 / 机构管理员 / 教师 / 学生 / 家长）</summary>
    public string UserTypeName { get; set; } = string.Empty;

    /// <summary>账号状态：1 启用 / 0 停用</summary>
    public int Status { get; set; }

    public string StatusName { get; set; } = string.Empty;

    /// <summary>加入（注册）时间</summary>
    public DateTime CreatedTime { get; set; }

    /// <summary>最近一次登录时间</summary>
    public DateTime? LastLoginTime { get; set; }

    public IReadOnlyList<string> Roles { get; set; } = [];

    /// <summary>角色中文名（SYS_ROLE.RoleName）</summary>
    public IReadOnlyList<string> RoleNames { get; set; } = [];

    public long? TeacherId { get; set; }

    public long? StudentId { get; set; }

    public string? RealName { get; set; }

    /// <summary>是否管理员（超级管理员 / 工作室管理员）——前端据此放行全部菜单</summary>
    public bool IsAdmin { get; set; }

    /// <summary>
    /// 当前账号可见的后台菜单编码（前端按路由 meta.menuCode 过滤侧边栏与路由守卫）。
    /// 由「用户 → 角色 → 角色菜单分配」解析得到，管理员为全部菜单。
    /// </summary>
    public IReadOnlyList<string> MenuCodes { get; set; } = [];
}

/// <summary>当前账号可切换的所属机构项</summary>
public sealed class MyTenantDto
{
    public long TenantId { get; set; }

    public string TenantCode { get; set; } = string.Empty;

    public string TenantName { get; set; } = string.Empty;

    public int Status { get; set; }

    public bool IsCurrent { get; set; }

    public int UserType { get; set; }

    public string UserTypeName { get; set; } = string.Empty;
}

/// <summary>切换当前所属机构入参</summary>
public sealed class SwitchTenantInput
{
    public long TenantId { get; set; }
}
