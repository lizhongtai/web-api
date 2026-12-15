using SqlSugar;
using web_core_V2.Core.Domain.Enums;

namespace web_core_V2.Core.Domain.Entities;

/// <summary>学习记录（doc 7.32）</summary>
[SugarTable("STD_STUDY_RECORD")]
public class StudyRecord : EntityBase
{
    public long StudentId { get; set; }

    public long TeacherId { get; set; }

    public long? ScheduleId { get; set; }

    [SugarColumn(ColumnDataType = StaticConfig.CodeFirst_BigString, IsNullable = true)]
    public string? Summary { get; set; }

    [SugarColumn(ColumnDataType = StaticConfig.CodeFirst_BigString, IsNullable = true)]
    public string? Performance { get; set; }

    [SugarColumn(ColumnDataType = StaticConfig.CodeFirst_BigString, IsNullable = true)]
    public string? Weakness { get; set; }

    [SugarColumn(ColumnDataType = StaticConfig.CodeFirst_BigString, IsNullable = true)]
    public string? NextPlan { get; set; }

    public int Rating { get; set; } = 3;

    /// <summary>老师是否赠送小红花</summary>
    public bool HasFlower { get; set; }
}

/// <summary>学习标签（doc 7.33）</summary>
[SugarTable("STD_STUDY_TAG")]
public class StudyTag : EntityBase
{
    [SugarColumn(Length = 100)]
    public string Name { get; set; } = string.Empty;

    public int Type { get; set; } = (int)StudyTagType.Performance;

    public int Status { get; set; } = (int)CommonStatus.Enabled;
}

/// <summary>学习记录标签（doc 7.34）</summary>
[SugarTable("STD_STUDY_RECORD_TAG")]
public class StudyRecordTag : EntityBase
{
    public long StudyRecordId { get; set; }

    public long TagId { get; set; }
}

/// <summary>错题（doc 7.35）</summary>
[SugarTable("STD_WRONG_QUESTION")]
public class WrongQuestion : EntityBase
{
    public long StudentId { get; set; }

    public long CourseId { get; set; }

    public long? SubmissionId { get; set; }

    [SugarColumn(Length = 300)]
    public string Title { get; set; } = string.Empty;

    [SugarColumn(ColumnDataType = StaticConfig.CodeFirst_BigString, IsNullable = true)]
    public string? Content { get; set; }

    [SugarColumn(ColumnDataType = StaticConfig.CodeFirst_BigString, IsNullable = true)]
    public string? CorrectAnswer { get; set; }

    [SugarColumn(ColumnDataType = StaticConfig.CodeFirst_BigString, IsNullable = true)]
    public string? ErrorReason { get; set; }

    [SugarColumn(ColumnDataType = StaticConfig.CodeFirst_BigString, IsNullable = true)]
    public string? Analysis { get; set; }

    public int Status { get; set; } = (int)StudyStatus.Normal;
}

/// <summary>错题标签（doc 7.36）</summary>
[SugarTable("STD_WRONG_QUESTION_TAG")]
public class WrongQuestionTag : EntityBase
{
    public long WrongQuestionId { get; set; }

    public long TagId { get; set; }
}
