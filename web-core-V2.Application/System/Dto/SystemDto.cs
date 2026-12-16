using web_core_V2.Core.Common.Results;

namespace web_core_V2.Application.System.Dto;

public sealed class UserQueryInput : PagedRequest
{
    public int? UserType { get; set; }

    public int? Status { get; set; }
}

/// <summary>新建 / 编辑系统用户（doc 3 用户管理）。家长身份额外带「默认关系」（父亲/母亲）。</summary>
public sealed class SysUserInput
{
    [Required(ErrorMessage = "请输入昵称")]
    [StringLength(100, ErrorMessage = "昵称不能超过 100 字")]
    public string Nickname { get; set; } = string.Empty;

    [StringLength(30, ErrorMessage = "手机号不能超过 30 位")]
    public string? Mobile { get; set; }

    [Required(ErrorMessage = "请选择用户类型")]
    [Range(1, 5, ErrorMessage = "未知的用户类型")]
    public int UserType { get; set; }

    /// <summary>家长档案默认关系（父亲/母亲）：仅用户类型为「家长」时生效，默认「父亲」</summary>
    public string? RelationDefault { get; set; }

    public int Status { get; set; } = (int)CommonStatus.Enabled;
}

public sealed class UserListDto
{
    public long Id { get; set; }

    public long TenantId { get; set; }

    public string Nickname { get; set; } = string.Empty;

    public string? Mobile { get; set; }

    public string? AvatarUrl { get; set; }

    public int UserType { get; set; }

    /// <summary>身份中文名（W 端「个人资料」优先展示它，英文枚举名会直接漏到界面上）</summary>
    public string UserTypeName => EnumDisplay.UserTypeText(UserType);

    public int Status { get; set; }

    public DateTime? LastLoginTime { get; set; }

    public DateTime CreatedTime { get; set; }

    /// <summary>性别（1=男，2=女；由关联老师/学生档案或家长称谓推断，用于前端区分头像颜色）</summary>
    public int? Gender { get; set; }

    /// <summary>家长档案默认关系（父亲/母亲），仅 UserType=Parent 有值</summary>
    public string? RelationDefault { get; set; }

    public List<string> Roles { get; set; } = [];
}

public sealed class RoleDto
{
    public long Id { get; set; }

    public string RoleCode { get; set; } = string.Empty;

    public string RoleName { get; set; } = string.Empty;

    public int Status { get; set; }

    public string? Description { get; set; }

    public List<string> Permissions { get; set; } = [];
}

/// <summary>新增角色入参（角色编码在同租户内唯一，用于权限判断与默认角色回溯）</summary>
public sealed class RoleInput
{
    public string RoleCode { get; set; } = string.Empty;

    public string RoleName { get; set; } = string.Empty;

    public int Status { get; set; } = (int)CommonStatus.Enabled;

    public string? Description { get; set; }
}

public sealed class OperationLogDto
{
    public long Id { get; set; }

    public long UserId { get; set; }

    /// <summary>操作人昵称（左连 SysUser 带出，日志页直接可读）</summary>
    public string? UserName { get; set; }

    public string Module { get; set; } = string.Empty;

    public string Action { get; set; } = string.Empty;

    public string? BusinessType { get; set; }

    public long? BusinessId { get; set; }

    public string? RequestPath { get; set; }

    public string? RequestMethod { get; set; }

    public string? RequestIp { get; set; }

    public string? UserAgent { get; set; }

    public string? OldValue { get; set; }

    public string? NewValue { get; set; }

    public bool? Result { get; set; }

    public string? ErrorMessage { get; set; }

    public DateTime CreatedTime { get; set; }
}

/// <summary>操作日志查询：在关键字之外补充模块与结果两个高频筛选项</summary>
public sealed class OperationLogQueryInput : PagedRequest
{
    public string? Module { get; set; }

    /// <summary>null=全部；true=仅成功；false=仅失败</summary>
    public bool? Result { get; set; }
}

public sealed class AssignRoleInput
{
    public List<long> RoleIds { get; set; } = [];
}

