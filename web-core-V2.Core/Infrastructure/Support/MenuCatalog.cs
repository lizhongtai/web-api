using web_core_V2.Core.Domain.Constants;

namespace web_core_V2.Core.Infrastructure.Support;

/// <summary>
/// 后台菜单条目（与前端 teacher-hub-admin/src/router 的 meta.menuCode 一一对应）
/// </summary>
public sealed record MenuDefinition(
    string Code,
    string Name,
    string Path,
    string Icon,
    string Group,
    string GroupName,
    string[] DefaultRoles);

/// <summary>
/// 后台菜单目录（「菜单分配给角色」的单一事实来源）。
///
/// 说明：
/// - 菜单编码是稳定契约，前端路由用它做 meta.menuCode，后端用它落库 SYS_ROLE_MENU；
///   改动路径/图标不影响已保存的分配结果，只有改 Code 才需要同步数据；
/// - DefaultRoles 是「该角色尚未被显式配置菜单时」的兜底可见范围，保证新装环境可用。
/// </summary>
public static class MenuCatalog
{
    public const string GroupOverview = "overview";
    public const string GroupTeaching = "teaching";
    public const string GroupContent = "content";
    public const string GroupSystem = "system";

    private const string SuperAdmin = AppConstants.Role.SuperAdmin;
    private const string TenantAdmin = AppConstants.Role.TenantAdmin;
    private const string Teacher = AppConstants.Role.Teacher;

    /// <summary>管理员（超级管理员 + 工作室管理员）默认可见全部菜单</summary>
    private static readonly string[] AdminRoles = [SuperAdmin, TenantAdmin];

    public static readonly IReadOnlyList<MenuDefinition> All =
    [
        new("dashboard", "数据概览", "/dashboard", "DataLine", GroupOverview, "概览", [SuperAdmin, TenantAdmin, Teacher]),
        new("ai.chat", "AI对话", "/ai-chat", "MagicStick", GroupOverview, "概览", [SuperAdmin, TenantAdmin, Teacher]),
        new("ai.usage", "AI用量", "/ai-usage", "DataAnalysis", GroupOverview, "概览", [SuperAdmin, TenantAdmin, Teacher]),

        new("teachers", "老师管理", "/teachers", "Avatar", GroupTeaching, "教学管理", AdminRoles),
        new("students", "学生管理", "/students", "User", GroupTeaching, "教学管理", [SuperAdmin, TenantAdmin, Teacher]),
        new("parents", "家长管理", "/parents", "UserFilled", GroupTeaching, "教学管理", AdminRoles),
        new("courses", "课程管理", "/courses", "Collection", GroupTeaching, "教学管理", [SuperAdmin, TenantAdmin, Teacher]),
        new("schedules", "排课管理", "/schedules", "Calendar", GroupTeaching, "教学管理", [SuperAdmin, TenantAdmin, Teacher]),
        new("attendance", "签到管理", "/attendance", "CircleCheck", GroupTeaching, "教学管理", [SuperAdmin, TenantAdmin, Teacher]),
        new("homework", "作业管理", "/homework", "Document", GroupTeaching, "教学管理", [SuperAdmin, TenantAdmin, Teacher]),
        new("reports", "学习报告", "/reports", "TrendCharts", GroupTeaching, "教学管理", [SuperAdmin, TenantAdmin, Teacher]),
        new("points", "积分管理", "/points", "Award", GroupTeaching, "教学管理", [SuperAdmin, TenantAdmin, Teacher]),

        new("notices", "通知管理", "/notices", "Bell", GroupContent, "内容与消息", [SuperAdmin, TenantAdmin, Teacher]),
        new("messages", "消息中心", "/messages", "ChatDotRound", GroupContent, "内容与消息", [SuperAdmin, TenantAdmin, Teacher]),

        new("system.tenants", "机构管理", "/system/tenants", "OfficeBuilding", GroupSystem, "系统管理", AdminRoles),
        new("system.users", "用户管理", "/system/users", "Setting", GroupSystem, "系统管理", AdminRoles),
        new("system.roles", "角色管理", "/system/roles", "Key", GroupSystem, "系统管理", AdminRoles),
        new("system.jobs", "任务中心", "/system/jobs", "Clock", GroupSystem, "系统管理", AdminRoles),
        new("system.logs", "操作日志", "/system/logs", "Tickets", GroupSystem, "系统管理", AdminRoles)
    ];

    public static bool Exists(string? code)
        => !string.IsNullOrWhiteSpace(code) && All.Any(x => x.Code == code);

    /// <summary>规范化菜单编码集合（去重 + 过滤非法编码 + 保持目录顺序）</summary>
    public static List<string> Normalize(IEnumerable<string>? codes)
    {
        if (codes is null)
        {
            return [];
        }

        var wanted = codes.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);

        return All.Where(x => wanted.Contains(x.Code)).Select(x => x.Code).ToList();
    }

    /// <summary>角色默认可见菜单（未显式配置时的兜底）</summary>
    public static List<string> DefaultsFor(string roleCode)
        => All.Where(x => x.DefaultRoles.Contains(roleCode)).Select(x => x.Code).ToList();

    /// <summary>全部菜单编码（超级管理员 / 工作室管理员直接用这个）</summary>
    public static List<string> AllCodes() => All.Select(x => x.Code).ToList();
}
