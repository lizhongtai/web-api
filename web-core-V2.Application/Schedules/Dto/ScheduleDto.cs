using System.ComponentModel.DataAnnotations;
using SqlSugar;
using web_core_V2.Application.Students;
using web_core_V2.Core.Common.Results;

namespace web_core_V2.Application.Schedules.Dto;

public sealed class ScheduleQueryInput : PagedRequest
{
    public DateTime? From { get; set; }

    public DateTime? To { get; set; }

    public long? CourseId { get; set; }

    public long? StudentId { get; set; }

    /// <summary>多学员筛选（逗号分隔，如 "1,2,3"）</summary>
    public string? StudentIds { get; set; }

    public long? TeacherId { get; set; }

    /// <summary>多老师筛选（逗号分隔，如 "1,2,3"）</summary>
    public string? TeacherIds { get; set; }

    public int? Status { get; set; }

    /// <summary>是否按开始时间倒序（默认 false 升序，保持日历与历史调用兼容）</summary>
    public bool Desc { get; set; } = false;
}

public sealed class CreateScheduleInput
{
    /// <summary>幂等键：重复提交返回同一条排课（doc 7 所有写接口考虑幂等）</summary>
    public string? IdempotencyKey { get; set; }

    public long? TeacherId { get; set; }

    [Required]
    [Range(1, long.MaxValue, ErrorMessage = "请选择课程")]
    public long CourseId { get; set; }

    public List<long> StudentIds { get; set; } = [];

    public DateTime StartTime { get; set; }

    public DateTime EndTime { get; set; }

    public string? Location { get; set; }

    public string? Remark { get; set; }
}

public sealed class UpdateScheduleInput
{
    public DateTime StartTime { get; set; }

    public DateTime EndTime { get; set; }

    public string? Location { get; set; }

    public string? Remark { get; set; }

    public List<long> StudentIds { get; set; } = [];
}

public sealed class CreateScheduleResultDto
{
    public long ScheduleId { get; set; }

    public string ScheduleNo { get; set; } = string.Empty;

    public bool IdempotentHit { get; set; }
}

public class ScheduleListDto
{
    public long Id { get; set; }

    public string ScheduleNo { get; set; } = string.Empty;

    public long CourseId { get; set; }

    public string CourseName { get; set; } = string.Empty;

    public long TeacherId { get; set; }

    public string TeacherName { get; set; } = string.Empty;

    public DateTime StartTime { get; set; }

    public DateTime EndTime { get; set; }

    public string? Location { get; set; }

    public int Status { get; set; }

    public int SourceType { get; set; }

    public long? ParentScheduleId { get; set; }

    public string? Remark { get; set; }

    public int StudentCount { get; set; }

    public int SignedCount { get; set; }

    /// <summary>本课次已布置的最新作业 Id（未布置为 null）</summary>
    public long? HomeworkId { get; set; }

    public List<StudentSimpleDto> Students { get; set; } = [];
}

public sealed class ScheduleDetailDto : ScheduleListDto
{
    public string? CourseSubject { get; set; }

    public DateTime? ActualStartTime { get; set; }

    public DateTime? ActualEndTime { get; set; }

    public long? RuleId { get; set; }

    /// <summary>本课次已布置的作业摘要（一节排课只允许布置一份作业）</summary>
    public ScheduleHomeworkBriefDto? Homework { get; set; }

    /// <summary>本课次课后学习反馈列表（家长/学生视角仅含本人/绑定孩子）</summary>
    public List<ScheduleFeedbackDto> Feedbacks { get; set; } = [];

    public List<ScheduleStudentDto> StudentDetails { get; set; } = [];

    public List<ScheduleChangeLogDto> ChangeLogs { get; set; } = [];
}

public sealed class ScheduleHomeworkBriefDto
{
    public long Id { get; set; }

    public string Title { get; set; } = string.Empty;

    public string? Content { get; set; }

    public DateTime? Deadline { get; set; }

    public bool ScoreEnabled { get; set; }

    public decimal? MaxScore { get; set; }

    public int SubmittedCount { get; set; }

