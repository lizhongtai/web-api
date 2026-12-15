using System.ComponentModel.DataAnnotations;

namespace web_core_V2.Application.Points.Dto;

public sealed class PointOverviewDto
{
    public int TotalStudents { get; set; }

    public int RedeemableCount { get; set; }

    public decimal TotalPoints { get; set; }

    public int TotalRedeemedCount { get; set; }

    public decimal RedeemThreshold { get; set; } = 30m;

    public List<StudentPointSummaryDto> Items { get; set; } = [];
}

public sealed class StudentPointSummaryDto
{
    public long StudentId { get; set; }

    public string StudentNo { get; set; } = string.Empty;

    public string RealName { get; set; } = string.Empty;

    public int? Gender { get; set; }

    public string? AvatarUrl { get; set; }

    public decimal TotalPoints { get; set; }

    public decimal FeedbackPoints { get; set; }

    public decimal ManualPoints { get; set; }

    public decimal RedeemedPoints { get; set; }

    public int RedeemedCount { get; set; }

    public bool CanRedeem { get; set; }

    public int ProgressPercent { get; set; }

    public DateTime? LastChangeTime { get; set; }

    public string? LastRemark { get; set; }
}

public sealed class StudentPointLedgerDto
{
    public long StudentId { get; set; }

    public string StudentNo { get; set; } = string.Empty;

    public string RealName { get; set; } = string.Empty;

    public int? Gender { get; set; }

    public decimal TotalPoints { get; set; }

    public bool CanRedeem { get; set; }

    public decimal RedeemThreshold { get; set; } = 30m;

    public int RedeemedCount { get; set; }

    public int Total { get; set; }

    public List<StudentPointRecordDto> Items { get; set; } = [];
}

public sealed class PagedPointRecordsDto
{
    public int Total { get; set; }

    public List<StudentPointRecordDto> Items { get; set; } = [];
}

public sealed class StudentPointRecordDto
{
    public long Id { get; set; }

    public long StudentId { get; set; }

    public string StudentName { get; set; } = string.Empty;

    public string StudentNo { get; set; } = string.Empty;

    public int? StudentGender { get; set; }

    public int SourceType { get; set; }

    public string SourceTypeName { get; set; } = string.Empty;

    public decimal Points { get; set; }

    public decimal BalanceAfter { get; set; }

    public string? Remark { get; set; }

    public string? SignatureUrl { get; set; }

    public string OperatorName { get; set; } = string.Empty;

    public long? ScheduleId { get; set; }

    /// <summary>关联课程名称（课后反馈打分时展示）</summary>
    public string? CourseName { get; set; }

    /// <summary>关联学科</summary>
    public string? Subject { get; set; }

    /// <summary>课次编号</summary>
    public string? ScheduleNo { get; set; }

    /// <summary>上课开始时间（UTC）</summary>
    public DateTime? LessonStartTime { get; set; }

    /// <summary>上课结束时间（UTC）</summary>
    public DateTime? LessonEndTime { get; set; }

    /// <summary>授课教师姓名</summary>
    public string? TeacherName { get; set; }

    /// <summary>课后反馈星级（1~5）</summary>
    public int? Rating { get; set; }

    public DateTime CreatedTime { get; set; }
}

public sealed class AdjustPointInput
{
    [Range(1, long.MaxValue, ErrorMessage = "请选择学生")]
    public long StudentId { get; set; }

    /// <summary>变动分值：正数为加分，负数为减分，范围 [-5, 5]，步长 0.5</summary>
    public decimal Points { get; set; }

    [Required(ErrorMessage = "请输入加减分备注")]
    [StringLength(300, ErrorMessage = "备注不能超过 300 字")]
    public string Remark { get; set; } = string.Empty;
}

public sealed class RedeemGiftInput
{
    [Range(1, long.MaxValue, ErrorMessage = "请选择学生")]
    public long StudentId { get; set; }

    [StringLength(120, ErrorMessage = "礼物名称不能超过 120 字")]
    public string? GiftName { get; set; }

    [StringLength(300, ErrorMessage = "备注不能超过 300 字")]
    public string? Remark { get; set; }

    /// <summary>学生手写签名图（文件 URL 或 Base64 DataURL）</summary>
    [Required(ErrorMessage = "请让学生完成手写签名确认")]
    public string SignatureUrl { get; set; } = string.Empty;
}

public sealed class PointMutationResultDto
{
    public long RecordId { get; set; }

    public decimal TotalPoints { get; set; }

    public bool CanRedeem { get; set; }
}
