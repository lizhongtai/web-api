namespace web_core_V2.Core.Domain.Enums;

/// <summary>
/// 枚举 → 中文显示名（三端统一出口）。
///
/// 为什么必须集中一层：DTO 上的 `XxxName` 字段是前端**直接渲染**的文案，
/// 而它们此前都是 `((SomeEnum)value).ToString()` —— 拿到的是英文枚举名。
/// 于是「课程详情 → 变更记录」显示 Create / Reschedule，
/// 「扫码签到」提示显示「签到成功（Present）」，
/// W 端「个人资料」身份显示 Teacher、「考勤/报表」状态显示 Present…
/// 这些正是用户反馈的「英文状态文案」（如 Create）。
///
/// 约定：**任何要展示给用户的枚举名一律走本类**，不要再写 `.ToString()`。
/// 变更类型的措辞与 W 端 `ScheduleDetailDialog.changeTypeText` 完全一致，
/// 避免同一件事在三端出现两种叫法。
/// </summary>
public static class EnumDisplay
{
    /// <summary>用户主类型（身份）：SuperAdmin / TenantAdmin / Teacher / Student / Parent</summary>
    public static string UserTypeText(int value) => (UserType)value switch
    {
        UserType.SuperAdmin => "超级管理员",
        UserType.TenantAdmin => "机构管理员",
        UserType.Teacher => "老师",
        UserType.Student => "学生",
        UserType.Parent => "家长",
        _ => "成员"
    };

    /// <summary>排课变更类型：与 W 端 changeTypeText 同一套措辞</summary>
    public static string ChangeTypeText(int value) => (ScheduleChangeType)value switch
    {
        ScheduleChangeType.Create => "创建排课",
        ScheduleChangeType.Update => "修改排课",
        ScheduleChangeType.Reschedule => "挪课",
        ScheduleChangeType.Cancel => "取消课程",
        ScheduleChangeType.StudentChanged => "调整学员",
        ScheduleChangeType.Complete => "结课",
        _ => "变更"
    };

    /// <summary>考勤状态（与前端 utils/status.ts 的 attendanceStatus 一致）</summary>
    public static string AttendanceText(int value) => (AttendanceStatus)value switch
    {
        AttendanceStatus.NotSigned => "未签到",
        AttendanceStatus.Present => "已签到",
        AttendanceStatus.Late => "迟到",
        AttendanceStatus.Leave => "请假",
        AttendanceStatus.Absent => "缺勤",
        _ => "未知"
    };

    /// <summary>消息类型（与 MessageDto.TypeLabel 一致）</summary>
    public static string MessageTypeText(int value) => (MessageType)value switch
    {
        MessageType.System => "系统消息",
        MessageType.ScheduleChange => "课程变更",
        MessageType.Homework => "作业",
        MessageType.Attendance => "考勤",
        MessageType.Study => "学习记录",
        MessageType.Leave => "请假",
        MessageType.Notice => "通知公告",
        MessageType.ScheduleOvertime => "课程超时",
        _ => "消息"
    };

    /// <summary>签到方式（区分老师手动签 / 学生扫码 / 家长扫码）</summary>
    public static string SignInTypeText(int value) => (SignInType)value switch
    {
        SignInType.Manual => "老师签到",
        SignInType.QrCode => "学生扫码",
        SignInType.Self => "学生自助",
        SignInType.ParentQrCode => "家长扫码",
        _ => string.Empty
    };

    /// <summary>父母确认业务类型</summary>
    public static string ParentConfirmBizTypeText(int value) => (ParentConfirmBizType)value switch
    {
        ParentConfirmBizType.HomeworkComplete => "作业完成确认",
        ParentConfirmBizType.LeaveRequest => "请假确认",
        _ => "确认"
    };

    /// <summary>父母确认状态</summary>
    public static string ParentConfirmStatusText(int value) => (ParentConfirmStatus)value switch
    {
        ParentConfirmStatus.Pending => "待父母确认",
        ParentConfirmStatus.Approved => "父母已同意",
        ParentConfirmStatus.Rejected => "父母已拒绝",
        _ => "未知"
    };

    /// <summary>
    /// 站内信的出处（单据类型）。MSG_MESSAGE 没有发布人列，站内信一律由后端流程自动产生，
    /// 所以这里只报到「哪张单子」，不假造人名 —— 公告的真人发布人在 MSG_NOTICE 上。
    /// </summary>
    public static string RelatedTypeText(int value) => (RelatedType)value switch
    {
        RelatedType.Schedule => "课表",
        RelatedType.Homework => "作业",
        RelatedType.StudyRecord => "学习记录",
        RelatedType.LeaveRequest => "请假单",
        RelatedType.Notice => "公告栏",
        _ => string.Empty
    };
}
