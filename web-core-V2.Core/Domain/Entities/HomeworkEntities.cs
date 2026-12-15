using SqlSugar;
using web_core_V2.Core.Domain.Enums;

namespace web_core_V2.Core.Domain.Entities;

/// <summary>作业（doc 7.25）</summary>
[SugarTable("HW_HOMEWORK")]
public class Homework : EntityBase
{
    public long TeacherId { get; set; }

    public long CourseId { get; set; }

    public long? ScheduleId { get; set; }

    [SugarColumn(Length = 200)]
    public string Title { get; set; } = string.Empty;

    [SugarColumn(ColumnDataType = StaticConfig.CodeFirst_BigString, IsNullable = true)]
    public string? Content { get; set; }

    public DateTime? Deadline { get; set; }

    public bool ScoreEnabled { get; set; }

    [SugarColumn(Length = 6, DecimalDigits = 2)]
    public decimal? MaxScore { get; set; }

    public int Status { get; set; } = (int)HomeworkStatus.Published;
}

/// <summary>作业附件（老师布置作业时附带的文档/图片等资料）</summary>
[SugarTable("HW_HOMEWORK_FILE")]
public class HomeworkFile : EntityBase
{
    public long HomeworkId { get; set; }

    public long FileId { get; set; }

    public int SortNo { get; set; }
}

/// <summary>作业-学生关系（doc 7.26）</summary>
[SugarTable("HW_HOMEWORK_STUDENT")]
public class HomeworkStudent : EntityBase
{
    public long HomeworkId { get; set; }

    public long StudentId { get; set; }

    public int Status { get; set; } = (int)HomeworkStudentStatus.Pending;

    public DateTime? Deadline { get; set; }
}

/// <summary>作业提交（doc 7.27）</summary>
[SugarTable("HW_SUBMISSION")]
public class Submission : VersionedEntityBase
{
    public long HomeworkStudentId { get; set; }

    public DateTime SubmitTime { get; set; }

    [SugarColumn(ColumnDataType = StaticConfig.CodeFirst_BigString, IsNullable = true)]
    public string? Content { get; set; }

    public int Status { get; set; } = (int)SubmissionStatus.Submitted;

    [SugarColumn(Length = 6, DecimalDigits = 2)]
    public decimal? Score { get; set; }

    public bool IsLate { get; set; }
}

/// <summary>提交附件（doc 7.28）</summary>
[SugarTable("HW_SUBMISSION_FILE")]
public class SubmissionFile : EntityBase
{
    public long SubmissionId { get; set; }

    public long FileId { get; set; }

    public int SortNo { get; set; }
}

/// <summary>批改反馈（doc 7.29）</summary>
[SugarTable("HW_FEEDBACK")]
public class HomeworkFeedback : EntityBase
{
    public long SubmissionId { get; set; }

    public long TeacherId { get; set; }

    [SugarColumn(Length = 6, DecimalDigits = 2)]
    public decimal? Score { get; set; }

    [SugarColumn(ColumnDataType = StaticConfig.CodeFirst_BigString, IsNullable = true)]
    public string? Comment { get; set; }

    /// <summary>老师手写签阅图（PNG DataURL，选填）</summary>
    [SugarColumn(ColumnDataType = StaticConfig.CodeFirst_BigString, IsNullable = true)]
    public string? SignatureData { get; set; }

    /// <summary>老师是否赠送小红花</summary>
    public bool HasFlower { get; set; }

    public int ReviewStatus { get; set; } = (int)Enums.ReviewStatus.Reviewed;
}

/// <summary>知识点标签（doc 7.30）</summary>
[SugarTable("HW_KNOWLEDGE_TAG")]
public class KnowledgeTag : EntityBase
{
    [SugarColumn(Length = 100)]
    public string Name { get; set; } = string.Empty;

    [SugarColumn(Length = 50, IsNullable = true)]
    public string? Subject { get; set; }

    public int Status { get; set; } = (int)CommonStatus.Enabled;
}

/// <summary>提交-知识点标签（doc 7.31）</summary>
[SugarTable("HW_SUBMISSION_TAG")]
public class SubmissionTag : EntityBase
{
    public long SubmissionId { get; set; }

    public long TagId { get; set; }
}
