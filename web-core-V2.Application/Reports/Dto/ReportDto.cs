using web_core_V2.Core.Common.Results;

namespace web_core_V2.Application.Reports.Dto;

public sealed class ReportPeriodInput
{
    /// <summary>1 本周 2 本月 3 本学期 4 自定义（doc 8.2）</summary>
    public int PeriodType { get; set; } = 2;

    public DateTime? From { get; set; }

    public DateTime? To { get; set; }
}

public sealed class KnowledgeMasteryDto
{
    public long TagId { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>1 已掌握 2 学习中 3 需加强</summary>
    public int Status { get; set; }

    public string StatusName => Status switch
    {
        1 => "已掌握",
        3 => "需加强",
        _ => "学习中"
    };

    public int OccurrenceCount { get; set; }

    public decimal MasteryScore { get; set; }
}

public sealed class ReportTrendPointDto
{
    public string Date { get; set; } = string.Empty;

    public int CourseCount { get; set; }

    public int AttendanceCount { get; set; }

    public int HomeworkSubmitCount { get; set; }

    public decimal AverageScore { get; set; }
}

public sealed class ReportMetricDto
{
    public string MetricCode { get; set; } = string.Empty;

    public string MetricName { get; set; } = string.Empty;

    public decimal MetricValue { get; set; }

    public string? MetricValueText { get; set; }

    public string? Unit { get; set; }
}

/// <summary>学生学习报告（doc 8.4）</summary>
public sealed class StudentReportDto
{
    public long StudentId { get; set; }

    public string StudentName { get; set; } = string.Empty;

    public int PeriodType { get; set; }

    public DateTime StartDate { get; set; }

    public DateTime EndDate { get; set; }

    public string PeriodLabel { get; set; } = string.Empty;

    #region 课程（doc 8.3）

    public int CourseTotal { get; set; }

    public int CourseCompleted { get; set; }

    public int CourseCancelled { get; set; }

    public int CourseLeave { get; set; }

    public int CourseMakeup { get; set; }

    public decimal TotalHours { get; set; }

    #endregion

    #region 出勤

    public int AttendancePresent { get; set; }

    public int AttendanceLate { get; set; }

    public int AttendanceAbsent { get; set; }

    public int AttendanceLeave { get; set; }

    public decimal AttendanceRate { get; set; }

    #endregion

    #region 作业

    public int HomeworkAssigned { get; set; }

    public int HomeworkSubmitted { get; set; }

    public int HomeworkOverdue { get; set; }

    public decimal AverageScore { get; set; }

    public decimal? MaxScore { get; set; }

    public decimal? MinScore { get; set; }

    #endregion

    public List<KnowledgeMasteryDto> Knowledge { get; set; } = [];

    public List<ReportTrendPointDto> Trend { get; set; } = [];

    public List<ReportMetricDto> Metrics { get; set; } = [];

    public string? TeacherComment { get; set; }

    public string? Suggestion { get; set; }
}

/// <summary>家长报告：不暴露教师内部管理指标（doc 8.6）</summary>
public sealed class ParentReportDto
{
    public long StudentId { get; set; }

    public string StudentName { get; set; } = string.Empty;

    public string PeriodLabel { get; set; } = string.Empty;

    public int CourseTotal { get; set; }

    public int AttendanceCount { get; set; }

    public decimal AttendanceRate { get; set; }

    public int HomeworkSubmitted { get; set; }

    public decimal AverageScore { get; set; }

    public string? TeacherComment { get; set; }

    public string? Suggestion { get; set; }
}

/// <summary>老师报告：教学管理与干预（doc 8.5）</summary>
public sealed class TeacherReportDto
{
    public long TeacherId { get; set; }

    public string TeacherName { get; set; } = string.Empty;

    public string PeriodLabel { get; set; } = string.Empty;

    public int CourseTotal { get; set; }

    public int StudentCount { get; set; }

    public decimal AttendanceRate { get; set; }

    public decimal HomeworkSubmitRate { get; set; }

    /// <summary>需要关注：连续缺勤</summary>
    public int ContinuousAbsentCount { get; set; }

    /// <summary>作业连续未交</summary>
    public int ContinuousMissingHomeworkCount { get; set; }

    /// <summary>成绩明显下降</summary>
    public int ScoreDeclinedCount { get; set; }

    /// <summary>待跟进学习记录</summary>
    public int PendingStudyRecordCount { get; set; }

    public List<string> FocusStudentNames { get; set; } = [];

    public List<TeacherStudentReportDto> Students { get; set; } = [];
}

public sealed class TeacherStudentReportDto
{
    public long StudentId { get; set; }

    public string StudentName { get; set; } = string.Empty;

    public int CourseTotal { get; set; }

    public int AttendanceCount { get; set; }

    public decimal AttendanceRate { get; set; }

    public int HomeworkSubmitted { get; set; }

    public decimal AverageScore { get; set; }
}

/// <summary>机构报告（doc 8.3）</summary>
public sealed class TenantReportDto
{
    public string PeriodLabel { get; set; } = string.Empty;

    public int TeacherCount { get; set; }

    public int StudentCount { get; set; }

    public int CourseTotal { get; set; }

    public int CourseCompleted { get; set; }

    public int CourseCancelled { get; set; }

    public decimal AttendanceRate { get; set; }

    public decimal HomeworkSubmitRate { get; set; }

    public decimal TotalHours { get; set; }

    public List<ReportMetricDto> Metrics { get; set; } = [];
}

public sealed class GeneratedReportDto
{
    public long ReportId { get; set; }

    public int ReportType { get; set; }

    public int PeriodType { get; set; }

    public DateTime StartDate { get; set; }

    public DateTime EndDate { get; set; }

    public DateTime GeneratedTime { get; set; }
}

public sealed class PagedReportResult<T>
{
    public List<T> Items { get; set; } = [];

    public long Total { get; set; }
}




public sealed class AttendanceRecordDto
{
    public long ScheduleId { get; set; }

    public string CourseName { get; set; } = string.Empty;

    public DateTime StartTime { get; set; }

    public int Status { get; set; }

    public string StatusName { get; set; } = string.Empty;

    public DateTime? SignInTime { get; set; }

    public int SignInType { get; set; }
}

public sealed class HomeworkRecordDto
{
    public long HomeworkId { get; set; }

    public string Title { get; set; } = string.Empty;

    public DateTime? Deadline { get; set; }

    public int Status { get; set; }

    public DateTime? SubmitTime { get; set; }

    public decimal? Score { get; set; }

    public bool IsLate { get; set; }
}