/// <summary>菜单节点（角色管理页的「菜单分配给角色」勾选树数据源）</summary>
public sealed class MenuNodeDto
{
    public string Code { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string Path { get; set; } = string.Empty;

    public string Icon { get; set; } = string.Empty;

    public string Group { get; set; } = string.Empty;

    public string GroupName { get; set; } = string.Empty;

    /// <summary>未配置时该菜单默认对哪些角色可见</summary>
    public List<string> DefaultRoles { get; set; } = [];
}

/// <summary>角色已分配的菜单（含「是否已显式配置」标记）</summary>
public sealed class RoleMenuDto
{
    public long RoleId { get; set; }

    public string RoleCode { get; set; } = string.Empty;

    public string RoleName { get; set; } = string.Empty;

    /// <summary>是否已显式配置（false 表示该角色当前走菜单默认可见范围）</summary>
    public bool Configured { get; set; }

    public List<string> MenuCodes { get; set; } = [];
}

public sealed class AssignRoleMenuInput
{
    /// <summary>该角色可见的菜单编码集合（传空数组 = 该角色看不到任何后台菜单）</summary>
    public List<string> MenuCodes { get; set; } = [];
}





public sealed class JobReportDto
{
    public bool Enabled { get; set; } = true;
    public string? Error { get; set; }
    public string ServerTime { get; set; } = "";
    public int ActiveServers { get; set; }
    public List<string> ServerNames { get; set; } = [];
    public JobStatsDto Stats { get; set; } = new();
    public List<RecurringJobRow> Recurring { get; set; } = [];
    public List<JobRunRow> Recent { get; set; } = [];
}

public sealed class JobStatsDto
{
    public long Succeeded { get; set; }
    public long Failed { get; set; }
    public long Processing { get; set; }
    public long Enqueued { get; set; }
}

public sealed class RecurringJobRow
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Cron { get; set; } = "";
    public string CronText { get; set; } = "";
    public DateTime? LastExecution { get; set; }
    public DateTime? NextExecution { get; set; }
    public string? LastJobId { get; set; }
    public string LastState { get; set; } = "never";
}

public sealed class JobRunRow
{
    public string JobId { get; set; } = "";
    public string Name { get; set; } = "";
    public string State { get; set; } = "";
    public DateTime? At { get; set; }
    public string? Error { get; set; }
}

/// <summary>所属机构（租户）信息</summary>
public sealed class TenantDto
{
    public long Id { get; set; }

    public string TenantCode { get; set; } = string.Empty;

    public string TenantName { get; set; } = string.Empty;

    public string? ContactName { get; set; }

    public string? ContactPhone { get; set; }

    public int Status { get; set; }

    public DateTime? ExpireTime { get; set; }

    public DateTime CreatedTime { get; set; }
}

/// <summary>新增 / 编辑所属机构（租户）入参</summary>
public sealed class TenantInput
{
    public string? TenantCode { get; set; }

    [Required(ErrorMessage = "请输入机构名称")]
    [StringLength(100, ErrorMessage = "机构名称不能超过 100 字")]
    public string TenantName { get; set; } = string.Empty;

    [StringLength(50, ErrorMessage = "联系人不能超过 50 字")]
    public string? ContactName { get; set; }

    [StringLength(30, ErrorMessage = "联系电话不能超过 30 位")]
    public string? ContactPhone { get; set; }

    public int Status { get; set; } = (int)CommonStatus.Enabled;

    public DateTime? ExpireTime { get; set; }

    /// <summary>新增机构时的初始工作室管理员姓名（不填则取 ContactName 或「机构名称 + 管理员」）</summary>
    [StringLength(50, ErrorMessage = "管理员姓名不能超过 50 字")]
    public string? AdminName { get; set; }

    /// <summary>新增机构时的初始工作室管理员手机号（允许跨机构重复，默认密码 glt@2026）</summary>
    [StringLength(30, ErrorMessage = "管理员手机号不能超过 30 位")]
    public string? AdminMobile { get; set; }
}
