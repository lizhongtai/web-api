namespace web_core_V2.Core.Domain.Constants;

/// <summary>
/// 系统常量（doc 36/37）
/// </summary>
public static class AppConstants
{
    /// <summary>默认租户，单老师 MVP 阶段只有一个工作室</summary>
    public const long DefaultTenantId = 1;

    /// <summary>新建普通用户的默认密码</summary>
    public const string DefaultPassword = "glt@2026";

    /// <summary>系统内置唯一初始管理员账号名（不允许改密码、不允许删除）</summary>
    public const string AdminAccount = "admin";

    /// <summary>系统内置管理员默认密码</summary>
    public const string AdminDefaultPassword = "admin@123qwe";

    /// <summary>判断是否为系统内置受保护的 admin 账号</summary>
    public static bool IsBuiltInAdmin(string? nickname, string? mobile) =>
        string.Equals(nickname?.Trim(), AdminAccount, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(mobile?.Trim(), AdminAccount, StringComparison.OrdinalIgnoreCase);

    public static class Role
    {
        public const string SuperAdmin = "SUPER_ADMIN";
        public const string TenantAdmin = "TENANT_ADMIN";
        public const string Teacher = "TEACHER";
        public const string Student = "STUDENT";
        public const string Parent = "PARENT";
    }

    public static class Permission
    {
        public const string ScheduleView = "schedule:view";
        public const string ScheduleCreate = "schedule:create";
        public const string ScheduleUpdate = "schedule:update";
        public const string ScheduleCancel = "schedule:cancel";
        public const string ScheduleReschedule = "schedule:reschedule";

        public const string StudentView = "student:view";
        public const string StudentCreate = "student:create";
        public const string StudentUpdate = "student:update";
        public const string StudentDelete = "student:delete";

        public const string AttendanceView = "attendance:view";
        public const string AttendanceSign = "attendance:sign";
        public const string AttendanceUpdate = "attendance:update";

        public const string HomeworkView = "homework:view";
        public const string HomeworkCreate = "homework:create";
        public const string HomeworkSubmit = "homework:submit";
        public const string HomeworkReview = "homework:review";

        public const string StudyView = "study:view";
        public const string StudyCreate = "study:create";
        public const string StudyUpdate = "study:update";
    }

    public static class ClaimTypes
    {
        public const string UserId = "sub";
        public const string TenantId = "tenant_id";
        public const string UserType = "user_type";
        public const string Role = "roles";
        public const string Nickname = "nickname";
    }

    /// <summary>微信订阅消息模板编号（doc 31）</summary>
    public static class TemplateCode
    {
        public const string ScheduleReminder = "SCHEDULE_REMINDER";

        /// <summary>课程超时未结束（老师忘记点「结束上课」）</summary>
        public const string ScheduleOvertime = "SCHEDULE_OVERTIME";
        public const string ScheduleChanged = "SCHEDULE_CHANGED";
        public const string HomeworkAssigned = "HOMEWORK_ASSIGNED";
        public const string HomeworkReviewed = "HOMEWORK_REVIEWED";
        public const string AttendanceResult = "ATTENDANCE_RESULT";

        /// <summary>小程序功能更新通知（跨机构全平台广播）</summary>
        public const string AppUpdate = "APP_UPDATE";
    }

    /// <summary>提醒提前量（doc 31.2）</summary>
    public static readonly int[] ReminderLeadMinutes = [24 * 60, 60, 10];
}