    public int ReviewedCount { get; set; }

    public int StudentCount { get; set; }

    public List<ScheduleHomeworkFileDto> Files { get; set; } = [];
}

public sealed class ScheduleHomeworkFileDto
{
    public long Id { get; set; }

    public string FileName { get; set; } = string.Empty;

    public string FileUrl { get; set; } = string.Empty;

    public string ViewUrl { get; set; } = string.Empty;

    public string? MimeType { get; set; }

    public long Size { get; set; }
}

public sealed class ScheduleFeedbackDto
{
    public long Id { get; set; }

    public long StudentId { get; set; }

    public string StudentName { get; set; } = string.Empty;

    public string TeacherName { get; set; } = string.Empty;

    public int Rating { get; set; }

    public bool HasFlower { get; set; }

    public string? Summary { get; set; }

    public string? Performance { get; set; }

    public string? Weakness { get; set; }

    public string? NextPlan { get; set; }

    public DateTime CreatedTime { get; set; }
}

public sealed class ScheduleStudentDto
{
    public long StudentId { get; set; }

    public string RealName { get; set; } = string.Empty;

    public int Status { get; set; }

    public int AttendanceStatus { get; set; }

    public DateTime? SignInTime { get; set; }

    public int SignInType { get; set; }

    /// <summary>签到来源标识（老师签到 / 学生扫码 / 家长扫码）</summary>
    public string SignInTypeName => AttendanceStatus is (int)Core.Domain.Enums.AttendanceStatus.Present or (int)Core.Domain.Enums.AttendanceStatus.Late
        ? EnumDisplay.SignInTypeText(SignInType)
        : string.Empty;

    /// <summary>该学生在本课程的剩余课时</summary>
    public decimal RemainingHours { get; set; }

    /// <summary>该学生在本课程的总课时</summary>
    public decimal TotalHours { get; set; }

    /// <summary>本课次已有学习反馈 Id（有值则表示已发送过反馈）</summary>
    public long? FeedbackId { get; set; }

    /// <summary>本课次学习反馈星级</summary>
    public int? FeedbackRating { get; set; }

    /// <summary>本课次学习反馈是否送了小红花</summary>
    public bool FeedbackHasFlower { get; set; }
}

public sealed class ScheduleChangeLogDto
{
    public int ChangeType { get; set; }

    public string ChangeTypeName { get; set; } = string.Empty;

    public DateTime? OldStartTime { get; set; }

    public DateTime? NewStartTime { get; set; }

    public DateTime? OldEndTime { get; set; }

    public DateTime? NewEndTime { get; set; }

    public string? OldLocation { get; set; }

    public string? NewLocation { get; set; }

    public string? Reason { get; set; }

    /// <summary>操作人姓名（LeftJoin SysUser）</summary>
    public string? OperatorName { get; set; }

    public DateTime CreatedTime { get; set; }
}

/// <summary>挪课记录（谁 / 何时 / 挪课前后的排课信息）</summary>
public sealed class RescheduleRecordDto
{
    public long Id { get; set; }

    /// <summary>新课次 id（变更日志归属的排课）</summary>
    public long ScheduleId { get; set; }

    public string ScheduleNo { get; set; } = string.Empty;

    public string CourseName { get; set; } = string.Empty;

    public string? OperatorName { get; set; }

    public DateTime? OldStartTime { get; set; }

    public DateTime? OldEndTime { get; set; }

    public DateTime? NewStartTime { get; set; }

    public DateTime? NewEndTime { get; set; }

    public string? OldLocation { get; set; }

    public string? NewLocation { get; set; }

    public string? Reason { get; set; }

    /// <summary>操作时间</summary>
    public DateTime CreatedTime { get; set; }
}

public sealed class CalendarItemDto
{
    public DateTime Date { get; set; }

    public string DateLabel => Date.ToString("yyyy-MM-dd");

    public List<ScheduleListDto> Schedules { get; set; } = [];
}

public sealed class CancelInput
{
    [Required(ErrorMessage = "请填写取消原因")]
    public string Reason { get; set; } = string.Empty;
}

