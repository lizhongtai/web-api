using SqlSugar;
using web_core_V2.Core.Domain.Enums;

namespace web_core_V2.Core.Domain.Entities;

/// <summary>课程（doc 7.13）</summary>
[SugarTable("CRS_COURSE")]
public class Course : EntityBase
{
    public long TeacherId { get; set; }

    [SugarColumn(Length = 50)]
    public string CourseNo { get; set; } = string.Empty;

    [SugarColumn(Length = 100)]
    public string CourseName { get; set; } = string.Empty;

    [SugarColumn(Length = 50, IsNullable = true)]
    public string? Subject { get; set; }

    /// <summary>1 一对一 / 2 小班 / 3 大班</summary>
    public int CourseType { get; set; } = 1;

    public int DurationMinutes { get; set; } = 60;

    /// <summary>SQLSugar 约定：Length = 精度，DecimalDigits = 小数位数，对应 decimal(18,2)</summary>
    [SugarColumn(Length = 18, DecimalDigits = 2)]
    public decimal Price { get; set; }

    [SugarColumn(Length = 200, IsNullable = true)]
    public string? Location { get; set; }

    [SugarColumn(ColumnDataType = StaticConfig.CodeFirst_BigString, IsNullable = true)]
    public string? Description { get; set; }

    public int Status { get; set; } = (int)CommonStatus.Enabled;
}

/// <summary>课程学生（doc 7.14）</summary>
[SugarTable("CRS_COURSE_STUDENT")]
public class CourseStudent : EntityBase
{
    public long CourseId { get; set; }

    public long StudentId { get; set; }

    public DateTime StartDate { get; set; }

    public DateTime? EndDate { get; set; }

    public int Status { get; set; } = (int)CommonStatus.Enabled;

    [SugarColumn(Length = 500, IsNullable = true)]
    public string? Remark { get; set; }
}

/// <summary>课程授课老师多对多关联表（支持一门课程绑定多位老师）</summary>
[SugarTable("CRS_COURSE_TEACHER")]
public class CourseTeacher : EntityBase
{
    public long CourseId { get; set; }

    public long TeacherId { get; set; }

    /// <summary>是否为主讲老师（第一任课老师）</summary>
    public bool IsPrimary { get; set; }
}
