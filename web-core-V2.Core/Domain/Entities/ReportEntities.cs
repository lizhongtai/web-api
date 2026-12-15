using SqlSugar;
using web_core_V2.Core.Domain.Enums;

namespace web_core_V2.Core.Domain.Entities;

/// <summary>学习报告主表（doc 8.7）</summary>
[SugarTable("RPT_REPORT")]
public class Report : EntityBase
{
    public int ReportType { get; set; } = (int)Enums.ReportType.Student;

    public int TargetType { get; set; } = (int)Enums.ReportTargetType.Student;

    public long TargetId { get; set; }

    public int PeriodType { get; set; } = (int)ReportPeriodType.Month;

    public DateTime StartDate { get; set; }

    public DateTime EndDate { get; set; }

    public int Status { get; set; } = (int)ReportStatus.Generated;

    public DateTime? GeneratedTime { get; set; }
}

/// <summary>报告指标（doc 8.7）</summary>
[SugarTable("RPT_REPORT_METRIC")]
public class ReportMetric : EntityBase
{
    public long ReportId { get; set; }

    [SugarColumn(Length = 100)]
    public string MetricCode { get; set; } = string.Empty;

    [SugarColumn(Length = 100)]
    public string MetricName { get; set; } = string.Empty;

    [SugarColumn(Length = 10, DecimalDigits = 2)]
    public decimal MetricValue { get; set; }

    [SugarColumn(Length = 200, IsNullable = true)]
    public string? MetricValueText { get; set; }

    [SugarColumn(Length = 20, IsNullable = true)]
    public string? Unit { get; set; }

    public int SortNo { get; set; }
}

/// <summary>报告知识点（doc 8.7）</summary>
[SugarTable("RPT_REPORT_KNOWLEDGE")]
public class ReportKnowledge : EntityBase
{
    public long ReportId { get; set; }

    public long KnowledgeTagId { get; set; }

    /// <summary>掌握状态：1 已掌握 2 学习中 3 需加强</summary>
    public int Status { get; set; } = (int)KnowledgeMastery.Learning;

    public int OccurrenceCount { get; set; }

    [SugarColumn(Length = 10, DecimalDigits = 2)]
    public decimal MasteryScore { get; set; }

    [SugarColumn(Length = 500, IsNullable = true)]
    public string? Remark { get; set; }
}

/// <summary>报告评语 / 建议（doc 8.7）</summary>
[SugarTable("RPT_REPORT_COMMENT")]
public class ReportComment : EntityBase
{
    public long ReportId { get; set; }

    public long AuthorUserId { get; set; }

    public int CommentType { get; set; } = (int)ReportCommentType.TeacherComment;

    [SugarColumn(ColumnDataType = StaticConfig.CodeFirst_BigString, IsNullable = true)]
    public string? Content { get; set; }
}

/// <summary>学生每日快照（doc 8.7，唯一键 TenantId + StudentId + Date）</summary>
[SugarTable("RPT_STUDENT_DAILY_SNAPSHOT")]
public class StudentDailySnapshot : EntityBase
{
    public long StudentId { get; set; }

    public DateTime Date { get; set; }

    public int CourseCount { get; set; }

    public int AttendanceCount { get; set; }

    public int AbsentCount { get; set; }

    public int LeaveCount { get; set; }

    public int HomeworkCount { get; set; }

    public int HomeworkSubmitCount { get; set; }

    [SugarColumn(Length = 10, DecimalDigits = 2)]
    public decimal AverageScore { get; set; }

    public int LearningMinutes { get; set; }
}
