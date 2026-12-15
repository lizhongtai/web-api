using web_core_V2.Application.Schedules.Dto;

namespace web_core_V2.Application.Admin.Dto;

public sealed class AdminDashboardDto
{
    public int TodayCourseCount { get; set; }

    public int TodaySignInCount { get; set; }

    public int PendingHomeworkCount { get; set; }

    public int PendingLeaveCount { get; set; }

    public int TeacherCount { get; set; }

    public int StudentCount { get; set; }

    public decimal AttendanceRate { get; set; }

    public decimal HomeworkSubmitRate { get; set; }

    public List<TrendPointDto> AttendanceTrend { get; set; } = [];

    public List<TrendPointDto> HomeworkTrend { get; set; } = [];

    public List<ScheduleListDto> TodaySchedules { get; set; } = [];

    public List<LeaveRequestDto> PendingLeaves { get; set; } = new();
}

public sealed class TrendPointDto
{
    public string Date { get; set; } = string.Empty;

    public int CourseCount { get; set; }

    public int AttendanceCount { get; set; }

    public int HomeworkSubmitCount { get; set; }
}

public sealed class HomeworkAdminDto
{
    public long Id { get; set; }

    public string Title { get; set; } = string.Empty;

    public string CourseName { get; set; } = string.Empty;

    public string TeacherName { get; set; } = string.Empty;

    public DateTime? Deadline { get; set; }

    public int AssignedCount { get; set; }

    public int SubmittedCount { get; set; }

    public decimal SubmitRate => AssignedCount == 0 ? 0 : Math.Round((decimal)SubmittedCount / AssignedCount * 100, 2);

    public DateTime CreatedTime { get; set; }
}
