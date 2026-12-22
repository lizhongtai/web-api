using SqlSugar;
using web_core_V2.Application.Parents;
using web_core_V2.Application.Parents.Dto;
using web_core_V2.Application.Schedules.Dto;
using web_core_V2.Application.Statistics.Dto;
using web_core_V2.Core.Common;
using web_core_V2.Core.Common.Exceptions;
using web_core_V2.Core.Common.Extensions;
using web_core_V2.Core.Common.Results;
using web_core_V2.Core.Domain.Constants;
using web_core_V2.Core.Domain.Entities;
using web_core_V2.Core.Domain.Enums;
using web_core_V2.Core.Infrastructure.Repositories;
using web_core_V2.Core.Infrastructure.Support;

namespace web_core_V2.Application.Statistics;

/// <summary>首页看板聚合服务</summary>
public sealed class StatisticsService : IScoped
{
    /// <summary>家长-孩子绑定关系查询（家长首页需要）</summary>
    private readonly IParentAppService _parents;

    private readonly IRepository<Attendance> _attendanceRepo;
    private readonly IRepository<HomeworkStudent> _homeworkStudentRepo;
    private readonly IRepository<LeaveRequest> _leaveRequestRepo;
    private readonly IRepository<Message> _messageRepo;
    private readonly IRepository<ReportKnowledge> _reportKnowledgeRepo;
    private readonly IRepository<Schedule> _scheduleRepo;
    private readonly IRepository<ScheduleStudent> _scheduleStudentRepo;
    private readonly IRepository<Student> _studentRepo;
    private readonly IRepository<StudentCourseAccount> _studentCourseAccountRepo;
    private readonly IRepository<StudyRecord> _studyRecordRepo;
    private readonly IRepository<StudyRecordTag> _studyRecordTagRepo;
    private readonly IRepository<Submission> _submissionRepo;

    private readonly IDataScopeService _dataScope;
    private readonly ISqlSugarClient _sqlSugarClient;

    public StatisticsService(
        IDataScopeService dataScope,
        ISqlSugarClient sqlSugarClient,
        IParentAppService parents,
        IRepository<Attendance> attendanceRepo,
        IRepository<HomeworkStudent> homeworkStudentRepo,
        IRepository<LeaveRequest> leaveRequestRepo,
        IRepository<Message> messageRepo,
        IRepository<ReportKnowledge> reportKnowledgeRepo,
        IRepository<Schedule> scheduleRepo,
        IRepository<ScheduleStudent> scheduleStudentRepo,
        IRepository<Student> studentRepo,
        IRepository<StudentCourseAccount> studentCourseAccountRepo,
        IRepository<StudyRecord> studyRecordRepo,
        IRepository<StudyRecordTag> studyRecordTagRepo,
        IRepository<Submission> submissionRepo)
    {
        _dataScope = dataScope;
        _sqlSugarClient = sqlSugarClient;
        _attendanceRepo = attendanceRepo;
        _homeworkStudentRepo = homeworkStudentRepo;
        _leaveRequestRepo = leaveRequestRepo;
        _messageRepo = messageRepo;
        _reportKnowledgeRepo = reportKnowledgeRepo;
        _scheduleRepo = scheduleRepo;
        _scheduleStudentRepo = scheduleStudentRepo;
        _studentRepo = studentRepo;
        _studentCourseAccountRepo = studentCourseAccountRepo;
        _studyRecordRepo = studyRecordRepo;
        _studyRecordTagRepo = studyRecordTagRepo;
        _submissionRepo = submissionRepo;

        _parents = parents;
    }

    public async Task<TeacherDashboardDto> GetTeacherDashboardAsync()
    {
        var teacherId = CurrentUser.RequireTeacherId();
        var now = DateTime.UtcNow;
        var chinaToday = now.AddHours(8).Date;
        var today = DateTime.SpecifyKind(chinaToday.AddHours(-8), DateTimeKind.Utc);
        var tomorrow = today.AddDays(1);

        var dto = new TeacherDashboardDto();

        dto.TodayCourseCount = await _scheduleRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.TeacherId == teacherId &&
                        x.StartTime >= today && x.StartTime < tomorrow &&
                        x.Status != (int)ScheduleStatus.Cancelled && x.IsDeleted == false)
            .CountAsync();

