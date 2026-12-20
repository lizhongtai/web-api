namespace web_core_V2.Core.Domain.Enums;

/// <summary>
/// 用户主类型（doc 4：业务角色）
/// </summary>
public enum UserType
{
    SuperAdmin = 1,
    TenantAdmin = 2,
    Teacher = 3,
    Student = 4,
    Parent = 5
}

/// <summary>
/// 通用状态：1 启用 / 0 停用
/// </summary>
public enum CommonStatus
{
    Disabled = 0,
    Enabled = 1
}

/// <summary>
/// 课程实例状态（doc 9：冲突排除 Cancelled / Leave，其余均参与冲突计算）
/// </summary>
public enum ScheduleStatus
{
    /// <summary>已排课</summary>
    Scheduled = 1,

    /// <summary>进行中</summary>
    InProgress = 2,

    /// <summary>已完成</summary>
    Completed = 3,

    /// <summary>已取消</summary>
    Cancelled = 4,

    /// <summary>已调课（原课程被调走）</summary>
    Rescheduled = 5,

    /// <summary>已请假</summary>
    Leave = 6
}

/// <summary>
/// 排课来源（doc 12：调课必须新增 SourceType=Rescheduled 的实例）
/// </summary>
public enum ScheduleSourceType
{
    Manual = 1,
    Rule = 2,
    Rescheduled = 3,
    Makeup = 4
}

/// <summary>
/// 周期重复方式（doc 11）
/// </summary>
public enum RepeatType
{
    None = 0,
    Daily = 1,
    Weekly = 2,
    Monthly = 3
}

/// <summary>
/// 排课变更类型（doc 12）
/// </summary>
public enum ScheduleChangeType
{
    Create = 1,
    Update = 2,
    Reschedule = 3,
    Cancel = 4,
    StudentChanged = 5,
    Complete = 6
}

/// <summary>
/// 排课成员状态
/// </summary>
public enum ScheduleStudentStatus
{
    Normal = 1,
    Leave = 2,
    Removed = 3
}

/// <summary>
/// 请假单状态（doc 13）
/// </summary>
public enum LeaveRequestStatus
{
    Pending = 1,
    Approved = 2,
    Rejected = 3,
    Cancelled = 4
}

/// <summary>
/// 补课后影响
/// </summary>
public enum MakeupStatus
{
    Pending = 1,
    Done = 2,
    Cancelled = 3
}

/// <summary>
/// 考勤状态
/// </summary>
public enum AttendanceStatus
{
    NotSigned = 0,
    Present = 1,
    Late = 2,
    Leave = 3,
    Absent = 4
}

/// <summary>
/// 签到方式
/// </summary>
public enum SignInType
{
    /// <summary>老师/管理员手动签到</summary>
    Manual = 1,

    /// <summary>学生扫码签到</summary>
    QrCode = 2,

    /// <summary>学生自助签到</summary>
    Self = 3,

    /// <summary>家长扫码签到</summary>
    ParentQrCode = 4
}

/// <summary>
/// 二维码状态（doc 7.4：Created → Active → Expired / Disabled / Exhausted）
/// </summary>
public enum QrCodeStatus
{
    Created = 0,
    Active = 1,
    Expired = 2,
    Disabled = 3,
    Exhausted = 4
}

/// <summary>
/// 报告类型
/// </summary>
public enum ReportType
{
    Student = 1,
    Parent = 2,
    Teacher = 3,
    Tenant = 4
}

/// <summary>
/// 报告对象类型
/// </summary>
public enum ReportTargetType
{
    Student = 1,
    Teacher = 2,
    Course = 3,
    Tenant = 4
}

/// <summary>
/// 报告统计周期（doc 8.2）
/// </summary>
public enum ReportPeriodType
{
    Week = 1,
    Month = 2,
    Term = 3,
    Custom = 4
}

/// <summary>
/// 报告状态
/// </summary>
public enum ReportStatus
{
    Generating = 1,
    Generated = 2,
    Failed = 3
}

/// <summary>
/// 知识点掌握状态（doc 8.4）
/// </summary>
public enum KnowledgeMastery
{
    Mastered = 1,
    Learning = 2,
    NeedImprove = 3
}

