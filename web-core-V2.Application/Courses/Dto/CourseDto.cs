using System.ComponentModel.DataAnnotations;
using web_core_V2.Core.Common.Results;

namespace web_core_V2.Application.Courses.Dto;

public sealed class CourseQueryInput : PagedRequest
{
    public int? Status { get; set; }

    public long? TeacherId { get; set; }

    /// <summary>多老师筛选（逗号分隔，如 "1,2,3"）</summary>
    public string? TeacherIds { get; set; }
}

public sealed class CourseOptionStudentDto
{
    public long StudentId { get; set; }
    public string RealName { get; set; } = string.Empty;
}

public sealed class CourseTeacherDto
{
    public long TeacherId { get; set; }
    public string TeacherNo { get; set; } = string.Empty;
    public string RealName { get; set; } = string.Empty;
    public int Gender { get; set; }
    public string? Mobile { get; set; }
    public bool IsPrimary { get; set; }
}

public sealed class CourseSimpleDto
{
    public long Id { get; set; }

    public string CourseName { get; set; } = string.Empty;

    public int DurationMinutes { get; set; }

    public long TeacherId { get; set; }

    public string? TeacherName { get; set; }

    public List<CourseTeacherDto> Teachers { get; set; } = [];

    public string? Subject { get; set; }
    public int CourseType { get; set; }
    public string? Location { get; set; }
    public List<CourseOptionStudentDto> Students { get; set; } = [];
}

public class CourseListDto
{
    public long Id { get; set; }

    public long TeacherId { get; set; }

    public string? TeacherName { get; set; }

    public List<CourseTeacherDto> Teachers { get; set; } = [];

    public string CourseNo { get; set; } = string.Empty;

    public string CourseName { get; set; } = string.Empty;

    public string? Subject { get; set; }

    public int CourseType { get; set; }

    public int DurationMinutes { get; set; }

    public decimal Price { get; set; }

    public string? Location { get; set; }

    public int Status { get; set; }

    public int StudentCount { get; set; }

    /// <summary>本课程所有在读学员剩余课时合计</summary>
    public decimal TotalRemainingHours { get; set; }

    /// <summary>本课程所有在读学员总购课课时合计</summary>
    public decimal TotalPurchasedHours { get; set; }

    /// <summary>本课程剩余课时 <= 3 的学员人数</summary>
    public int LowHoursStudentCount { get; set; }

    /// <summary>本课程在读学员摘要（含剩余/总课时与联系方式，供列表头像与名片弹窗展示）</summary>
    public List<CourseStudentDto> Students { get; set; } = [];

    public DateTime CreatedTime { get; set; }
}

public sealed class CourseDetailDto : CourseListDto
{
    public string? Description { get; set; }
}

public sealed class CourseStudentDto
{
    public long StudentId { get; set; }

    public string StudentNo { get; set; } = string.Empty;

    public string RealName { get; set; } = string.Empty;

    public int Gender { get; set; }

    public string? Grade { get; set; }

    public string? Mobile { get; set; }

    public decimal TotalHours { get; set; }

    public decimal UsedHours { get; set; }

    public decimal RemainingHours { get; set; }

    public int Status { get; set; }
}

public sealed class CourseStudentHoursPatch
{
    public long StudentId { get; set; }

    /// <summary>调整后的目标剩余课时（需 >= 0）</summary>
    public decimal RemainingHours { get; set; }
}

public sealed class CourseInput
{
    public string? CourseNo { get; set; }

    /// <summary>主讲老师 ID（兼容单老师传参）</summary>
    public long? TeacherId { get; set; }

    /// <summary>授课老师 ID 列表（支持一门课程绑定多位老师，第一位为主讲）</summary>
    public List<long>? TeacherIds { get; set; }

    [Required(ErrorMessage = "请输入课程名称")]
    public string CourseName { get; set; } = string.Empty;

    public string? Subject { get; set; }

    public int CourseType { get; set; } = 1;

    public int DurationMinutes { get; set; } = 60;

    public decimal Price { get; set; }

    public string? Location { get; set; }

    public string? Description { get; set; }

    public int Status { get; set; } = 1;

    /// <summary>编辑课程时可选同步调整在读学员的剩余课时</summary>
    public List<CourseStudentHoursPatch>? StudentHours { get; set; }
}

public sealed class CourseStudentInput
{
    public long StudentId { get; set; }

    public DateTime? StartDate { get; set; }

    public string? Remark { get; set; }

    /// <summary>是否同时开通课时账户（doc 40）</summary>
    public bool OpenAccount { get; set; }

    public decimal TotalHours { get; set; }
}

/* ═══ 课程统计与课酬账本 DTO（/api/courses/statistics） ═══ */

public sealed class CourseStatisticsDto
{
    public string From { get; set; } = string.Empty;
    public string To { get; set; } = string.Empty;
    public decimal CompletedAmount { get; set; }
    public decimal EstimatedAmount { get; set; }
    public decimal TotalHours { get; set; }
    public decimal CompletedHours { get; set; }
    public decimal UpcomingHours { get; set; }
    public int TeachingDays { get; set; }
    public int TotalLessons { get; set; }
    public int CompletedLessons { get; set; }
    public int UpcomingLessons { get; set; }
    public int CancelledLessons { get; set; }
    public decimal AvgUnitPrice { get; set; }
    public int AttendanceRate { get; set; }
    public int LowHoursStudentCount { get; set; }
    public List<CourseStatDayDto> Days { get; set; } = [];
    public List<CourseStatStudentDto> Students { get; set; } = [];
    public List<CourseStatCourseDto> Courses { get; set; } = [];
}

public sealed class CourseStatDayDto
{
    public string Date { get; set; } = string.Empty;
    public int LessonCount { get; set; }
    public int CompletedCount { get; set; }
    public decimal Hours { get; set; }
    public decimal Amount { get; set; }
    public List<CourseStatDayLessonDto> Lessons { get; set; } = [];
}

public sealed class CourseStatDayLessonDto
{
    public long ScheduleId { get; set; }
    public long CourseId { get; set; }
    public string CourseName { get; set; } = string.Empty;
    public long TeacherId { get; set; }
    public string? TeacherName { get; set; }
    public int TeacherGender { get; set; }
    public string StartTime { get; set; } = string.Empty;
    public string EndTime { get; set; } = string.Empty;
    public int Status { get; set; }
    public decimal Hours { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal Amount { get; set; }
    public int StudentCount { get; set; }
    public List<string> StudentNames { get; set; } = [];
}

public sealed class CourseStatStudentDto
{
    public long StudentId { get; set; }
    public string StudentNo { get; set; } = string.Empty;
    public string RealName { get; set; } = string.Empty;
    public int Gender { get; set; }
    public string? AvatarUrl { get; set; }
    public string? Grade { get; set; }
    public string? SchoolName { get; set; }
    public string? Mobile { get; set; }
    public int LessonCount { get; set; }
    public int CompletedCount { get; set; }
    public decimal Hours { get; set; }
    public decimal Amount { get; set; }
    public decimal EstimatedAmount { get; set; }
    public decimal RemainingHours { get; set; }
    public bool LowHours { get; set; }
    public List<string> CourseNames { get; set; } = [];
}

public sealed class CourseStatCourseDto
{
    public long CourseId { get; set; }
    public string CourseName { get; set; } = string.Empty;
    public long TeacherId { get; set; }
    public string? TeacherName { get; set; }
    public int TeacherGender { get; set; }
    public decimal UnitPrice { get; set; }
    public int LessonCount { get; set; }
    public decimal Hours { get; set; }
    public decimal Amount { get; set; }
    public int StudentCount { get; set; }
}
