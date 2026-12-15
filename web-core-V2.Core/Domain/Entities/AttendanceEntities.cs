using SqlSugar;
using web_core_V2.Core.Domain.Enums;

namespace web_core_V2.Core.Domain.Entities;

/// <summary>考勤（doc 7.22，唯一约束 ScheduleId + StudentId 保证签到幂等）</summary>
[SugarTable("ATT_ATTENDANCE")]
public class Attendance : VersionedEntityBase
{
    public long ScheduleId { get; set; }

    public long StudentId { get; set; }

    public int Status { get; set; } = (int)AttendanceStatus.NotSigned;

    public DateTime? SignInTime { get; set; }

    public DateTime? SignOutTime { get; set; }

    public int SignInType { get; set; } = (int)Enums.SignInType.Manual;

    [SugarColumn(Length = 500, IsNullable = true)]
    public string? Remark { get; set; }

    public long? OperatorId { get; set; }
}

/// <summary>考勤变更日志（doc 7.23）</summary>
[SugarTable("ATT_ATTENDANCE_LOG")]
public class AttendanceLog : EntityBase
{
    public long AttendanceId { get; set; }

    public int? OldStatus { get; set; }

    public int NewStatus { get; set; }

    public DateTime? OldTime { get; set; }

    public DateTime? NewTime { get; set; }

    [SugarColumn(Length = 500, IsNullable = true)]
    public string? Reason { get; set; }

    public long? OperatorId { get; set; }
}

/// <summary>签到二维码（doc 7.24）</summary>
[SugarTable("ATT_QRCODE")]
public class AttendanceQrCode : EntityBase
{
    public long ScheduleId { get; set; }

    [SugarColumn(Length = 100)]
    public string Token { get; set; } = string.Empty;

    public DateTime ExpireTime { get; set; }

    /// <summary>最大使用次数（doc 7.3）</summary>
    public int MaxUseCount { get; set; } = 50;

    /// <summary>已使用次数</summary>
    public int UsedCount { get; set; }

    public int Status { get; set; } = (int)QrCodeStatus.Active;

    /// <summary>二维码前缀：teacherhub://attendance/{token}</summary>
    [SugarColumn(IsIgnore = true)]
    public string QrText => $"teacherhub://attendance/{Token}";
}