        // 待签到：今日有排课但未生成签到记录
        dto.PendingAttendanceCount = await _scheduleStudentRepo.AsQueryable()
            .InnerJoin<Schedule>((ss, s) => ss.ScheduleId == s.Id)
            .Where((ss, s) => ss.TenantId == CurrentUser.TenantId && s.TeacherId == teacherId &&
                              s.StartTime >= today && s.StartTime < tomorrow &&
                              s.Status != (int)ScheduleStatus.Cancelled &&
                              ss.IsDeleted == false &&
                              !SqlFunc.Subqueryable<Attendance>()
                                  .Where(a => a.ScheduleId == ss.ScheduleId && a.StudentId == ss.StudentId &&
                                              a.Status != (int)AttendanceStatus.NotSigned)
                                  .Any())
            .CountAsync();

        // 待批改：与 HomeworkAppService.GetPagedAsync 保持一致的权限范围与权威状态判定
        var isAdmin = CurrentUser.IsAdmin;
        var pendingRows = await _homeworkStudentRepo.AsQueryable()
            .InnerJoin<Homework>((hs, h) => hs.HomeworkId == h.Id)
            .LeftJoin<Submission>((hs, h, sub) => sub.HomeworkStudentId == hs.Id && sub.IsDeleted == false)
            .Where((hs, h, sub) => hs.TenantId == CurrentUser.TenantId &&
                                   hs.IsDeleted == false &&
                                   h.IsDeleted == false &&
                                   hs.Status < (int)HomeworkStudentStatus.Reviewed &&
                                   (hs.Status == (int)HomeworkStudentStatus.Submitted || SqlFunc.IsNull(sub.Id, 0L) > 0))
            .WhereIF(!isAdmin, (hs, h, sub) => h.TeacherId == teacherId ||
                                               SqlFunc.Subqueryable<CourseTeacher>()
                                                   .Where(ct => ct.CourseId == h.CourseId && ct.TeacherId == teacherId && ct.IsDeleted == false)
                                                   .Any())
            .Select((hs, h, sub) => new
            {
                hs.HomeworkId,
                hs.StudentId,
                hs.Status,
                SubId = SqlFunc.IsNull(sub.Id, 0L),
                SubStatus = SqlFunc.IsNull(sub.Status, 0)
            })
            .ToListAsync();

        dto.PendingHomeworkCount = pendingRows
            .GroupBy(r => new { r.HomeworkId, r.StudentId })
            .Count(g =>
            {
                var maxHs = g.Max(r => r.Status);
                var hasSub = g.Any(r => r.SubId > 0);
                var maxSub = g.Where(r => r.SubId > 0).Select(r => r.SubStatus).DefaultIfEmpty(0).Max();
                var subEff = hasSub ? Math.Max(maxSub, (int)HomeworkStudentStatus.Submitted) : (int)HomeworkStudentStatus.Pending;
                var effStatus = Math.Max(maxHs, subEff);
                return effStatus == (int)HomeworkStudentStatus.Submitted;
            });

        dto.PendingLeaveCount = await _leaveRequestRepo.AsQueryable()
            .InnerJoin<Schedule>((lr, s) => lr.ScheduleId == s.Id)
            .Where((lr, s) => lr.TenantId == CurrentUser.TenantId && s.TeacherId == teacherId &&
                              lr.Status == (int)LeaveRequestStatus.Pending && lr.IsDeleted == false)
            .CountAsync();

        dto.TodaySchedules = await QuerySchedulesAsync(today, tomorrow, teacherId);

        dto.NextSchedule = await _scheduleRepo.AsQueryable()
            .InnerJoin<Course>((s, c) => s.CourseId == c.Id)
            .InnerJoin<Teacher>((s, c, t) => s.TeacherId == t.Id)
            .Where((s, c, t) => s.TenantId == CurrentUser.TenantId && s.TeacherId == teacherId &&
                                s.StartTime > now && s.Status == (int)ScheduleStatus.Scheduled)
            .OrderBy((s, c, t) => s.StartTime)
            .Select((s, c, t) => new ScheduleListDto
            {
                Id = s.Id,
                ScheduleNo = s.ScheduleNo,
                CourseId = s.CourseId,
                CourseName = c.CourseName,
                TeacherId = s.TeacherId,
                TeacherName = t.RealName,
                StartTime = s.StartTime,
                EndTime = s.EndTime,
                Location = s.Location,
                Status = s.Status,
                SourceType = s.SourceType
            })
            .FirstAsync();