public sealed class RescheduleInput
{
    public DateTime NewStartTime { get; set; }

    public DateTime NewEndTime { get; set; }

    public string? Location { get; set; }

    [Required(ErrorMessage = "请填写调课原因")]
    public string Reason { get; set; } = string.Empty;
}

public sealed class MakeupInput
{
    public long StudentId { get; set; }

    public DateTime NewStartTime { get; set; }

    public DateTime NewEndTime { get; set; }

    public string? Location { get; set; }

    public string? Reason { get; set; }
}

public sealed class LeaveInput
{
    public long? StudentId { get; set; }

    [Required(ErrorMessage = "请填写请假原因")]
    public string Reason { get; set; } = string.Empty;
}

/// <summary>请假申请结果：NeedParentConfirm=true 表示已建父母确认单、等父母同意后才到教师端（2026-09 需求三）</summary>
public sealed class LeaveApplyResultDto
{
    public long? LeaveId { get; set; }

    public long? ConfirmationId { get; set; }

    public bool NeedParentConfirm { get; set; }

    public string Message { get; set; } = string.Empty;
}

public sealed class LeaveApproveInput
{
    public bool Approved { get; set; } = true;

    public string? ApproveRemark { get; set; }
}

public sealed class LeaveRequestDto
{
    public long Id { get; set; }

    public long ScheduleId { get; set; }

    public DateTime ScheduleStartTime { get; set; }

    public long StudentId { get; set; }

    public string StudentName { get; set; } = string.Empty;

    /// <summary>请假对应的课程名（join Course）。审批卡片要展示「是哪门课要请假」，
    /// 否则老师看到一堆「2026-09-23 14:00」根本无法定位是哪节课。</summary>
    public string CourseName { get; set; } = string.Empty;

    public string Reason { get; set; } = string.Empty;

    public int Status { get; set; }

    public string? ApproveRemark { get; set; }

    public DateTime CreatedTime { get; set; }
}

public sealed class ScheduleCompleteInput
{
    /// <summary>未签到学生的默认处理：true=缺勤，false=不处理</summary>
    public bool MarkAbsent { get; set; } = true;
}

public sealed class ScheduleRuleInput
{
    public long Id { get; set; }

    public long CourseId { get; set; }

    public DateTime StartDate { get; set; }

    public DateTime EndDate { get; set; }

    public List<int> Weekdays { get; set; } = [];

    public string StartTime { get; set; } = "18:00";

    public string EndTime { get; set; } = "19:00";

    public string? Location { get; set; }

    public int RepeatType { get; set; } = 2;

    public List<long> StudentIds { get; set; } = [];

    public string? Remark { get; set; }

    public int Status { get; set; } = 1;
}

public sealed class ScheduleRuleDto
{
    public long Id { get; set; }

    public long CourseId { get; set; }

    public string CourseName { get; set; } = string.Empty;

    public DateTime StartDate { get; set; }

    public DateTime EndDate { get; set; }

    /// <summary>
    /// 星期集合。数据库真实列是 SCH_SCHEDULE_RULE.WeekdaysJson，
    /// 与实体保持同一套写法：WeekdaysJson 参与映射，Weekdays 只做换算。
    /// （若让 Weekdays 直接参与投影，SqlSugar 会生成 [r].[Weekdays] 这个不存在的列 → SQL 207 报错）
    /// </summary>
    [SugarColumn(IsIgnore = true)]
    public List<int> Weekdays
    {
        get => string.IsNullOrWhiteSpace(WeekdaysJson)
            ? []
            : (global::System.Text.Json.JsonSerializer.Deserialize<List<int>>(WeekdaysJson) ?? []);
        set => WeekdaysJson = global::System.Text.Json.JsonSerializer.Serialize(value ?? []);
    }

    public string WeekdaysJson { get; set; } = "[]";

    public string StartTime { get; set; } = string.Empty;

    public string EndTime { get; set; } = string.Empty;

    public string? Location { get; set; }

    public int RepeatType { get; set; }

    public int Status { get; set; }

    public string? Remark { get; set; }
}
