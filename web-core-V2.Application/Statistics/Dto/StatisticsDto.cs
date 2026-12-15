using web_core_V2.Application.Parents.Dto;
using web_core_V2.Application.Schedules.Dto;

namespace web_core_V2.Application.Statistics.Dto;

/// <summary>老师首页聚合（doc 42）</summary>
public sealed class TeacherDashboardDto
{
    public int TodayCourseCount { get; set; }

    public int PendingAttendanceCount { get; set; }

    public int PendingHomeworkCount { get; set; }

    public int PendingLeaveCount { get; set; }

    public ScheduleListDto? NextSchedule { get; set; }

    public List<ScheduleListDto> TodaySchedules { get; set; } = [];
}

/// <summary>学生首页聚合（doc 42）。非 sealed：家长端聚合在此基础上扩展</summary>
public class StudentDashboardDto
{
    public long StudentId { get; set; }

    public string StudentName { get; set; } = string.Empty;

    public decimal RemainingHours { get; set; }

    public int PendingHomeworkCount { get; set; }

    public int UnreadCount { get; set; }

    public ScheduleListDto? NextSchedule { get; set; }

    public List<ScheduleListDto> RecentSchedules { get; set; } = [];

    // ---------- 首页改版（2026-09）：家长端与学生端共用同一份聚合结构 ----------

    /// <summary>待办事项（两端条目不同：学生=待交作业/待签到，家长=课时预警/待查看反馈等）</summary>
    public List<HomeTodoDto> Todos { get; set; } = [];

    /// <summary>本节课讲解内容（家长 + 学生均可见，内容一致）</summary>
    public LessonNoteDto? LessonNote { get; set; }

    /// <summary>作业（家长可见得分与评语；学生仅见状态）</summary>
    public List<HomeHomeworkDto> Homeworks { get; set; } = [];

    /// <summary>学习进度（纯量化，两端均可见）</summary>
    public HomeProgressDto Progress { get; set; } = new();

    /// <summary>通知提醒（最新若干条）</summary>
    public List<HomeNoticeDto> Notices { get; set; } = [];
}

/// <summary>家长首页聚合：在学生聚合之上追加「孩子列表 + 反馈与评分」</summary>
public sealed class ParentDashboardDto : StudentDashboardDto
{
    /// <summary>家长绑定的孩子（多孩时前端顶部可切换）</summary>
    public List<MyChildDto> Children { get; set; } = [];

    /// <summary>当前选中的孩子</summary>
    public long CurrentChildId { get; set; }

    public string? CurrentChildGrade { get; set; }

    public string? Relation { get; set; }

    /// <summary>反馈与评分（仅家长可见）</summary>
    public HomeFeedbackDto? Feedback { get; set; }
}

/// <summary>首页待办</summary>
public sealed class HomeTodoDto
{
    /// <summary>1 课时预警 / 2 作业待交 / 3 待签到 / 4 待查看反馈 / 5 待查看讲解</summary>
    public int Type { get; set; }

    public string Title { get; set; } = string.Empty;

    public string? Desc { get; set; }

    /// <summary>紧迫度：2 = 警告，1 = 普通提醒</summary>
    public int Level { get; set; } = 1;

    /// <summary>前端跳转标识：homework / schedule / feedback / lesson / billing</summary>
    public string? Entry { get; set; }

    public long? RelatedId { get; set; }
}

/// <summary>本节课讲解内容</summary>
public sealed class LessonNoteDto
{
    public long StudyRecordId { get; set; }

    public long? ScheduleId { get; set; }

    public string CourseName { get; set; } = string.Empty;

    public string TeacherName { get; set; } = string.Empty;

    public DateTime? ClassTime { get; set; }

    public string? Summary { get; set; }

    public List<string> Tags { get; set; } = [];
}

/// <summary>反馈与评分（仅家长可见）</summary>
public sealed class HomeFeedbackDto
{
    public long StudyRecordId { get; set; }

    public long? ScheduleId { get; set; }

    public string CourseName { get; set; } = string.Empty;

    public string TeacherName { get; set; } = string.Empty;

    public DateTime? ClassTime { get; set; }

    public int Rating { get; set; }

    public string? Performance { get; set; }

    public string? Weakness { get; set; }

    public string? NextPlan { get; set; }
}

/// <summary>首页作业条目</summary>
public sealed class HomeHomeworkDto
{
    public long Id { get; set; }

    public string Title { get; set; } = string.Empty;

    public string CourseName { get; set; } = string.Empty;

    public DateTime? Deadline { get; set; }

    /// <summary>1 待完成 / 2 已提交 / 3 已批改</summary>
    public int Status { get; set; }

    /// <summary>批改得分（仅家长端下发）</summary>
    public decimal? Score { get; set; }

    /// <summary>教师评语（仅家长端下发）</summary>
    public string? Comment { get; set; }
}

/// <summary>首页学习进度（量化部分两端可见；评分与知识点掌握仅家长会填充）</summary>
public sealed class HomeProgressDto
{
    public decimal TotalHours { get; set; }

    public decimal UsedHours { get; set; }

    public decimal RemainingHours { get; set; }

    public decimal AttendanceRate { get; set; }

    public decimal HomeworkCompletionRate { get; set; }

    public int CompletedCourseCount { get; set; }

    // ---------- 仅家长侧填充（学生端保持 0，前端也不渲染） ----------

    /// <summary>阶段平均分（已批改作业得分的平均）</summary>
    public decimal AverageScore { get; set; }

    public int KnowledgeMastered { get; set; }

    public int KnowledgeLearning { get; set; }

    public int KnowledgeNeedImprove { get; set; }
}

/// <summary>首页通知条目</summary>
public sealed class HomeNoticeDto
{
    public long Id { get; set; }

    public string Title { get; set; } = string.Empty;

    public DateTime? PublishTime { get; set; }

    public bool IsRead { get; set; }
}


