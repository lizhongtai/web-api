using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SqlSugar;
using web_core_V2.Application.Reports.Dto;
using web_core_V2.Core.Common;
using web_core_V2.Core.Common.Exceptions;
using web_core_V2.Core.Domain.Constants;
using web_core_V2.Core.Domain.Entities;
using web_core_V2.Core.Domain.Enums;
using web_core_V2.Core.Infrastructure.Repositories;
using web_core_V2.Core.Infrastructure.Support;

namespace web_core_V2.Application.Reports;

/// <summary>学习报告服务（doc 16）</summary>
[ApiDescriptionSettings("Default")]
[Authorize]
public sealed class ReportAppService : IReportAppService, IDynamicApiController, IScoped
{
    private readonly IRealtimeNotificationService _realtime;

    private readonly ISqlSugarClient _sqlSugarClient;
    private readonly IRepository<Attendance> _attendanceRepo;
    private readonly IRepository<CourseStudent> _courseStudentRepo;
    private readonly IRepository<Homework> _homeworkRepo;
    private readonly IRepository<HomeworkStudent> _homeworkStudentRepo;
    private readonly IRepository<ParentStudent> _parentStudentRepo;
    private readonly IRepository<Report> _reportRepo;
    private readonly IRepository<ReportComment> _reportCommentRepo;
    private readonly IRepository<ReportKnowledge> _reportKnowledgeRepo;
    private readonly IRepository<ReportMetric> _reportMetricRepo;
    private readonly IRepository<Schedule> _scheduleRepo;
    private readonly IRepository<ScheduleStudent> _scheduleStudentRepo;
    private readonly IRepository<Student> _studentRepo;
    private readonly IRepository<StudentDailySnapshot> _studentDailySnapshotRepo;
    private readonly IRepository<StudyRecord> _studyRecordRepo;
    private readonly IRepository<StudyRecordTag> _studyRecordTagRepo;
    private readonly IRepository<SysConfig> _sysConfigRepo;
    private readonly IRepository<Teacher> _teacherRepo;
    private readonly IRepository<WrongQuestionTag> _wrongQuestionTagRepo;

    private readonly IDataScopeService _dataScope;

    public ReportAppService(
        IDataScopeService dataScope,
        ISqlSugarClient sqlSugarClient,
        IRepository<Attendance> attendanceRepo,
        IRepository<CourseStudent> courseStudentRepo,
        IRepository<Homework> homeworkRepo,
        IRepository<HomeworkStudent> homeworkStudentRepo,
        IRepository<ParentStudent> parentStudentRepo,
        IRepository<Report> reportRepo,
        IRepository<ReportComment> reportCommentRepo,
        IRepository<ReportKnowledge> reportKnowledgeRepo,
        IRepository<ReportMetric> reportMetricRepo,
        IRepository<Schedule> scheduleRepo,
        IRepository<ScheduleStudent> scheduleStudentRepo,
        IRepository<Student> studentRepo,
        IRepository<StudentDailySnapshot> studentDailySnapshotRepo,
        IRepository<StudyRecord> studyRecordRepo,
        IRepository<StudyRecordTag> studyRecordTagRepo,
        IRepository<SysConfig> sysConfigRepo,
        IRepository<Teacher> teacherRepo,
        IRepository<WrongQuestionTag> wrongQuestionTagRepo,
        IRealtimeNotificationService? realtime = null)
    {
        _dataScope = dataScope;
        _sqlSugarClient = sqlSugarClient;
        _attendanceRepo = attendanceRepo;
        _courseStudentRepo = courseStudentRepo;
        _homeworkRepo = homeworkRepo;
        _homeworkStudentRepo = homeworkStudentRepo;
        _parentStudentRepo = parentStudentRepo;
        _reportRepo = reportRepo;
        _reportCommentRepo = reportCommentRepo;
        _reportKnowledgeRepo = reportKnowledgeRepo;
        _reportMetricRepo = reportMetricRepo;
        _scheduleRepo = scheduleRepo;
        _scheduleStudentRepo = scheduleStudentRepo;
        _studentRepo = studentRepo;
        _studentDailySnapshotRepo = studentDailySnapshotRepo;
        _studyRecordRepo = studyRecordRepo;
        _studyRecordTagRepo = studyRecordTagRepo;
        _sysConfigRepo = sysConfigRepo;
        _teacherRepo = teacherRepo;
        _wrongQuestionTagRepo = wrongQuestionTagRepo;

        _realtime = realtime ?? new NullRealtimeNotificationService();
    }

    #region 学生报告