/// <summary>
/// 报告评价类型（doc 8.7 RPT_REPORT_COMMENT）
/// </summary>
public enum ReportCommentType
{
    TeacherComment = 1,
    Suggestion = 2,
    ParentFeedback = 3
}

/// <summary>
/// Outbox 事件状态（doc 11）
/// </summary>
public enum OutboxStatus
{
    Pending = 1,
    Processed = 2,
    Failed = 3
}

/// <summary>
/// 导出任务状态（doc 18）
/// </summary>
public enum ExportStatus
{
    Pending = 1,
    Running = 2,
    Success = 3,
    Failed = 4
}

/// <summary>
/// 作业状态
/// </summary>
public enum HomeworkStatus
{
    Draft = 0,
    Published = 1,
    Closed = 2
}

/// <summary>
/// 学生作业状态（待办）
/// </summary>
public enum HomeworkStudentStatus
{
    Pending = 1,
    Submitted = 2,
    Reviewed = 3
}

/// <summary>
/// 提交状态
/// </summary>
public enum SubmissionStatus
{
    Draft = 1,
    Submitted = 2,
    Reviewed = 3
}

/// <summary>
/// 批改状态
/// </summary>
public enum ReviewStatus
{
    Pending = 1,
    Reviewed = 2
}

/// <summary>
/// 父母确认业务类型：学生发起的敏感操作需先经绑定父母确认（未绑定父母则直达教师端）。
/// </summary>
public enum ParentConfirmBizType
{
    /// <summary>标记作业完成</summary>
    HomeworkComplete = 1,

    /// <summary>请假申请</summary>
    LeaveRequest = 2
}

/// <summary>
/// 父母确认状态流转：Pending →（父母处理）→ Approved（此时才推送到教师端）/ Rejected（终止）。
/// </summary>
public enum ParentConfirmStatus
{
    Pending = 1,
    Approved = 2,
    Rejected = 3
}

/// <summary>
/// 档案 / 错题状态
/// </summary>
public enum StudyStatus
{
    Normal = 1,
    Mastered = 2,
    Archived = 3
}

/// <summary>
/// 学习记录标签类型
/// </summary>
public enum StudyTagType
{
    Performance = 1,
    Weakness = 2,
    Plan = 3
}

/// <summary>
/// 消息类型
/// </summary>
public enum MessageType
{
    System = 1,
    ScheduleChange = 2,
    Homework = 3,
    Attendance = 4,
    Study = 5,
    Leave = 6,

    /// <summary>通知公告（按角色广播，正文为富文本 HTML）</summary>
    Notice = 7,

    /// <summary>
    /// 课程超时未结束提醒（定时任务 → 老师）。
    /// 同时作为幂等键的一部分：同一 Schedule 只发一条，不会重复打扰。
    /// </summary>
    ScheduleOvertime = 8
}

/// <summary>
/// 消息关联业务类型
/// </summary>
public enum RelatedType
{
    None = 0,
    Schedule = 1,
    Homework = 2,
    StudyRecord = 3,
    LeaveRequest = 4,

    /// <summary>关联 MSG_NOTICE（RelatedId = 通知 Id）</summary>
    Notice = 5
}

/// <summary>
/// 通知公告状态
/// </summary>
public enum NoticeStatus
{
    /// <summary>已撤回</summary>
    Revoked = 0,

    /// <summary>已发布</summary>
    Published = 1
}

/// <summary>
/// 通知可见范围（发布时选择的投放对象）
/// </summary>
public enum NoticeAudience
{
    /// <summary>全机构（按角色）</summary>
    Role = 1
}

/// <summary>
/// 提醒任务状态（doc 31.3 失败补偿）
/// </summary>
public enum NotificationStatus
{
    Pending = 1,
    Sent = 2,
    Failed = 3,
    Cancelled = 4
}

/// <summary>
/// 课时流水类型（doc 40）
/// </summary>
public enum CourseTransactionType
{
    Recharge = 1,
    Consumption = 2,
    Refund = 3,
    Freeze = 4,
    Unfreeze = 5
}

/// <summary>
/// 排课 / 课时 / 签到 时间重复
/// </summary>
public enum ResultStatus
{
    Success = 0
}
