using SqlSugar;
using web_core_V2.Core.Domain.Enums;

namespace web_core_V2.Core.Domain.Entities;

/// <summary>文件资源（doc 7.42）</summary>
[SugarTable("SYS_FILE_RESOURCE")]
public class FileResource : EntityBase
{
    public long OwnerUserId { get; set; }

    [SugarColumn(Length = 300)]
    public string FileName { get; set; } = string.Empty;

    [SugarColumn(Length = 500)]
    public string FileKey { get; set; } = string.Empty;

    [SugarColumn(Length = 1000)]
    public string FileUrl { get; set; } = string.Empty;

    [SugarColumn(Length = 100, IsNullable = true)]
    public string? MimeType { get; set; }

    public long Size { get; set; }

    [SugarColumn(Length = 50)]
    public string StorageProvider { get; set; } = "LOCAL";

    [SugarColumn(Length = 100, IsNullable = true)]
    public string? Hash { get; set; }
}

/// <summary>课时账户（doc 7.43）</summary>
[SugarTable("EDU_STUDENT_COURSE_ACCOUNT")]
public class StudentCourseAccount : VersionedEntityBase
{
    public long StudentId { get; set; }

    public long CourseId { get; set; }

    [SugarColumn(Length = 10, DecimalDigits = 2)]
    public decimal TotalHours { get; set; }

    [SugarColumn(Length = 10, DecimalDigits = 2)]
    public decimal UsedHours { get; set; }

    [SugarColumn(Length = 10, DecimalDigits = 2)]
    public decimal FrozenHours { get; set; }

    [SugarColumn(Length = 10, DecimalDigits = 2)]
    public decimal RemainingHours { get; set; }

    public DateTime? ExpireTime { get; set; }

    public int Status { get; set; } = (int)CommonStatus.Enabled;
}

/// <summary>课时流水（doc 7.44）</summary>
[SugarTable("EDU_COURSE_TRANSACTION")]
public class CourseTransaction : EntityBase
{
    public long AccountId { get; set; }

    public int TransactionType { get; set; }

    [SugarColumn(Length = 10, DecimalDigits = 2)]
    public decimal Hours { get; set; }

    public long? RelatedScheduleId { get; set; }

    [SugarColumn(Length = 10, DecimalDigits = 2)]
    public decimal BalanceAfter { get; set; }

    [SugarColumn(Length = 500, IsNullable = true)]
    public string? Remark { get; set; }

    public long? OperatorId { get; set; }
}