    [Route("/api/reports/students/{studentId:long}/overview")]
    [HttpGet]
    public async Task<StudentReportDto> GetStudentReportAsync(long studentId, [FromQuery] ReportPeriodInput input)
    {
        await EnsureStudentVisibleAsync(studentId);

        var (from, to) = ResolvePeriod(input);
        var student = await _studentRepo.AsQueryable()
            .Where(x => x.Id == studentId && x.TenantId == CurrentUser.TenantId)
            .FirstAsync() ?? throw BusinessException.NotFound("学生不存在");

        var dto = new StudentReportDto
        {
            StudentId = studentId,
            StudentName = student.RealName,
            PeriodType = input.PeriodType,
            StartDate = from,
            EndDate = to,
            PeriodLabel = BuildPeriodLabel(from, to, input.PeriodType)
        };

        // ---- 课程 ----
        var schedules = await _scheduleStudentRepo.AsQueryable()
            .InnerJoin<Schedule>((ss, s) => ss.ScheduleId == s.Id)
            .Where((ss, s) => ss.StudentId == studentId && ss.TenantId == CurrentUser.TenantId && ss.IsDeleted == false)
            .Where((ss, s) => s.StartTime >= from && s.StartTime < to)
            .Select((ss, s) => new { s.Id, s.Status, s.SourceType, s.StartTime, s.EndTime })
            .ToListAsync();

        dto.CourseTotal = schedules.Count;
        dto.CourseCompleted = schedules.Count(x => x.Status == (int)ScheduleStatus.Completed);
        dto.CourseCancelled = schedules.Count(x => x.Status == (int)ScheduleStatus.Cancelled);
        dto.CourseLeave = schedules.Count(x => x.Status == (int)ScheduleStatus.Leave);
        dto.CourseMakeup = schedules.Count(x => x.SourceType == (int)ScheduleSourceType.Makeup);
        dto.TotalHours = Math.Round(
            schedules.Where(x => x.Status == (int)ScheduleStatus.Completed)
                .Sum(x => (decimal)(x.EndTime - x.StartTime).TotalHours), 2);

        // ---- 出勤（doc 8.3：出勤率 = 正常出勤 / 应到，请假是否计入分母走配置） ----
        var leaveInDenominator = await GetConfigBoolAsync("Report:LeaveInAttendanceDenominator", false);

        var attendance = await _attendanceRepo.AsQueryable()
            .InnerJoin<Schedule>((a, s) => a.ScheduleId == s.Id)
            .Where((a, s) => a.StudentId == studentId && a.TenantId == CurrentUser.TenantId && a.IsDeleted == false)
            .Where((a, s) => s.StartTime >= from && s.StartTime < to)
            .Select((a, s) => new { a.Status })
            .ToListAsync();

        dto.AttendancePresent = attendance.Count(x => x.Status == (int)AttendanceStatus.Present);
        dto.AttendanceLate = attendance.Count(x => x.Status == (int)AttendanceStatus.Late);
        dto.AttendanceAbsent = attendance.Count(x => x.Status == (int)AttendanceStatus.Absent);
        dto.AttendanceLeave = attendance.Count(x => x.Status == (int)AttendanceStatus.Leave);

        var denominator = dto.AttendancePresent + dto.AttendanceLate + dto.AttendanceAbsent +
                          (leaveInDenominator ? dto.AttendanceLeave : 0);
        dto.AttendanceRate = denominator == 0
            ? 0
            : Math.Round((decimal)(dto.AttendancePresent + dto.AttendanceLate) / denominator * 100, 2);

        // ---- 作业 ----
        var homework = await _homeworkStudentRepo.AsQueryable()
            .InnerJoin<Homework>((hs, h) => hs.HomeworkId == h.Id)
            .Where((hs, h) => hs.StudentId == studentId && hs.TenantId == CurrentUser.TenantId && hs.IsDeleted == false)
            .Where((hs, h) => h.CreatedTime >= from && h.CreatedTime < to)
            .Select((hs, h) => new { hs.Id, hs.Status, hs.Deadline, h.MaxScore })
            .ToListAsync();

        dto.HomeworkAssigned = homework.Count;
        dto.HomeworkSubmitted = homework.Count(x => x.Status >= (int)HomeworkStudentStatus.Submitted);
        dto.HomeworkOverdue = homework.Count(x =>
            x.Status == (int)HomeworkStudentStatus.Pending && x.Deadline < DateTime.UtcNow);

        var scores = await _homeworkStudentRepo.AsQueryable()
            .InnerJoin<Submission>((hs, sub) => sub.HomeworkStudentId == hs.Id)
            .Where((hs, sub) => hs.StudentId == studentId && hs.TenantId == CurrentUser.TenantId &&
                                sub.Score.HasValue && sub.IsDeleted == false &&
                                sub.SubmitTime >= from && sub.SubmitTime < to)
            .Select((hs, sub) => sub.Score)
            .ToListAsync();

        var validScores = scores.Where(x => x.HasValue).Select(x => x!.Value).ToList();
        if (validScores.Count > 0)
        {
            dto.AverageScore = Math.Round(validScores.Average(), 2);
            dto.MaxScore = validScores.Max();
            dto.MinScore = validScores.Min();
        }

        dto.Knowledge = await GetStudentKnowledgeAsync(studentId);
        dto.Trend = await GetStudentTrendAsync(studentId, from, to);
        dto.Metrics = BuildStudentMetrics(dto);

        // ---- 老师评价 / 建议：优先取周期内最近一条学习记录，无则兜底取最新 ----
        var latestRecord = await _studyRecordRepo.AsQueryable()
            .Where(x => x.StudentId == studentId && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false &&
                        x.CreatedTime >= from && x.CreatedTime < to)
            .OrderByDescending(x => x.CreatedTime)
            .FirstAsync()
            ?? await _studyRecordRepo.AsQueryable()
                .Where(x => x.StudentId == studentId && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
                .OrderByDescending(x => x.CreatedTime)
                .FirstAsync();

        if (latestRecord is not null)
        {
            dto.TeacherComment = latestRecord.Performance ?? latestRecord.Summary;
            dto.Suggestion = latestRecord.NextPlan ?? latestRecord.Weakness;
        }

        return dto;
    }

    [Route("/api/reports/students/{studentId:long}/trend")]
    [HttpGet]
    public async Task<List<ReportTrendPointDto>> GetStudentTrendAsync(long studentId, [FromQuery] DateTime from, [FromQuery] DateTime to)
    {
        await EnsureStudentVisibleAsync(studentId);

        var snapshots = await _studentDailySnapshotRepo.AsQueryable()
            .Where(x => x.StudentId == studentId && x.TenantId == CurrentUser.TenantId &&
                        x.Date >= from && x.Date < to && x.IsDeleted == false)
            .OrderBy(x => x.Date)
            .ToListAsync();

        if (snapshots.Count > 0)
        {
            return snapshots.Select(x => new ReportTrendPointDto
            {
                Date = x.Date.ToString("MM-dd"),
                CourseCount = x.CourseCount,
                AttendanceCount = x.AttendanceCount,
                HomeworkSubmitCount = x.HomeworkSubmitCount,
                AverageScore = x.AverageScore
            }).ToList();
        }

        // 无快照时实时聚合（保证报告页面首屏可用）
        var courses = await _scheduleStudentRepo.AsQueryable()
            .InnerJoin<Schedule>((ss, s) => ss.ScheduleId == s.Id)
            .Where((ss, s) => ss.StudentId == studentId && ss.TenantId == CurrentUser.TenantId && ss.IsDeleted == false)
            .Where((ss, s) => s.StartTime >= from && s.StartTime < to)
            .GroupBy((ss, s) => s.StartTime.Date)
            .Select((ss, s) => new { Date = s.StartTime.Date, Count = SqlFunc.AggregateCount(s.Id) })
            .ToListAsync();

        return courses
            .OrderBy(x => x.Date)
            .Select(x => new ReportTrendPointDto { Date = x.Date.ToString("MM-dd"), CourseCount = x.Count })
            .ToList();
    }

    /// <summary>出勤明细（doc API）</summary>
    [Route("/api/reports/students/{studentId:long}/attendance")]
    [HttpGet]
    public async Task<List<AttendanceRecordDto>> GetStudentAttendanceAsync(long studentId, [FromQuery] ReportPeriodInput input)
    {
        await EnsureStudentVisibleAsync(studentId);
        var (from, to) = ResolvePeriod(input);

        return await _attendanceRepo.AsQueryable()
            .InnerJoin<Schedule>((a, s) => a.ScheduleId == s.Id)
            .InnerJoin<Course>((a, s, c) => s.CourseId == c.Id)
            .Where((a, s, c) => a.StudentId == studentId && a.TenantId == CurrentUser.TenantId && a.IsDeleted == false)
            .Where((a, s, c) => s.StartTime >= from && s.StartTime < to)
            .OrderByDescending((a, s, c) => s.StartTime)
            .Select((a, s, c) => new AttendanceRecordDto
            {
                ScheduleId = s.Id,
                CourseName = c.CourseName,
                StartTime = s.StartTime,
                Status = a.Status,
                StatusName = EnumDisplay.AttendanceText(a.Status),
                SignInTime = a.SignInTime,
                SignInType = a.SignInType
            })
            .ToListAsync();
    }

    /// <summary>作业明细（doc API）</summary>
    [Route("/api/reports/students/{studentId:long}/homework")]
    [HttpGet]
    public async Task<List<HomeworkRecordDto>> GetStudentHomeworkAsync(long studentId, [FromQuery] ReportPeriodInput input)
    {
        await EnsureStudentVisibleAsync(studentId);
        var (from, to) = ResolvePeriod(input);

        return await _homeworkStudentRepo.AsQueryable()
            .InnerJoin<Homework>((hs, h) => hs.HomeworkId == h.Id)
            .LeftJoin<Submission>((hs, h, sub) => sub.HomeworkStudentId == hs.Id && sub.IsDeleted == false)
            .Where((hs, h, sub) => hs.StudentId == studentId && hs.TenantId == CurrentUser.TenantId && hs.IsDeleted == false)
            .Where((hs, h, sub) => h.CreatedTime >= from && h.CreatedTime < to)
            .OrderByDescending((hs, h, sub) => h.CreatedTime)
            .Select((hs, h, sub) => new HomeworkRecordDto
            {
                HomeworkId = h.Id,
                Title = h.Title,
                Deadline = hs.Deadline ?? h.Deadline,
                Status = hs.Status,
                SubmitTime = sub.SubmitTime,
                Score = sub.Score,
                IsLate = sub.IsLate
            })
            .ToListAsync();
    }

    /// <summary>知识点掌握情况（doc 8.4）</summary>
    [Route("/api/reports/students/{studentId:long}/knowledge")]
    [HttpGet]
    public async Task<List<KnowledgeMasteryDto>> GetStudentKnowledgeAsync(long studentId)
    {
        await EnsureStudentVisibleAsync(studentId);

        var rows = await _studyRecordTagRepo.AsQueryable()
            .InnerJoin<StudyRecord>((srt, sr) => srt.StudyRecordId == sr.Id)
            .InnerJoin<StudyTag>((srt, sr, tag) => srt.TagId == tag.Id)
            .Where((srt, sr, tag) => sr.StudentId == studentId && sr.TenantId == CurrentUser.TenantId && sr.IsDeleted == false)
            .GroupBy((srt, sr, tag) => new { tag.Id, tag.Name, tag.Type })
            .Select((srt, sr, tag) => new
            {
                TagId = tag.Id,
                tag.Name,
                TagType = tag.Type,
                OccurrenceCount = SqlFunc.AggregateCount(srt.Id)
            })
            .ToListAsync();

        var tags = new List<KnowledgeMasteryDto>(rows.Count);
        foreach (var row in rows)
        {
            var isWeakness = row.TagType == (int)StudyTagType.Weakness;
            var score = isWeakness
                ? Math.Max(0, 60 - row.OccurrenceCount * 15)
                : Math.Min(100, row.OccurrenceCount * 20);
            var status = isWeakness
                ? (int)KnowledgeMastery.NeedImprove
                : score >= 80
                    ? (int)KnowledgeMastery.Mastered
                    : score >= 40
                        ? (int)KnowledgeMastery.Learning
                        : (int)KnowledgeMastery.NeedImprove;

            tags.Add(new KnowledgeMasteryDto
            {
                TagId = row.TagId,
                Name = row.Name,
                OccurrenceCount = row.OccurrenceCount,
                MasteryScore = score,
                Status = status
            });
        }

        // 错题知识点补充
        var wrongTags = await _wrongQuestionTagRepo.AsQueryable()
            .InnerJoin<WrongQuestion>((wqt, wq) => wqt.WrongQuestionId == wq.Id)
            .InnerJoin<StudyTag>((wqt, wq, tag) => wqt.TagId == tag.Id)
            .Where((wqt, wq, tag) => wq.StudentId == studentId && wq.TenantId == CurrentUser.TenantId && wq.IsDeleted == false)
            .Select((wqt, wq, tag) => new { tag.Id, tag.Name })
            .ToListAsync();

        foreach (var wrong in wrongTags)
        {
            var existed = tags.FirstOrDefault(x => x.TagId == wrong.Id);
            if (existed is null)
            {
                tags.Add(new KnowledgeMasteryDto
                {
                    TagId = wrong.Id,
                    Name = wrong.Name,
                    Status = (int)KnowledgeMastery.NeedImprove,
                    OccurrenceCount = 1,
                    MasteryScore = 20
                });
            }
            else
            {
                existed.Status = (int)KnowledgeMastery.NeedImprove;
                existed.MasteryScore = Math.Max(0, existed.MasteryScore - 20);
            }
        }

        return tags;
    }

    #endregion

    #region 家长报告

    /// <summary>家长报告：仅暴露孩子整体情况，不含教师内部管理指标（doc 8.6）</summary>
    [Route("/api/reports/parent/students/{studentId:long}/overview")]
    [HttpGet]
    public async Task<ParentReportDto> GetParentReportAsync(long studentId, [FromQuery] ReportPeriodInput input)
    {
        await EnsureStudentVisibleAsync(studentId);
        var report = await GetStudentReportAsync(studentId, input);

        return new ParentReportDto
        {
            StudentId = report.StudentId,
            StudentName = report.StudentName,
            PeriodLabel = report.PeriodLabel,
            CourseTotal = report.CourseTotal,
            AttendanceCount = report.AttendancePresent + report.AttendanceLate,
            AttendanceRate = report.AttendanceRate,
            HomeworkSubmitted = report.HomeworkSubmitted,
            AverageScore = report.AverageScore,
            TeacherComment = report.TeacherComment,
            Suggestion = report.Suggestion
        };
    }

    #endregion

    #region 老师报告

    [Route("/api/reports/teachers/{teacherId:long}/overview")]
    [HttpGet]
    public async Task<TeacherReportDto> GetTeacherReportAsync(long teacherId, [FromQuery] ReportPeriodInput input)
    {
        await EnsureTeacherVisibleAsync(teacherId);

        var (from, to) = ResolvePeriod(input);
        var teacher = await _teacherRepo.AsQueryable()
            .Where(x => x.Id == teacherId && x.TenantId == CurrentUser.TenantId)
            .FirstAsync() ?? throw BusinessException.NotFound("老师不存在");

        var dto = new TeacherReportDto
        {
            TeacherId = teacherId,
            TeacherName = teacher.RealName,
            PeriodLabel = BuildPeriodLabel(from, to, input.PeriodType)
        };

        var schedules = await _scheduleRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.TeacherId == teacherId && x.IsDeleted == false)
            .Where(x => x.StartTime >= from && x.StartTime < to)
            .ToListAsync();

        dto.CourseTotal = schedules.Count;

        var scheduleIds = schedules.Select(x => x.Id).ToList();

        var studentIds = scheduleIds.Count == 0
            ? new List<long>()
            : await _scheduleStudentRepo.AsQueryable()
                .Where(x => scheduleIds.Contains(x.ScheduleId) && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
                .Select(x => x.StudentId)
                .Distinct()
                .ToListAsync();

        dto.StudentCount = studentIds.Count;

        if (scheduleIds.Count > 0)
        {
            var attendance = await _attendanceRepo.AsQueryable()
                .Where(x => scheduleIds.Contains(x.ScheduleId) && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
                .ToListAsync();

            var leaveInDenominator = await GetConfigBoolAsync("Report:LeaveInAttendanceDenominator", false);
            var valid = attendance.Count(x => x.Status is (int)AttendanceStatus.Present or (int)AttendanceStatus.Late);
            var absent = attendance.Count(x => x.Status == (int)AttendanceStatus.Absent);
            var leave = attendance.Count(x => x.Status == (int)AttendanceStatus.Leave);
            var denominator = valid + absent + (leaveInDenominator ? leave : 0);
            dto.AttendanceRate = denominator == 0 ? 0 : Math.Round((decimal)valid / denominator * 100, 2);

            // 需要关注：连续缺勤（近 3 次均为缺勤）
            foreach (var studentId in studentIds)
            {
                var recent = attendance
                    .Where(x => x.StudentId == studentId)
                    .OrderByDescending(x => x.CreatedTime)
                    .Take(3)
                    .ToList();

                if (recent.Count == 3 && recent.All(x => x.Status == (int)AttendanceStatus.Absent))
                {
                    dto.ContinuousAbsentCount++;
                    await AddFocusName(dto, studentId, "连续缺勤");
                }
            }
        }

        // 作业完成率
        var homework = await _homeworkRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.TeacherId == teacherId && x.IsDeleted == false)
            .Where(x => x.CreatedTime >= from && x.CreatedTime < to)
            .Select(x => x.Id)
            .ToListAsync();

        if (homework.Count > 0)
        {
            var assigned = await _homeworkStudentRepo.AsQueryable()
                .Where(x => homework.Contains(x.HomeworkId) && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
                .ToListAsync();

            var submitted = assigned.Count(x => x.Status >= (int)HomeworkStudentStatus.Submitted);
            dto.HomeworkSubmitRate = assigned.Count == 0 ? 0 : Math.Round((decimal)submitted / assigned.Count * 100, 2);

            // 作业连续未交（仅统计已逾期的未交作业）
            var nowUtc = DateTime.UtcNow;
            foreach (var group in assigned.Where(x => x.Status == (int)HomeworkStudentStatus.Pending &&
                                                      x.Deadline.HasValue && x.Deadline.Value < nowUtc)
                         .GroupBy(x => x.StudentId)
                         .Where(g => g.Count() >= 2))
            {
                dto.ContinuousMissingHomeworkCount++;
                await AddFocusName(dto, group.Key, "作业连续未交");
            }
        }

        // 成绩明显下降：最近两次作业平均分对比
        foreach (var studentId in studentIds)
        {
            var scores = await _homeworkStudentRepo.AsQueryable()
                .InnerJoin<Homework>((hs, h) => hs.HomeworkId == h.Id)
                .InnerJoin<Submission>((hs, h, sub) => sub.HomeworkStudentId == hs.Id)
                .Where((hs, h, sub) => hs.StudentId == studentId && hs.TenantId == CurrentUser.TenantId &&
                                       sub.Score.HasValue && sub.IsDeleted == false)
                .OrderByDescending((hs, h, sub) => sub.SubmitTime)
                .Select((hs, h, sub) => new { sub.Score, h.MaxScore })
                .Take(2)
                .ToListAsync();

            if (scores.Count == 2 && scores[0].Score.HasValue && scores[1].Score.HasValue)
            {
                var max0 = scores[0].MaxScore is > 0 ? scores[0].MaxScore!.Value : 100m;
                var max1 = scores[1].MaxScore is > 0 ? scores[1].MaxScore!.Value : 100m;
                var pct0 = scores[0].Score!.Value / max0 * 100m;
                var pct1 = scores[1].Score!.Value / max1 * 100m;
                if (pct0 < pct1 - 10m)
                {
                    dto.ScoreDeclinedCount++;
                    await AddFocusName(dto, studentId, "成绩明显下降");
                }
            }
        }

        // 待跟进学习记录：最近课程已完成但无学习记录
        var completedIds = schedules.Where(x => x.Status == (int)ScheduleStatus.Completed).Select(x => x.Id).ToList();
        if (completedIds.Count > 0)
        {
            var recorded = await _studyRecordRepo.AsQueryable()
                .Where(x => completedIds.Contains(x.ScheduleId ?? 0) && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
                .Select(x => x.ScheduleId)
                .Distinct()
                .ToListAsync();

            dto.PendingStudyRecordCount = completedIds.Count(id => !recorded.Contains(id));
        }

        dto.Students = await GetTeacherStudentsAsync(teacherId, input);
        return dto;
    }

    [Route("/api/reports/teachers/{teacherId:long}/students")]
    [HttpGet]
    public async Task<List<TeacherStudentReportDto>> GetTeacherStudentsAsync(long teacherId, [FromQuery] ReportPeriodInput input)
    {
        await EnsureTeacherVisibleAsync(teacherId);
        var (from, to) = ResolvePeriod(input);

        var studentIds = await _courseStudentRepo.AsQueryable()
            .InnerJoin<Course>((cs, c) => cs.CourseId == c.Id)
            .Where((cs, c) => c.TeacherId == teacherId && cs.TenantId == CurrentUser.TenantId && cs.IsDeleted == false)
            .Select((cs, c) => cs.StudentId)
            .Distinct()
            .ToListAsync();

        var result = new List<TeacherStudentReportDto>();

        foreach (var studentId in studentIds)
        {
            var report = await GetStudentReportAsync(studentId, new ReportPeriodInput
            {
                PeriodType = (int)ReportPeriodType.Custom,
                From = from,
                To = to
            });

            result.Add(new TeacherStudentReportDto
            {
                StudentId = report.StudentId,
                StudentName = report.StudentName,
                CourseTotal = report.CourseTotal,
                AttendanceCount = report.AttendancePresent + report.AttendanceLate,
                AttendanceRate = report.AttendanceRate,
                HomeworkSubmitted = report.HomeworkSubmitted,
                AverageScore = report.AverageScore
            });
        }

        return result.OrderBy(x => x.AttendanceRate).ToList();
    }

    [Route("/api/reports/teachers/{teacherId:long}/attendance")]
    [HttpGet]
    public async Task<TeacherReportDto> GetTeacherAttendanceAsync(long teacherId, [FromQuery] ReportPeriodInput input)
    {
        // 出勤维度复用老师报告，避免重复实现
        return await GetTeacherReportAsync(teacherId, input);
    }

    [Route("/api/reports/teachers/{teacherId:long}/homework")]
    [HttpGet]
    public async Task<TeacherReportDto> GetTeacherHomeworkAsync(long teacherId, [FromQuery] ReportPeriodInput input)
        => await GetTeacherReportAsync(teacherId, input);

    #endregion

    #region 机构报告

    [Route("/api/reports/tenant/overview")]
    [HttpGet]
    public async Task<TenantReportDto> GetTenantReportAsync([FromQuery] ReportPeriodInput input)
    {
        CurrentUser.RequireAdmin();
        var (from, to) = ResolvePeriod(input);

        var dto = new TenantReportDto { PeriodLabel = BuildPeriodLabel(from, to, input.PeriodType) };

        dto.TeacherCount = await _teacherRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.IsDeleted == false && x.Status == (int)CommonStatus.Enabled)
            .CountAsync();

        dto.StudentCount = await _studentRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.IsDeleted == false && x.Status == (int)CommonStatus.Enabled)
            .CountAsync();

        var schedules = await _scheduleRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .Where(x => x.StartTime >= from && x.StartTime < to)
            .ToListAsync();

        dto.CourseTotal = schedules.Count;
        dto.CourseCompleted = schedules.Count(x => x.Status == (int)ScheduleStatus.Completed);
        dto.CourseCancelled = schedules.Count(x => x.Status == (int)ScheduleStatus.Cancelled);

        var scheduleIds = schedules.Select(x => x.Id).ToList();

        if (scheduleIds.Count > 0)
        {
            var attendance = await _attendanceRepo.AsQueryable()
                .Where(x => scheduleIds.Contains(x.ScheduleId) && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
                .ToListAsync();

            var leaveInDenominator = await GetConfigBoolAsync("Report:LeaveInAttendanceDenominator", false);
            var valid = attendance.Count(x => x.Status is (int)AttendanceStatus.Present or (int)AttendanceStatus.Late);
            var absent = attendance.Count(x => x.Status == (int)AttendanceStatus.Absent);
            var leave = attendance.Count(x => x.Status == (int)AttendanceStatus.Leave);
            var denominator = valid + absent + (leaveInDenominator ? leave : 0);
            dto.AttendanceRate = denominator == 0 ? 0 : Math.Round((decimal)valid / denominator * 100, 2);
        }

        var assigned = await _homeworkStudentRepo.AsQueryable()
            .InnerJoin<Homework>((hs, h) => hs.HomeworkId == h.Id)
            .Where((hs, h) => hs.TenantId == CurrentUser.TenantId && hs.IsDeleted == false)
            .Where((hs, h) => h.CreatedTime >= from && h.CreatedTime < to)
            .ToListAsync();

        var submitted = assigned.Count(x => x.Status >= (int)HomeworkStudentStatus.Submitted);
        dto.HomeworkSubmitRate = assigned.Count == 0 ? 0 : Math.Round((decimal)submitted / assigned.Count * 100, 2);

        dto.TotalHours = Math.Round(
            schedules.Where(x => x.Status == (int)ScheduleStatus.Completed)
                .Sum(x => (decimal)(x.EndTime - x.StartTime).TotalHours), 2);

        dto.Metrics =
        [
            Metric("teacher_count", "在职老师", dto.TeacherCount, "人"),
            Metric("student_count", "在读学生", dto.StudentCount, "人"),
            Metric("course_total", "排课总数", dto.CourseTotal, "节"),
            Metric("course_completed", "完成课程", dto.CourseCompleted, "节"),
            Metric("course_cancelled", "取消课程", dto.CourseCancelled, "节"),
            Metric("attendance_rate", "出勤率", dto.AttendanceRate, "%"),
            Metric("homework_submit_rate", "作业提交率", dto.HomeworkSubmitRate, "%"),
            Metric("total_hours", "累计课时", dto.TotalHours, "课时")
        ];

        return dto;
    }

    [Route("/api/reports/tenant/course")]
    [HttpGet]
    public Task<TenantReportDto> GetTenantCourseAsync([FromQuery] ReportPeriodInput input) => GetTenantReportAsync(input);

    [Route("/api/reports/tenant/attendance")]
    [HttpGet]
    public Task<TenantReportDto> GetTenantAttendanceAsync([FromQuery] ReportPeriodInput input) => GetTenantReportAsync(input);

    [Route("/api/reports/tenant/homework")]
    [HttpGet]
    public Task<TenantReportDto> GetTenantHomeworkAsync([FromQuery] ReportPeriodInput input) => GetTenantReportAsync(input);

    #endregion

    #region 报告归档（doc 8.7 / doc 8.8）

    /// <summary>生成并持久化学生月度报告</summary>
    [Route("/api/reports/students/{studentId:long}/generate")]
    [HttpPost]
    public async Task<GeneratedReportDto> GenerateStudentReportAsync(long studentId, [FromQuery] int periodType = (int)ReportPeriodType.Month)
    {
        if (!CurrentUser.IsSuperAdmin && !CurrentUser.IsInRole(AppConstants.Role.TenantAdmin) && !CurrentUser.IsInRole(AppConstants.Role.Teacher))
        {
            throw BusinessException.Forbidden("仅老师或管理员可生成正式学习报告");
        }

        var report = await GetStudentReportAsync(studentId, new ReportPeriodInput { PeriodType = periodType });

        var now = DateTime.UtcNow;
        var entity = new Report
        {
            TenantId = CurrentUser.TenantId,
            ReportType = (int)ReportType.Student,
            TargetType = (int)ReportTargetType.Student,
            TargetId = studentId,
            PeriodType = periodType,
            StartDate = report.StartDate,
            EndDate = report.EndDate,
            Status = (int)ReportStatus.Generated,
            GeneratedTime = now,
            CreatedTime = now,
            CreatedUserId = CurrentUser.UserId
        };

        _sqlSugarClient.AsTenant().BeginTran();
        try
        {
            await _reportRepo.Updateable()
                .SetColumns(x => new Report { IsDeleted = true, UpdatedTime = now, UpdatedUserId = CurrentUser.UserId })
                .Where(x => x.TenantId == CurrentUser.TenantId && x.TargetType == (int)ReportTargetType.Student &&
                            x.TargetId == studentId && x.PeriodType == periodType &&
                            x.StartDate == report.StartDate && x.EndDate == report.EndDate && x.IsDeleted == false)
                .ExecuteCommandAsync();

            entity.Id = await _reportRepo.Insertable(entity).ExecuteReturnBigIdentityAsync();

            await _reportMetricRepo.Insertable(report.Metrics.Select((metric, index) => new ReportMetric
            {
                TenantId = CurrentUser.TenantId,
                ReportId = entity.Id,
                MetricCode = metric.MetricCode,
                MetricName = metric.MetricName,
                MetricValue = metric.MetricValue,
                MetricValueText = metric.MetricValueText,
                Unit = metric.Unit,
                SortNo = index,
                CreatedTime = now
            }).ToArray()).ExecuteCommandAsync();

            if (report.Knowledge.Count > 0)
            {
                await _reportKnowledgeRepo.Insertable(report.Knowledge.Select(x => new ReportKnowledge
                {
                    TenantId = CurrentUser.TenantId,
                    ReportId = entity.Id,
                    KnowledgeTagId = x.TagId,
                    Status = x.Status,
                    OccurrenceCount = x.OccurrenceCount,
                    MasteryScore = x.MasteryScore,
                    CreatedTime = now
                }).ToArray()).ExecuteCommandAsync();
            }

            await _reportCommentRepo.Insertable(new ReportComment
            {
                TenantId = CurrentUser.TenantId,
                ReportId = entity.Id,
                AuthorUserId = CurrentUser.UserId,
                CommentType = (int)ReportCommentType.TeacherComment,
                Content = report.TeacherComment,
                CreatedTime = now
            }).ExecuteCommandAsync();

            await _reportCommentRepo.Insertable(new ReportComment
            {
                TenantId = CurrentUser.TenantId,
                ReportId = entity.Id,
                AuthorUserId = CurrentUser.UserId,
                CommentType = (int)ReportCommentType.Suggestion,
                Content = report.Suggestion,
                CreatedTime = now
            }).ExecuteCommandAsync();
            _sqlSugarClient.AsTenant().CommitTran();
        }
        catch
        {
            _sqlSugarClient.AsTenant().RollbackTran();
            throw;
        }

        try
        {
            await _realtime.PublishAsync(RealtimeEvent.Create(
                CurrentUser.TenantId,
                RealtimeEventTypes.ReportGenerated,
                "Student",
                studentId,
                new { reportId = entity.Id, periodType, report.StartDate, report.EndDate }));
        }
        catch
        {
            // 实时事件失败不影响报告生成结果
        }

        return new GeneratedReportDto
        {
            ReportId = entity.Id,
            ReportType = entity.ReportType,
            PeriodType = periodType,
            StartDate = entity.StartDate,
            EndDate = entity.EndDate,
            GeneratedTime = now
        };
    }

    #endregion

    #region 私有方法

    private static ReportMetricDto Metric(string code, string name, decimal value, string? unit) => new()
    {
        MetricCode = code,
        MetricName = name,
        MetricValue = value,
        Unit = unit
    };

    private static List<ReportMetricDto> BuildStudentMetrics(StudentReportDto dto) =>
    [
        Metric("course_total", "应上课程", dto.CourseTotal, "节"),
        Metric("course_completed", "实际完成", dto.CourseCompleted, "节"),
        Metric("course_cancelled", "取消", dto.CourseCancelled, "节"),
        Metric("course_leave", "请假", dto.CourseLeave, "节"),
        Metric("course_makeup", "补课", dto.CourseMakeup, "节"),
        Metric("total_hours", "累计课时", dto.TotalHours, "课时"),
        Metric("attendance_present", "正常出勤", dto.AttendancePresent, "次"),
        Metric("attendance_late", "迟到", dto.AttendanceLate, "次"),
        Metric("attendance_absent", "缺勤", dto.AttendanceAbsent, "次"),
        Metric("attendance_leave", "请假", dto.AttendanceLeave, "次"),
        Metric("attendance_rate", "出勤率", dto.AttendanceRate, "%"),
        Metric("homework_assigned", "布置作业", dto.HomeworkAssigned, "份"),
        Metric("homework_submitted", "已提交", dto.HomeworkSubmitted, "份"),
        Metric("homework_overdue", "逾期未交", dto.HomeworkOverdue, "份"),
        Metric("homework_avg_score", "平均得分", dto.AverageScore, "分")
    ];

    private static (DateTime From, DateTime To) ResolvePeriod(ReportPeriodInput input)
    {
        var today = DateTime.UtcNow.AddHours(8).Date;
        var weekDiff = ((int)today.DayOfWeek + 6) % 7;

        var (localFrom, localTo) = input.PeriodType switch
        {
            (int)ReportPeriodType.Week => (today.AddDays(-weekDiff), today.AddDays(1)),
            (int)ReportPeriodType.Month => (new DateTime(today.Year, today.Month, 1), today.AddDays(1)),
            (int)ReportPeriodType.Term => (today.AddMonths(-4), today.AddDays(1)),
            (int)ReportPeriodType.Custom => (
                input.From.HasValue
                    ? (input.From.Value.Kind == DateTimeKind.Utc ? input.From.Value.AddHours(8).Date : input.From.Value.Date)
                    : today.AddMonths(-1),
                input.To.HasValue
                    ? (input.To.Value.Kind == DateTimeKind.Utc ? input.To.Value.AddHours(8).Date.AddDays(1) : input.To.Value.Date.AddDays(1))
                    : today.AddDays(1)),
            _ => (new DateTime(today.Year, today.Month, 1), today.AddDays(1))
        };

        // 统一将北京时间日界线换算为 UTC，避免与数据库 UTC 字段比较时整体窗口右偏 8 小时
        return (
            DateTime.SpecifyKind(localFrom.AddHours(-8), DateTimeKind.Utc),
            DateTime.SpecifyKind(localTo.AddHours(-8), DateTimeKind.Utc));
    }

    private static string BuildPeriodLabel(DateTime from, DateTime to, int periodType)
    {
        var fromCn = (from.Kind == DateTimeKind.Utc ? from : DateTime.SpecifyKind(from, DateTimeKind.Utc)).AddHours(8);
        var toCn = (to.Kind == DateTimeKind.Utc ? to : DateTime.SpecifyKind(to, DateTimeKind.Utc)).AddHours(8);
        return periodType switch
        {
            (int)ReportPeriodType.Week => $"{fromCn:yyyy年M月d日} 当周",
            (int)ReportPeriodType.Month => $"{fromCn:yyyy年M月}",
            (int)ReportPeriodType.Term => $"{fromCn:yyyy年M月} 学期",
            _ => $"{fromCn:yyyy年M月d日}~{toCn.AddDays(-1):yyyy年M月d日}"
        };
    }

    private async Task AddFocusName(TeacherReportDto dto, long studentId, string reason)
    {
        var name = await _studentRepo.AsQueryable()
            .Where(x => x.Id == studentId)
            .Select(x => x.RealName)
            .FirstAsync();

        if (!string.IsNullOrEmpty(name))
        {
            dto.FocusStudentNames.Add($"{name}（{reason}）");
        }
    }

    private async Task<bool> GetConfigBoolAsync(string key, bool defaultValue)
    {
        var config = await _sysConfigRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId && x.ConfigKey == key && x.IsDeleted == false)
            .FirstAsync();

        return config is null ? defaultValue : config.ConfigValue?.Equals("true", StringComparison.OrdinalIgnoreCase) == true;
    }

    /// <summary>学生可见性：本人 / 家长绑定的孩子 / 老师名下学生 / 管理员（doc 17）</summary>
    private async Task EnsureStudentVisibleAsync(long studentId)
    {
        var student = await _studentRepo.AsQueryable()
            .Where(x => x.Id == studentId && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("学生不存在或无权访问");

        if (CurrentUser.IsSuperAdmin || CurrentUser.IsInRole(AppConstants.Role.TenantAdmin))
        {
            return;
        }

        if (CurrentUser.IsInRole(AppConstants.Role.Student))
        {
            var own = await _dataScope.RequireStudentIdAsync();
            if (own != studentId)
            {
                throw BusinessException.Forbidden("只能查看自己的学习报告");
            }

            return;
        }

        if (CurrentUser.IsInRole(AppConstants.Role.Parent))
        {
            var bound = await _parentStudentRepo.AsQueryable()
                .InnerJoin<Parent>((ps, p) => ps.ParentId == p.Id)
                .Where((ps, p) => p.UserId == CurrentUser.UserId && ps.StudentId == studentId &&
                                  ps.TenantId == CurrentUser.TenantId && ps.IsDeleted == false)
                .AnyAsync();

            if (!bound)
            {
                throw BusinessException.Forbidden("只能查看自己孩子的学习报告");
            }

            return;
        }

        if (CurrentUser.IsInRole(AppConstants.Role.Teacher))
        {
            var teacherId = CurrentUser.RequireTeacherId();
            var owned = await _dataScope.StudentBelongsToTeacherAsync(studentId, teacherId);

            if (!owned)
            {
                throw BusinessException.Forbidden("只能查看自己名下学生的报告");
            }

            return;
        }

        throw BusinessException.Forbidden("无权查看该学生报告");
    }

    private async Task EnsureTeacherVisibleAsync(long teacherId)
    {
        var exists = await _teacherRepo.AsQueryable()
            .AnyAsync(x => x.Id == teacherId && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false);

        if (!exists)
        {
            throw BusinessException.NotFound("老师不存在");
        }

        if (CurrentUser.IsSuperAdmin || CurrentUser.IsInRole(AppConstants.Role.TenantAdmin))
        {
            return;
        }

        if (CurrentUser.IsInRole(AppConstants.Role.Teacher))
        {
            if (CurrentUser.RequireTeacherId() != teacherId)
            {
                throw BusinessException.Forbidden("只能查看自己的教学报告");
            }

            return;
        }

        throw BusinessException.Forbidden("无权查看教学报告");
    }

    #endregion
}