        return dto;
    }

    /// <summary>学生端首页（保留原入口，追加首页改版所需的聚合区块）</summary>
    public async Task<StudentDashboardDto> GetStudentDashboardAsync()
    {
        var studentId = await _dataScope.RequireStudentIdAsync();
        var dto = await BuildDashboardCoreAsync(studentId);
        var feedback = await FillHomeSectionsAsync(dto, studentId, isParentView: false);

        // 学生端不生成「待查看反馈」待办（反馈与评分对学生不可见）
        dto.Todos = BuildTodos(dto, isParentView: false, feedback: null);

        return dto;
    }

    /// <summary>
    /// 家长端首页（家长账号独立登录后进入）。
    /// 与学生的差异只有三处：孩子切换器、作业得分与评语、反馈与评分（含知识点掌握）。
    /// </summary>
    public async Task<ParentDashboardDto> GetParentDashboardAsync(long? studentId)
    {
        var children = await _parents.GetMyChildrenAsync();
        if (children.Count == 0)
        {
            throw BusinessException.Forbidden("当前账号还未绑定孩子，请联系老师");
        }

        var child = await ResolveChildAsync(studentId, children);

        var core = await BuildDashboardCoreAsync(child.StudentId);
        var feedback = await FillHomeSectionsAsync(core, child.StudentId, isParentView: true);
        core.Todos = BuildTodos(core, isParentView: true, feedback: feedback);

        // 家长专属：阶段平均分 + 知识点掌握分布
        await FillParentExtrasAsync(core.Progress, child.StudentId);

        return new ParentDashboardDto
        {
            StudentId = core.StudentId,
            StudentName = core.StudentName,
            RemainingHours = core.RemainingHours,
            PendingHomeworkCount = core.PendingHomeworkCount,
            UnreadCount = core.UnreadCount,
            NextSchedule = core.NextSchedule,
            RecentSchedules = core.RecentSchedules,
            Todos = core.Todos,
            LessonNote = core.LessonNote,
            Homeworks = core.Homeworks,
            Progress = core.Progress,
            Notices = core.Notices,
            Children = children,
            CurrentChildId = child.StudentId,
            CurrentChildGrade = child.Grade,
            Relation = child.Relation,
            Feedback = feedback
        };
    }

    /// <summary>家长端作业列表（分页）：与首页同源，得分与评语对家长可见</summary>
    public async Task<PagedResult<HomeHomeworkDto>> GetParentHomeworksAsync(
        long? studentId, int page, int pageSize)
    {
        var child = await ResolveChildAsync(studentId, null);

        RefAsync<int> total = 0;
        var items = await _homeworkStudentRepo.AsQueryable()
            .InnerJoin<Homework>((hs, h) => hs.HomeworkId == h.Id)
            .InnerJoin<Course>((hs, h, c) => h.CourseId == c.Id)
            .LeftJoin<Submission>((hs, h, c, sub) => sub.HomeworkStudentId == hs.Id && sub.IsDeleted == false)
            .LeftJoin<HomeworkFeedback>((hs, h, c, sub, f) => f.SubmissionId == sub.Id && f.IsDeleted == false)
            .Where((hs, h, c, sub, f) => hs.TenantId == CurrentUser.TenantId && hs.StudentId == child.StudentId &&
                                         hs.IsDeleted == false && h.IsDeleted == false)
            .OrderByDescending((hs, h, c, sub, f) => h.CreatedTime)
            .Select((hs, h, c, sub, f) => new HomeHomeworkDto
            {
                Id = h.Id,
                Title = h.Title,
                CourseName = c.CourseName,
                Deadline = hs.Deadline ?? h.Deadline,
                Status = hs.Status,
                Score = sub.Score,
                Comment = f.Comment
            })
            .ToPageListAsync(page, pageSize, total);

        return new PagedResult<HomeHomeworkDto>
        {
            Items = items,
            Page = page,
            PageSize = pageSize,
            Total = total.Value
        };
    }

    /// <summary>
    /// 解析家长当前要查看的孩子：必须是自己绑定的学生，否则拒绝。
    /// children 已查过时可直接传入，避免重复查询。
    /// </summary>
    private async Task<MyChildDto> ResolveChildAsync(long? studentId, List<MyChildDto>? children)
    {
        children ??= await _parents.GetMyChildrenAsync();

        if (children.Count == 0)
        {
            throw BusinessException.Forbidden("当前账号还未绑定孩子，请联系老师");
        }

        var child = studentId.HasValue
            ? children.FirstOrDefault(x => x.StudentId == studentId.Value)
            : children[0];

        return child ?? throw BusinessException.Forbidden("只能查看自己绑定的孩子");
    }

    /// <summary>首页公共区块：学生档案、剩余课时、待办作业数、未读消息、近期课程</summary>
    private async Task<StudentDashboardDto> BuildDashboardCoreAsync(long studentId)
    {
        var now = DateTime.UtcNow;

        var student = await _studentRepo.AsQueryable()
            .Where(x => x.Id == studentId && x.TenantId == CurrentUser.TenantId)
            .FirstAsync();

        var dto = new StudentDashboardDto
        {
            StudentId = studentId,
            StudentName = student?.RealName ?? string.Empty
        };

        var hours = await _studentCourseAccountRepo.AsQueryable()
            .Where(x => x.StudentId == studentId && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .Select(x => x.RemainingHours)
            .ToListAsync();
        dto.RemainingHours = hours.Sum();

        dto.PendingHomeworkCount = await _homeworkStudentRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.StudentId == studentId &&
                        x.Status == (int)HomeworkStudentStatus.Pending && x.IsDeleted == false)
            .CountAsync();

        dto.UnreadCount = await _messageRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.UserId == CurrentUser.UserId && x.IsRead == false && x.IsDeleted == false)
            .CountAsync();

        var chinaTodayUtc = DateTime.SpecifyKind(now.AddHours(8).Date.AddHours(-8), DateTimeKind.Utc);
        dto.RecentSchedules = await QueryStudentSchedulesAsync(studentId, chinaTodayUtc);
        dto.NextSchedule = dto.RecentSchedules.FirstOrDefault(x => x.StartTime > now);

        return dto;
    }

    /// <summary>按学生查近期课程（原学生首页逻辑抽出复用）</summary>
    private async Task<List<ScheduleListDto>> QueryStudentSchedulesAsync(long studentId, DateTime from)
    {
        return await _scheduleStudentRepo.AsQueryable()
            .InnerJoin<Schedule>((ss, s) => ss.ScheduleId == s.Id)
            .InnerJoin<Course>((ss, s, c) => s.CourseId == c.Id)
            .InnerJoin<Teacher>((ss, s, c, t) => s.TeacherId == t.Id)
            .Where((ss, s, c, t) => ss.TenantId == CurrentUser.TenantId && ss.StudentId == studentId &&
                                    s.StartTime >= from && ss.IsDeleted == false && s.IsDeleted == false &&
                                    s.Status != (int)ScheduleStatus.Cancelled &&
                                    s.Status != (int)ScheduleStatus.Rescheduled)
            .OrderBy((ss, s, c, t) => s.StartTime)
            .Select((ss, s, c, t) => new ScheduleListDto
            {
                Id = s.Id,
                ScheduleNo = s.ScheduleNo,
                CourseId = s.CourseId,
                CourseName = c.CourseName,
                TeacherId = s.TeacherId,
                TeacherName = t.RealName,
                StartTime = s.StartTime,
                EndTime = s.EndTime,
                Location = s.Location,
                Status = s.Status,
                SourceType = s.SourceType
            })
            .Take(20)
            .ToListAsync();
    }

    /// <summary>
    /// 填充首页各区块，并返回最近一条课堂记录的「反馈与评分」。
    /// 讲解内容（Summary）两端共享；反馈与评分是否下发由调用方决定。
    /// </summary>
    private async Task<HomeFeedbackDto?> FillHomeSectionsAsync(
        StudentDashboardDto dto, long studentId, bool isParentView)
    {
        var latest = await QueryLatestStudyAsync(studentId);
        dto.LessonNote = latest?.Note;
        dto.Homeworks = await QueryHomeworksAsync(studentId, isParentView);
        dto.Progress = await QueryProgressAsync(studentId);
        dto.Notices = await QueryNoticesAsync();
        return latest?.Feedback;
    }

    /// <summary>
    /// 最近一条课堂记录：讲解内容 + 反馈评分同源（STD_STUDY_RECORD）。
    /// Summary → 本节课讲解内容；Rating/Performance/Weakness/NextPlan → 反馈与评分。
    /// </summary>
    private async Task<(LessonNoteDto Note, HomeFeedbackDto Feedback)?> QueryLatestStudyAsync(long studentId)
    {
        var row = await _studyRecordRepo.AsQueryable()
            .InnerJoin<Teacher>((sr, t) => sr.TeacherId == t.Id)
            .Where((sr, t) => sr.TenantId == CurrentUser.TenantId && sr.StudentId == studentId && sr.IsDeleted == false)
            .OrderByDescending((sr, t) => sr.CreatedTime)
            .Select((sr, t) => new
            {
                sr.Id,
                sr.ScheduleId,
                sr.Summary,
                sr.Performance,
                sr.Weakness,
                sr.NextPlan,
                sr.Rating,
                sr.CreatedTime,
                TeacherName = t.RealName
            })
            .FirstAsync();

        if (row is null)
        {
            return null;
        }

        var courseName = string.Empty;
        DateTime? classTime = null;

        if (row.ScheduleId.HasValue)
        {
            var schedule = await _scheduleRepo.AsQueryable()
                .InnerJoin<Course>((s, c) => s.CourseId == c.Id)
                .Where((s, c) => s.Id == row.ScheduleId!.Value)
                .Select((s, c) => new { c.CourseName, s.StartTime })
                .FirstAsync();

            courseName = schedule?.CourseName ?? string.Empty;
            classTime = schedule?.StartTime;
        }

        var tags = await _studyRecordTagRepo.AsQueryable()
            .InnerJoin<StudyTag>((rt, t) => rt.TagId == t.Id)
            .Where((rt, t) => rt.StudyRecordId == row.Id && rt.IsDeleted == false && t.IsDeleted == false)
            .Select((rt, t) => t.Name)
            .ToListAsync();

        var note = new LessonNoteDto
        {
            StudyRecordId = row.Id,
            ScheduleId = row.ScheduleId,
            CourseName = courseName,
            TeacherName = row.TeacherName,
            ClassTime = classTime ?? row.CreatedTime,
            Summary = row.Summary,
            Tags = tags
        };

        var feedback = new HomeFeedbackDto
        {
            StudyRecordId = row.Id,
            ScheduleId = row.ScheduleId,
            CourseName = courseName,
            TeacherName = row.TeacherName,
            ClassTime = classTime ?? row.CreatedTime,
            Rating = row.Rating,
            Performance = row.Performance,
            Weakness = row.Weakness,
            NextPlan = row.NextPlan
        };

        return (note, feedback);
    }

    /// <summary>
    /// 首页作业。得分与评语只在家长视图下发 —— 学生端拿到的是 null，前端也不渲染。
    /// </summary>
    private async Task<List<HomeHomeworkDto>> QueryHomeworksAsync(long studentId, bool isParentView)
    {
        var rows = await _homeworkStudentRepo.AsQueryable()
            .InnerJoin<Homework>((hs, h) => hs.HomeworkId == h.Id)
            .InnerJoin<Course>((hs, h, c) => h.CourseId == c.Id)
            .LeftJoin<Submission>((hs, h, c, sub) => sub.HomeworkStudentId == hs.Id && sub.IsDeleted == false)
            .LeftJoin<HomeworkFeedback>((hs, h, c, sub, f) => f.SubmissionId == sub.Id && f.IsDeleted == false)
            .Where((hs, h, c, sub, f) => hs.TenantId == CurrentUser.TenantId && hs.StudentId == studentId &&
                                         hs.IsDeleted == false && h.IsDeleted == false)
            .OrderByDescending((hs, h, c, sub, f) => h.CreatedTime)
            .Select((hs, h, c, sub, f) => new HomeHomeworkDto
            {
                Id = h.Id,
                Title = h.Title,
                CourseName = c.CourseName,
                Deadline = hs.Deadline ?? h.Deadline,
                Status = hs.Status,
                Score = sub.Score,
                Comment = f.Comment
            })
            .Take(6)
            .ToListAsync();

        if (!isParentView)
        {
            foreach (var row in rows)
            {
                row.Score = null;
                row.Comment = null;
            }
        }

        return rows;
    }

    /// <summary>学习进度：纯量化，两端可见</summary>
    private async Task<HomeProgressDto> QueryProgressAsync(long studentId)
    {
        var accounts = await _studentCourseAccountRepo.AsQueryable()
            .Where(x => x.StudentId == studentId && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .Select(x => new { x.TotalHours, x.UsedHours, x.RemainingHours })
            .ToListAsync();

        var progress = new HomeProgressDto
        {
            TotalHours = accounts.Sum(x => x.TotalHours),
            UsedHours = accounts.Sum(x => x.UsedHours),
            RemainingHours = accounts.Sum(x => x.RemainingHours)
        };

        var attendance = await _attendanceRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.StudentId == studentId && x.IsDeleted == false)
            .Select(x => x.Status)
            .ToListAsync();

        progress.CompletedCourseCount = attendance.Count;
        progress.AttendanceRate = attendance.Count == 0
            ? 0m
            : Math.Round((decimal)attendance.Count(x => x == (int)AttendanceStatus.Present) / attendance.Count * 100, 1);

        var homework = await _homeworkStudentRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.StudentId == studentId && x.IsDeleted == false)
            .Select(x => x.Status)
            .ToListAsync();

        progress.HomeworkCompletionRate = homework.Count == 0
            ? 0m
            : Math.Round((decimal)homework.Count(x => x != (int)HomeworkStudentStatus.Pending) / homework.Count * 100, 1);

        return progress;
    }

    /// <summary>家长专属：阶段平均分（已批改作业）与知识点掌握分布</summary>
    private async Task FillParentExtrasAsync(HomeProgressDto progress, long studentId)
    {
        var scores = await _submissionRepo.AsQueryable()
            .InnerJoin<HomeworkStudent>((sub, hs) => sub.HomeworkStudentId == hs.Id)
            .Where((sub, hs) => sub.TenantId == CurrentUser.TenantId && hs.StudentId == studentId &&
                                hs.IsDeleted == false && sub.IsDeleted == false && sub.Score != null)
            .Select((sub, hs) => sub.Score)
            .ToListAsync();

        var valid = scores.Where(x => x.HasValue).Select(x => x!.Value).ToList();
        progress.AverageScore = valid.Count == 0 ? 0m : Math.Round(valid.Average(), 1);

        var latestReportId = await _sqlSugarClient.Queryable<Report>()
            .Where(r => r.TenantId == CurrentUser.TenantId && r.IsDeleted == false &&
                        r.TargetType == (int)ReportTargetType.Student && r.TargetId == studentId)
            .OrderByDescending(r => r.GeneratedTime)
            .OrderByDescending(r => r.Id)
            .Select(r => r.Id)
            .FirstAsync();

        var knowledge = latestReportId == 0
            ? new List<int>()
            : await _reportKnowledgeRepo.AsQueryable()
                .Where(rk => rk.TenantId == CurrentUser.TenantId && rk.IsDeleted == false && rk.ReportId == latestReportId)
                .Select(rk => rk.Status)
                .ToListAsync();

        progress.KnowledgeMastered = knowledge.Count(x => x == (int)KnowledgeMastery.Mastered);
        progress.KnowledgeLearning = knowledge.Count(x => x == (int)KnowledgeMastery.Learning);
        progress.KnowledgeNeedImprove = knowledge.Count(x => x == (int)KnowledgeMastery.NeedImprove);
    }

    /// <summary>通知提醒：取当前账号收到的最新几条</summary>
    private async Task<List<HomeNoticeDto>> QueryNoticesAsync()
    {
        return await _messageRepo.AsQueryable()
            .LeftJoin<Notice>((m, n) => m.RelatedId == n.Id)
            .Where((m, n) => m.TenantId == CurrentUser.TenantId && m.UserId == CurrentUser.UserId &&
                             m.Type == (int)MessageType.Notice && m.IsDeleted == false)
            .OrderByDescending((m, n) => m.CreatedTime)
            .Select((m, n) => new HomeNoticeDto
            {
                Id = m.RelatedId ?? m.Id,
                Title = m.Title,
                PublishTime = n.PublishTime,
                IsRead = m.IsRead
            })
            .Take(3)
            .ToListAsync();
    }

    /// <summary>首页待办：家长与学生条目不同</summary>
    private static List<HomeTodoDto> BuildTodos(
        StudentDashboardDto dto, bool isParentView, HomeFeedbackDto? feedback)
    {
        var todos = new List<HomeTodoDto>();

        if (isParentView)
        {
            if (dto.RemainingHours <= 5)
            {
                todos.Add(new HomeTodoDto
                {
                    Type = 1,
                    Title = "课时余额不足",
                    Desc = $"仅剩 {dto.RemainingHours:0.##} 课时，建议尽快续费以免停课",
                    Level = 2,
                    Entry = "billing"
                });
            }

            if (feedback is not null)
            {
                todos.Add(new HomeTodoDto
                {
                    Type = 4,
                    Title = "老师有新的课堂反馈",
                    Desc = $"{feedback.CourseName} · 待查看",
                    Level = 1,
                    Entry = "feedback"
                });
            }

            if (dto.PendingHomeworkCount > 0)
            {
                todos.Add(new HomeTodoDto
                {
                    Type = 2,
                    Title = $"{dto.StudentName}还有 {dto.PendingHomeworkCount} 项作业未完成",
                    Desc = "可在作业模块查看明细",
                    Level = 1,
                    Entry = "homework"
                });
            }

            return todos;
        }

        if (dto.PendingHomeworkCount > 0)
        {
            todos.Add(new HomeTodoDto
            {
                Type = 2,
                Title = $"有 {dto.PendingHomeworkCount} 项作业待完成",
                Desc = "记得在截止时间前提交",
                Level = 2,
                Entry = "homework"
            });
        }

        if (dto.NextSchedule is not null && dto.NextSchedule.StartTime.Date == DateTime.UtcNow.Date)
        {
            todos.Add(new HomeTodoDto
            {
                Type = 3,
                Title = "今天有课，记得到场签到",
                Desc = dto.NextSchedule.CourseName,
                Level = 1,
                Entry = "schedule",
                RelatedId = dto.NextSchedule.Id
            });
        }

        if (dto.LessonNote is not null)
        {
            todos.Add(new HomeTodoDto
            {
                Type = 5,
                Title = "新的一节课讲解已生成",
                Desc = $"{dto.LessonNote.CourseName} · 建议课后复盘",
                Level = 1,
                Entry = "lesson"
            });
        }

        return todos;
    }

    private async Task<List<ScheduleListDto>> QuerySchedulesAsync(DateTime from, DateTime to, long teacherId)
    {
        return await _scheduleRepo.AsQueryable()
            .InnerJoin<Course>((s, c) => s.CourseId == c.Id)
            .InnerJoin<Teacher>((s, c, t) => s.TeacherId == t.Id)
            .Where((s, c, t) => s.TenantId == CurrentUser.TenantId && s.TeacherId == teacherId &&
                                s.StartTime >= from && s.StartTime < to &&
                                s.Status != (int)ScheduleStatus.Cancelled && s.IsDeleted == false)
            .OrderBy((s, c, t) => s.StartTime)
            .Select((s, c, t) => new ScheduleListDto
            {
                Id = s.Id,
                ScheduleNo = s.ScheduleNo,
                CourseId = s.CourseId,
                CourseName = c.CourseName,
                TeacherId = s.TeacherId,
                TeacherName = t.RealName,
                StartTime = s.StartTime,
                EndTime = s.EndTime,
                Location = s.Location,
                Status = s.Status,
                SourceType = s.SourceType
            })
            .ToListAsync();
    }
}
