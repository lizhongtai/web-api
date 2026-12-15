using SqlSugar;
using web_core_V2.Core.Domain.Enums;

namespace web_core_V2.Core.Domain.Entities;

/// <summary>租户（doc 7.1）</summary>
[SugarTable("SYS_TENANT")]
public class SysTenant : EntityBase
{
    [SugarColumn(Length = 50)]
    public string TenantCode { get; set; } = string.Empty;

    [SugarColumn(Length = 100)]
    public string TenantName { get; set; } = string.Empty;

    [SugarColumn(Length = 50, IsNullable = true)]
    public string? ContactName { get; set; }

    [SugarColumn(Length = 30, IsNullable = true)]
    public string? ContactPhone { get; set; }

    public int Status { get; set; } = (int)CommonStatus.Enabled;

    public DateTime? ExpireTime { get; set; }
}

/// <summary>用户（doc 7.2）</summary>
[SugarTable("SYS_USER")]
public class SysUser : EntityBase
{
    [SugarColumn(Length = 100, IsNullable = true)]
    public string? OpenId { get; set; }

    [SugarColumn(Length = 100, IsNullable = true)]
    public string? UnionId { get; set; }

    [SugarColumn(Length = 100)]
    public string Nickname { get; set; } = string.Empty;

    [SugarColumn(Length = 500, IsNullable = true)]
    public string? AvatarUrl { get; set; }

    [SugarColumn(Length = 30, IsNullable = true)]
    public string? Mobile { get; set; }

    [SugarColumn(Length = 100, IsNullable = true)]
    public string? PasswordHash { get; set; }

    public int UserType { get; set; }

    public int Status { get; set; } = (int)CommonStatus.Enabled;

    public DateTime? LastLoginTime { get; set; }
}

/// <summary>角色（doc 7.3）</summary>
[SugarTable("SYS_ROLE")]
public class SysRole : EntityBase
{
    [SugarColumn(Length = 50)]
    public string RoleCode { get; set; } = string.Empty;

    [SugarColumn(Length = 100)]
    public string RoleName { get; set; } = string.Empty;

    public int Status { get; set; } = (int)CommonStatus.Enabled;

    [SugarColumn(Length = 500, IsNullable = true)]
    public string? Description { get; set; }
}

/// <summary>权限（doc 7.4）</summary>
[SugarTable("SYS_PERMISSION")]
public class SysPermission : EntityBase
{
    [SugarColumn(Length = 100)]
    public string PermissionCode { get; set; } = string.Empty;

    [SugarColumn(Length = 100)]
    public string PermissionName { get; set; } = string.Empty;

    [SugarColumn(Length = 50)]
    public string PermissionType { get; set; } = "API";

    public long? ParentId { get; set; }

    [SugarColumn(Length = 300, IsNullable = true)]
    public string? ApiPath { get; set; }

    [SugarColumn(Length = 10, IsNullable = true)]
    public string? HttpMethod { get; set; }
}

/// <summary>用户角色（doc 7.5）</summary>
[SugarTable("SYS_USER_ROLE")]
public class SysUserRole : EntityBase
{
    public long UserId { get; set; }

    public long RoleId { get; set; }
}

/// <summary>角色权限（doc 7.6）</summary>
[SugarTable("SYS_ROLE_PERMISSION")]
public class SysRolePermission : EntityBase
{
    public long RoleId { get; set; }

    public long PermissionId { get; set; }
}

/// <summary>
/// 角色-菜单（「菜单分配给角色」的落库结构）。
///
/// 说明：后台菜单是前端路由的一部分，与 SYS_PERMISSION 的 API 权限码（schedule:view 等）
/// 不是同一个维度，因此独立成表，MenuCode 对应 MenuCatalog 中定义的稳定编码。
/// 某角色一旦存在记录即视为「已配置」，保存空集合表示该角色看不到任何菜单；
/// 无记录的角色按 MenuCatalog 的默认可见范围兜底（DbSeed 会写入默认值）。
/// </summary>
[SugarTable("SYS_ROLE_MENU")]
public class SysRoleMenu : EntityBase
{
    public long RoleId { get; set; }

    [SugarColumn(Length = 100)]
    public string MenuCode { get; set; } = string.Empty;
}

/// <summary>操作日志（doc 7.7）</summary>
[SugarTable("OP_OPERATION_LOG")]
public class OperationLog : EntityBase
{
    public long UserId { get; set; }

    [SugarColumn(Length = 50)]
    public string Module { get; set; } = string.Empty;

    [SugarColumn(Length = 50)]
    public string Action { get; set; } = string.Empty;

    [SugarColumn(Length = 50, IsNullable = true)]
    public string? BusinessType { get; set; }

    public long? BusinessId { get; set; }

    [SugarColumn(Length = 500, IsNullable = true)]
    public string? RequestPath { get; set; }

    [SugarColumn(Length = 10, IsNullable = true)]
    public string? RequestMethod { get; set; }

    [SugarColumn(Length = 50, IsNullable = true)]
    public string? RequestIp { get; set; }

    [SugarColumn(Length = 500, IsNullable = true)]
    public string? UserAgent { get; set; }

    [SugarColumn(ColumnDataType = StaticConfig.CodeFirst_BigString, IsNullable = true)]
    public string? OldValue { get; set; }

    [SugarColumn(ColumnDataType = StaticConfig.CodeFirst_BigString, IsNullable = true)]
    public string? NewValue { get; set; }

    public bool? Result { get; set; }

    [SugarColumn(ColumnDataType = StaticConfig.CodeFirst_BigString, IsNullable = true)]
    public string? ErrorMessage { get; set; }
}

/// <summary>系统配置（doc 7.8）</summary>
[SugarTable("SYS_CONFIG")]
public class SysConfig : EntityBase
{
    [SugarColumn(Length = 100)]
    public string ConfigKey { get; set; } = string.Empty;

    [SugarColumn(ColumnDataType = StaticConfig.CodeFirst_BigString, IsNullable = true)]
    public string? ConfigValue { get; set; }

    [SugarColumn(Length = 50)]
    public string ConfigType { get; set; } = "STRING";

    [SugarColumn(Length = 500, IsNullable = true)]
    public string? Remark { get; set; }
}
