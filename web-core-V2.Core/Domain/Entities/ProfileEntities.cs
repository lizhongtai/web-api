using SqlSugar;
using web_core_V2.Core.Domain.Enums;

namespace web_core_V2.Core.Domain.Entities;

/// <summary>老师档案（doc 7.9）</summary>
[SugarTable("BIZ_TEACHER")]
public class Teacher : EntityBase
{
    public long UserId { get; set; }

    [SugarColumn(Length = 50)]
    public string TeacherNo { get; set; } = string.Empty;

    [SugarColumn(Length = 50)]
    public string RealName { get; set; } = string.Empty;

    public int Gender { get; set; }

    public DateTime? Birthday { get; set; }

    [SugarColumn(Length = 30, IsNullable = true)]
    public string? Mobile { get; set; }

    [SugarColumn(ColumnDataType = StaticConfig.CodeFirst_BigString, IsNullable = true)]
    public string? Introduction { get; set; }

    /// <summary>默认单次课时长度（分钟）</summary>
    public int DefaultDuration { get; set; } = 60;

    public int Status { get; set; } = (int)CommonStatus.Enabled;
}

/// <summary>学生档案（doc 7.10）</summary>
[SugarTable("BIZ_STUDENT")]
public class Student : EntityBase
{
    /// <summary>UserId 可为空：老师先录入学生资料，学生之后再微信绑定</summary>
    public long? UserId { get; set; }

    [SugarColumn(Length = 50)]
    public string StudentNo { get; set; } = string.Empty;

    [SugarColumn(Length = 50)]
    public string RealName { get; set; } = string.Empty;

    public int Gender { get; set; }

    public DateTime? Birthday { get; set; }

    [SugarColumn(Length = 30, IsNullable = true)]
    public string? Mobile { get; set; }

    [SugarColumn(Length = 200, IsNullable = true)]
    public string? SchoolName { get; set; }

    [SugarColumn(Length = 50, IsNullable = true)]
    public string? Grade { get; set; }

    [SugarColumn(ColumnDataType = StaticConfig.CodeFirst_BigString, IsNullable = true)]
    public string? LearningGoal { get; set; }

    [SugarColumn(ColumnDataType = StaticConfig.CodeFirst_BigString, IsNullable = true)]
    public string? Remark { get; set; }

    public int Status { get; set; } = (int)CommonStatus.Enabled;
}

/// <summary>家长档案（doc 7.11）</summary>
[SugarTable("BIZ_PARENT")]
public class Parent : EntityBase
{
    public long UserId { get; set; }

    [SugarColumn(Length = 50)]
    public string RealName { get; set; } = string.Empty;

    [SugarColumn(Length = 30, IsNullable = true)]
    public string? Mobile { get; set; }

    [SugarColumn(Length = 50, IsNullable = true)]
    public string? RelationDefault { get; set; }

    [SugarColumn(Length = 500, IsNullable = true)]
    public string? Remark { get; set; }
}

/// <summary>家长-学生绑定（doc 7.12）</summary>
[SugarTable("BIZ_PARENT_STUDENT")]
public class ParentStudent : EntityBase
{
    public long ParentId { get; set; }

    public long StudentId { get; set; }

    [SugarColumn(Length = 50)]
    public string Relation { get; set; } = "父亲";

    public bool IsDefault { get; set; }

    public int Status { get; set; } = (int)CommonStatus.Enabled;
}
