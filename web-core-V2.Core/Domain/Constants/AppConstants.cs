namespace web_core_V2.Core.Domain.Constants;

/// <summary>
/// 系统常量（doc 36/37）
/// </summary>
public static class AppConstants
{
    /// <summary>默认租户，单老师 MVP 阶段只有一个工作室</summary>
    public const long DefaultTenantId = 1;

    /// <summary>默认密码（演示用，正式环境使用微信登录）</summary>
    public const string DefaultPassword = "TeacherHub@2026";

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
    }

    /// <summary>提醒提前量（doc 31.2）</summary>
    public static readonly int[] ReminderLeadMinutes = [24 * 60, 60, 10];
}
