namespace web_core_V2.Application.Attendances.Dto;

public sealed class SignInInput
{
    [Required]
    public long ScheduleId { get; set; }

    public long? StudentId { get; set; }

    public int Status { get; set; } = (int)AttendanceStatus.Present;

    public int SignInType { get; set; } = (int)web_core_V2.Core.Domain.Enums.SignInType.Manual;

    public string? Remark { get; set; }
}

public sealed class SignOutInput
{
    [Required]
    public long ScheduleId { get; set; }

    public long? StudentId { get; set; }
}

public sealed class UpdateAttendanceInput
{
    public int Status { get; set; }

    public string? Remark { get; set; }

    public string? Reason { get; set; }
}

public sealed class AttendanceDto
{
    public long Id { get; set; }

    public long ScheduleId { get; set; }

    public long StudentId { get; set; }

    public string StudentName { get; set; } = string.Empty;

    public int Status { get; set; }

    /// <summary>考勤状态中文名（小程序「签到成功（xxx）」提示与 W 端考勤列表都直接渲染它）</summary>
    public string StatusName => EnumDisplay.AttendanceText(Status);

    public DateTime? SignInTime { get; set; }

    public DateTime? SignOutTime { get; set; }

    public int SignInType { get; set; }

    public string? Remark { get; set; }
}

public sealed class AttendanceStatisticsDto
{
    public long StudentId { get; set; }

    public string StudentName { get; set; } = string.Empty;

    public int TotalCount { get; set; }

    public int PresentCount { get; set; }

    public int LateCount { get; set; }

    public int LeaveCount { get; set; }

    public int AbsentCount { get; set; }

    public decimal AttendanceRate => TotalCount == 0 ? 0 : Math.Round((decimal)PresentCount / TotalCount * 100, 2);
}



public sealed class CreateQrCodeInput
{
    [Required]
    public long ScheduleId { get; set; }

    /// <summary>有效期，默认 60 秒（doc 7.1）</summary>
    public int ExpireSeconds { get; set; } = 60;

    /// <summary>最大使用次数：一节小班课一个码（doc 7.3）</summary>
    public int MaxUseCount { get; set; } = 50;
}

public sealed class QrCodeDto
{
    public long Id { get; set; }

    public long ScheduleId { get; set; }

    public string Token { get; set; } = string.Empty;

    public DateTime ExpireTime { get; set; }

    public int MaxUseCount { get; set; }

    public int UsedCount { get; set; }

    public int Status { get; set; }

    /// <summary>teacherhub://attendance/{token}（doc 7.2）</summary>
    public string QrText => $"{QrCodeConstants.QrCodeScheme}{Token}";
}

public sealed class QrCodeResolveDto
{
    public long QrCodeId { get; set; }

    public long ScheduleId { get; set; }

    public string CourseName { get; set; } = string.Empty;

    public string TeacherName { get; set; } = string.Empty;

    public DateTime StartTime { get; set; }

    public DateTime EndTime { get; set; }

    public string? Location { get; set; }

    public long StudentId { get; set; }

    public string StudentName { get; set; } = string.Empty;

    public bool CanSign { get; set; }

    public string Message { get; set; } = string.Empty;

    public int UsedCount { get; set; }
}

public static class QrCodeConstants
{
    /// <summary>二维码协议前缀：不直接暴露 scheduleId（doc 7.2）</summary>
    public const string QrCodeScheme = "teacherhub://attendance/";
}



public sealed class QrCodeTokenInput
{
    /// <summary>支持直接传 token，也支持传 teacherhub://attendance/{token}</summary>
    public string Token { get; set; } = string.Empty;
}

public sealed class QrCodeDisableInput
{
    public long QrCodeId { get; set; }
}
