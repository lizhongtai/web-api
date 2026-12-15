using SqlSugar;
using web_core_V2.Core.Domain.Enums;

namespace web_core_V2.Core.Domain.Entities;

/// <summary>周期排课规则（doc 7.15 / doc 11）</summary>
[SugarTable("SCH_SCHEDULE_RULE")]
public class ScheduleRule : EntityBase
{
    public long TeacherId { get; set; }

    public long CourseId { get; set; }

    public DateTime StartDate { get; set; }

    public DateTime EndDate { get; set; }

    /// <summary>星期集合 JSON，例如 [2] 表示每周二</summary>
    [SugarColumn(Length = 100)]
    public string WeekdaysJson { get; set; } = "[]";

    /// <summary>星期集合（不参与数据库映射，读写 WeekdaysJson）</summary>
    [SugarColumn(IsIgnore = true)]
    public List<int> Weekdays
    {
        get => string.IsNullOrWhiteSpace(WeekdaysJson)
            ? []
            : (System.Text.Json.JsonSerializer.Deserialize<List<int>>(WeekdaysJson) ?? []);
        set => WeekdaysJson = System.Text.Json.JsonSerializer.Serialize(value ?? []);
    }

    /// <summary>开始时间 HH:mm</summary>
    [SugarColumn(Length = 5)]
    public string StartTime { get; set; } = "18:00";

    /// <summary>结束时间 HH:mm</summary>
    [SugarColumn(Length = 5)]
    public string EndTime { get; set; } = "19:00";

    [SugarColumn(Length = 200, IsNullable = true)]
    public string? Location { get; set; }

    public int RepeatType { get; set; } = (int)Enums.RepeatType.Weekly;

    public int Status { get; set; } = (int)CommonStatus.Enabled;

    [SugarColumn(Length = 500, IsNullable = true)]
    public string? Remark { get; set; }
}

/// <summary>排课实例（doc 7.16 / doc 19）</summary>
[SugarTable("SCH_SCHEDULE")]
public class Schedule : VersionedEntityBase
{
    public long TeacherId { get; set; }

    public long CourseId { get; set; }

    public long? RuleId { get; set; }

    [SugarColumn(Length = 50)]
    public string ScheduleNo { get; set; } = string.Empty;

    public DateTime StartTime { get; set; }

    public DateTime EndTime { get; set; }

    [SugarColumn(Length = 200, IsNullable = true)]
    public string? Location { get; set; }

    public int Status { get; set; } = (int)ScheduleStatus.Scheduled;

    public int SourceType { get; set; } = (int)ScheduleSourceType.Manual;

    public long? ParentScheduleId { get; set; }

    public DateTime? ActualStartTime { get; set; }

    public DateTime? ActualEndTime { get; set; }

    [SugarColumn(Length = 1000, IsNullable = true)]
    public string? Remark { get; set; }
}

/// <summary>排课参与学生（doc 7.17）</summary>
[SugarTable("SCH_SCHEDULE_STUDENT")]
public class ScheduleStudent : EntityBase
{
    public long ScheduleId { get; set; }

    public long StudentId { get; set; }

    public int Status { get; set; } = (int)ScheduleStudentStatus.Normal;

    [SugarColumn(Length = 500, IsNullable = true)]
    public string? Remark { get; set; }
}

/// <summary>排课变更日志（doc 7.18 / doc 12）</summary>
[SugarTable("SCH_SCHEDULE_CHANGE_LOG")]
public class ScheduleChangeLog : EntityBase
{
    public long ScheduleId { get; set; }

    public int ChangeType { get; set; }

    public DateTime? OldStartTime { get; set; }

    public DateTime? OldEndTime { get; set; }

    public DateTime? NewStartTime { get; set; }

    public DateTime? NewEndTime { get; set; }

    [SugarColumn(Length = 200, IsNullable = true)]
    public string? OldLocation { get; set; }

    [SugarColumn(Length = 200, IsNullable = true)]
    public string? NewLocation { get; set; }

    [SugarColumn(Length = 1000, IsNullable = true)]
    public string? Reason { get; set; }

    public long? OperatorId { get; set; }
}

/// <summary>请假申请（doc 7.19 / doc 13）</summary>
[SugarTable("SCH_LEAVE_REQUEST")]
public class LeaveRequest : EntityBase
{
    public long ScheduleId { get; set; }

    public long StudentId { get; set; }

    public long ApplicantId { get; set; }

    [SugarColumn(Length = 1000, IsNullable = true)]
    public string? Reason { get; set; }

    public int Status { get; set; } = (int)LeaveRequestStatus.Pending;

    public long? ApproverId { get; set; }

    public DateTime? ApproveTime { get; set; }

    [SugarColumn(Length = 500, IsNullable = true)]
    public string? ApproveRemark { get; set; }
}

/// <summary>补课记录（doc 7.20）</summary>
[SugarTable("SCH_MAKEUP_RECORD")]
public class MakeupRecord : EntityBase
{
    public long OriginalScheduleId { get; set; }

    public long? MakeupScheduleId { get; set; }

    public long StudentId { get; set; }

    [SugarColumn(Length = 1000, IsNullable = true)]
    public string? Reason { get; set; }

    public int Status { get; set; } = (int)MakeupStatus.Pending;
}

/// <summary>上课地点（doc 7.21）</summary>
[SugarTable("SCH_LOCATION")]
public class ScheduleLocation : EntityBase
{
    [SugarColumn(Length = 100)]
    public string Name { get; set; } = string.Empty;

    [SugarColumn(Length = 300, IsNullable = true)]
    public string? Address { get; set; }

    [SugarColumn(Length = 100, IsNullable = true)]
    public string? Room { get; set; }

    [SugarColumn(Length = 10, DecimalDigits = 7)]
    public decimal? Longitude { get; set; }

    [SugarColumn(Length = 10, DecimalDigits = 7)]
    public decimal? Latitude { get; set; }

    public int Status { get; set; } = (int)CommonStatus.Enabled;

    [SugarColumn(Length = 500, IsNullable = true)]
    public string? Remark { get; set; }
}
