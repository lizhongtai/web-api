using SqlSugar;
using web_core_V2.Core.Infrastructure.Support;
using web_core_V2.Core.Domain.Entities;
using web_core_V2.Core.Domain.Enums;

namespace web_core_V2.Application.Reports;

/// <summary>
/// 报告生成服务（doc 8.8 三层：实时指标 + 每日快照 + 月度正式报告）
/// 不依赖登录上下文，供 Hangfire 定时任务与业务服务复用。
/// </summary>
public sealed class ReportGenerationService(
    ISqlSugarClient sqlSugarClient,
    IRepository<Attendance> attendanceRepo,
    IRepository<HomeworkStudent> homeworkStudentRepo,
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
    IRepository<Teacher> teacherRepo,
    IRealtimeNotificationService? realtime = null) : IScoped
{
    private readonly IRepository<Attendance> _attendanceRepo = attendanceRepo;
    private readonly IRepository<HomeworkStudent> _homeworkStudentRepo = homeworkStudentRepo;
    private readonly IRepository<Report> _reportRepo = reportRepo;
    private readonly IRepository<ReportComment> _reportCommentRepo = reportCommentRepo;
    private readonly IRepository<ReportKnowledge> _reportKnowledgeRepo = reportKnowledgeRepo;
    private readonly IRepository<ReportMetric> _reportMetricRepo = reportMetricRepo;
    private readonly IRepository<Schedule> _scheduleRepo = scheduleRepo;
    private readonly IRepository<ScheduleStudent> _scheduleStudentRepo = scheduleStudentRepo;
    private readonly IRepository<Student> _studentRepo = studentRepo;
    private readonly IRepository<StudentDailySnapshot> _studentDailySnapshotRepo = studentDailySnapshotRepo;
    private readonly IRepository<StudyRecord> _studyRecordRepo = studyRecordRepo;
    private readonly IRepository<StudyRecordTag> _studyRecordTagRepo = studyRecordTagRepo;
    private readonly IRepository<Teacher> _teacherRepo = teacherRepo;

    private readonly ISqlSugarClient _sqlSugarClient = sqlSugarClient;
    private readonly IRealtimeNotificationService _realtime = realtime ?? new NullRealtimeNotificationService();

    /// <summary>生成指定日期的学生每日快照（唯一键 TenantId + StudentId + Date）</summary>
    public async Task<int> GenerateDailySnapshotsAsync(long tenantId, DateTime date)
    {
        var day = date.Date;
        var next = day.AddDays(1);

        var students = await _studentRepo.AsQueryable()
            .Where(x => x.TenantId == tenantId && x.IsDeleted == false && x.Status == (int)CommonStatus.Enabled)
            .Select(x => x.Id)
            .ToListAsync();

        var generated = 0;

        foreach (var studentId in students)
        {
            var scheduleIds = await _scheduleStudentRepo.AsQueryable()
                .InnerJoin<Schedule>((ss, s) => ss.ScheduleId == s.Id)
                .Where((ss, s) => ss.StudentId == studentId && ss.TenantId == tenantId && ss.IsDeleted == false)
                .Where((ss, s) => s.StartTime >= day && s.StartTime < next)
                .Select((ss, s) => s.Id)
                .ToListAsync();

            var attendance = scheduleIds.Count == 0
                ? new List<int>()
                : await _attendanceRepo.AsQueryable()
                    .Where(x => scheduleIds.Contains(x.ScheduleId) && x.StudentId == studentId && x.TenantId == tenantId && x.IsDeleted == false)
                    .Select(x => x.Status)
                    .ToListAsync();

            var homework = await _homeworkStudentRepo.AsQueryable()
                .InnerJoin<Homework>((hs, h) => hs.HomeworkId == h.Id)
                .Where((hs, h) => hs.StudentId == studentId && hs.TenantId == tenantId && hs.IsDeleted == false)
                .Where((hs, h) => h.CreatedTime >= day && h.CreatedTime < next)
                .Select((hs, h) => hs.Status)
                .ToListAsync();

            var scores = await _homeworkStudentRepo.AsQueryable()
                .InnerJoin<Submission>((hs, sub) => sub.HomeworkStudentId == hs.Id)
                .Where((hs, sub) => hs.StudentId == studentId && hs.TenantId == tenantId &&
                                    sub.Score.HasValue && sub.IsDeleted == false)
                .Where((hs, sub) => sub.SubmitTime >= day && sub.SubmitTime < next)
                .Select((hs, sub) => sub.Score)
                .ToListAsync();

            var validScores = scores.Where(x => x.HasValue).Select(x => x!.Value).ToList();

            var learningMinutes = scheduleIds.Count == 0
                ? 0
                : (int)(await _scheduleRepo.AsQueryable()
                    .Where(x => scheduleIds.Contains(x.Id) && x.Status == (int)ScheduleStatus.Completed)
                    .ToListAsync())
                  .Sum(x => (x.EndTime - x.StartTime).TotalMinutes);

            var snapshot = new StudentDailySnapshot
            {
                TenantId = tenantId,
                StudentId = studentId,
                Date = day,
                CourseCount = scheduleIds.Count,
                AttendanceCount = attendance.Count(x => x == (int)AttendanceStatus.Present || x == (int)AttendanceStatus.Late),
                AbsentCount = attendance.Count(x => x == (int)AttendanceStatus.Absent),
                LeaveCount = attendance.Count(x => x == (int)AttendanceStatus.Leave),
                HomeworkCount = homework.Count,
                HomeworkSubmitCount = homework.Count(x => x >= (int)HomeworkStudentStatus.Submitted),
                AverageScore = validScores.Count == 0 ? 0 : Math.Round(validScores.Average(), 2),
                LearningMinutes = learningMinutes,
                CreatedTime = DateTime.UtcNow
            };

            var exists = await _studentDailySnapshotRepo.AsQueryable()
                .Where(x => x.TenantId == tenantId && x.StudentId == studentId && x.Date == day)
                .FirstAsync();

            if (exists is null)
            {
                await _studentDailySnapshotRepo.Insertable(snapshot).ExecuteCommandAsync();
            }
            else
            {
                snapshot.Id = exists.Id;
                snapshot.UpdatedTime = DateTime.UtcNow;
                await _studentDailySnapshotRepo.Updateable(snapshot).ExecuteCommandAsync();
            }

            generated++;
        }

        return generated;
    }

    /// <summary>生成并持久化学生正式报告</summary>
    public async Task<long> GenerateStudentReportAsync(
        long tenantId,
        long studentId,
        int periodType = (int)ReportPeriodType.Month,
        DateTime? from = null,
        DateTime? to = null)
    {
        var now = DateTime.UtcNow;
        var today = now.AddHours(8).Date;
        var weekDiff = ((int)today.DayOfWeek + 6) % 7;

        var (start, end) = periodType switch
        {
            (int)ReportPeriodType.Week => (today.AddDays(-weekDiff), today.AddDays(1)),
            (int)ReportPeriodType.Term => (today.AddMonths(-4), today.AddDays(1)),
            (int)ReportPeriodType.Custom => (
                (from ?? today.AddMonths(-1)).Date,
                to.HasValue ? (to.Value.TimeOfDay == TimeSpan.Zero ? to.Value.Date.AddDays(1) : to.Value) : today.AddDays(1)),
            _ => (new DateTime(today.Year, today.Month, 1), today.AddDays(1))
        };

        var report = new Report
        {
            TenantId = tenantId,
            ReportType = (int)ReportType.Student,
            TargetType = (int)ReportTargetType.Student,
            TargetId = studentId,
            PeriodType = periodType,
            StartDate = start,
            EndDate = end,
            Status = (int)ReportStatus.Generated,
            GeneratedTime = now,
            CreatedTime = now
        };

        _sqlSugarClient.AsTenant().BeginTran();
        try
        {
            await _reportRepo.Updateable()
                .SetColumns(x => new Report { IsDeleted = true, UpdatedTime = now })
                .Where(x => x.TenantId == tenantId && x.TargetType == (int)ReportTargetType.Student &&
                            x.TargetId == studentId && x.PeriodType == periodType &&
                            x.StartDate == start && x.EndDate == end && x.IsDeleted == false)
                .ExecuteCommandAsync();

            report.Id = await _reportRepo.Insertable(report).ExecuteReturnBigIdentityAsync();

            var metrics = await BuildMetricsAsync(tenantId, studentId, start, end);
            await _reportMetricRepo.Insertable(metrics.Select((metric, index) =>
            {
                metric.TenantId = tenantId;
                metric.ReportId = report.Id;
                metric.SortNo = index;
                metric.CreatedTime = now;
                return metric;
            }).ToArray()).ExecuteCommandAsync();

            var knowledge = await BuildKnowledgeAsync(tenantId, studentId, report.Id, start, end, now);
            if (knowledge.Length > 0)
            {
                await _reportKnowledgeRepo.Insertable(knowledge).ExecuteCommandAsync();
            }

            var comments = await BuildCommentsAsync(tenantId, studentId, report.Id, start, end, now);
            await _reportCommentRepo.Insertable(comments).ExecuteCommandAsync();
            _sqlSugarClient.AsTenant().CommitTran();
        }
        catch
        {
            _sqlSugarClient.AsTenant().RollbackTran();
            throw;
        }

        try
        {
            var evt = RealtimeEvent.Create(
                tenantId,
                RealtimeEventTypes.ReportGenerated,
                "Student",
                studentId,
                new { reportId = report.Id, periodType, start, end });
            evt.Routing.Tenant = false;
            evt.Routing.StudentIds.Add(studentId);
            await _realtime.PublishAsync(evt);
        }
        catch
        {
            // 实时事件失败不影响报告归档
        }

        return report.Id;
    }

    private async Task<List<ReportMetric>> BuildMetricsAsync(long tenantId, long studentId, DateTime start, DateTime end)
    {
        var scheduleRows = await _scheduleStudentRepo.AsQueryable()
            .InnerJoin<Schedule>((ss, s) => ss.ScheduleId == s.Id)
            .Where((ss, s) => ss.StudentId == studentId && ss.TenantId == tenantId && ss.IsDeleted == false)
            .Where((ss, s) => s.StartTime >= start && s.StartTime < end)
            .Select((ss, s) => new { s.Status, s.SourceType, s.StartTime, s.EndTime })
            .ToListAsync();

        var attendanceRows = await _attendanceRepo.AsQueryable()
            .InnerJoin<Schedule>((a, s) => a.ScheduleId == s.Id)
            .Where((a, s) => a.StudentId == studentId && a.TenantId == tenantId && a.IsDeleted == false)
            .Where((a, s) => s.StartTime >= start && s.StartTime < end)
            .Select((a, s) => a.Status)
            .ToListAsync();

        var homeworkRows = await _homeworkStudentRepo.AsQueryable()
            .InnerJoin<Homework>((hs, h) => hs.HomeworkId == h.Id)
            .Where((hs, h) => hs.StudentId == studentId && hs.TenantId == tenantId && hs.IsDeleted == false)
            .Where((hs, h) => h.CreatedTime >= start && h.CreatedTime < end)
            .Select((hs, h) => new { hs.Status, hs.Deadline })
            .ToListAsync();

        var scores = await _homeworkStudentRepo.AsQueryable()
            .InnerJoin<Submission>((hs, sub) => sub.HomeworkStudentId == hs.Id)
            .Where((hs, sub) => hs.StudentId == studentId && hs.TenantId == tenantId &&
                                sub.Score.HasValue && sub.IsDeleted == false &&
                                sub.SubmitTime >= start && sub.SubmitTime < end)
            .Select((hs, sub) => sub.Score)
            .ToListAsync();

        var validScores = scores.Where(x => x.HasValue).Select(x => x!.Value).ToList();

        var courseTotal = scheduleRows.Count;
        var present = attendanceRows.Count(x => x == (int)AttendanceStatus.Present);
        var late = attendanceRows.Count(x => x == (int)AttendanceStatus.Late);
        var absent = attendanceRows.Count(x => x == (int)AttendanceStatus.Absent);
        var leave = attendanceRows.Count(x => x == (int)AttendanceStatus.Leave);

        var denominator = present + late + absent;
        var rate = denominator == 0 ? 0 : Math.Round((decimal)(present + late) / denominator * 100, 2);

        return
        [
            Metric("course_total", "应上课程", courseTotal, "节"),
            Metric("course_completed", "实际完成", scheduleRows.Count(x => x.Status == (int)ScheduleStatus.Completed), "节"),
            Metric("course_cancelled", "取消", scheduleRows.Count(x => x.Status == (int)ScheduleStatus.Cancelled), "节"),
            Metric("course_leave", "请假", scheduleRows.Count(x => x.Status == (int)ScheduleStatus.Leave), "节"),
            Metric("course_makeup", "补课", scheduleRows.Count(x => x.SourceType == (int)ScheduleSourceType.Makeup), "节"),
            Metric("total_hours", "累计课时", Math.Round(scheduleRows
                .Where(x => x.Status == (int)ScheduleStatus.Completed)
                .Sum(x => (decimal)(x.EndTime - x.StartTime).TotalHours), 2), "课时"),
            Metric("attendance_present", "正常出勤", present, "次"),
            Metric("attendance_late", "迟到", late, "次"),
            Metric("attendance_absent", "缺勤", absent, "次"),
            Metric("attendance_leave", "请假", leave, "次"),
            Metric("attendance_rate", "出勤率", rate, "%"),
            Metric("homework_assigned", "布置作业", homeworkRows.Count, "份"),
            Metric("homework_submitted", "已提交",
                homeworkRows.Count(x => x.Status >= (int)HomeworkStudentStatus.Submitted), "份"),
            Metric("homework_overdue", "逾期未交",
                homeworkRows.Count(x => x.Status == (int)HomeworkStudentStatus.Pending && x.Deadline < DateTime.UtcNow), "份"),
            Metric("homework_avg_score", "平均得分", validScores.Count == 0 ? 0 : Math.Round(validScores.Average(), 2), "分")
        ];
    }

    private async Task<ReportKnowledge[]> BuildKnowledgeAsync(long tenantId, long studentId, long reportId, DateTime start, DateTime end, DateTime now)
    {
        var tags = await _studyRecordTagRepo.AsQueryable()
            .InnerJoin<StudyRecord>((srt, sr) => srt.StudyRecordId == sr.Id)
            .InnerJoin<StudyTag>((srt, sr, tag) => srt.TagId == tag.Id)
            .Where((srt, sr, tag) => sr.StudentId == studentId && sr.TenantId == tenantId &&
                                     sr.IsDeleted == false && sr.CreatedTime >= start && sr.CreatedTime < end)
            .GroupBy((srt, sr, tag) => new { tag.Id, tag.Type })
            .Select((srt, sr, tag) => new { TagId = tag.Id, TagType = tag.Type, Count = SqlFunc.AggregateCount(srt.Id) })
            .ToListAsync();

        return tags.Select(x =>
        {
            var isWeakness = x.TagType == (int)StudyTagType.Weakness;
            var score = isWeakness ? Math.Max(0, 60 - x.Count * 15) : Math.Min(100, x.Count * 20);
            var status = isWeakness
                ? (int)KnowledgeMastery.NeedImprove
                : score >= 80
                    ? (int)KnowledgeMastery.Mastered
                    : score >= 40
                        ? (int)KnowledgeMastery.Learning
                        : (int)KnowledgeMastery.NeedImprove;
            return new ReportKnowledge
            {
                TenantId = tenantId,
                ReportId = reportId,
                KnowledgeTagId = x.TagId,
                OccurrenceCount = x.Count,
                MasteryScore = score,
                Status = status,
                CreatedTime = now
            };
        }).ToArray();
    }

    private async Task<ReportComment[]> BuildCommentsAsync(long tenantId, long studentId, long reportId, DateTime start, DateTime end, DateTime now)
    {
        var latest = await _studyRecordRepo.AsQueryable()
            .Where(x => x.StudentId == studentId && x.TenantId == tenantId && x.IsDeleted == false &&
                        x.CreatedTime >= start && x.CreatedTime < end)
            .OrderByDescending(x => x.CreatedTime)
            .FirstAsync()
            ?? await _studyRecordRepo.AsQueryable()
                .Where(x => x.StudentId == studentId && x.TenantId == tenantId && x.IsDeleted == false)
                .OrderByDescending(x => x.CreatedTime)
                .FirstAsync();

        var author = await _studyRecordRepo.AsQueryable()
            .Where(x => x.StudentId == studentId && x.TenantId == tenantId && x.IsDeleted == false)
            .OrderByDescending(x => x.CreatedTime)
            .Select(x => x.TeacherId)
            .FirstAsync();

        var teacherUserId = author == 0
            ? 0
            : await _teacherRepo.AsQueryable()
                .Where(x => x.Id == author)
                .Select(x => x.UserId)
                .FirstAsync();

        return
        [
            new ReportComment
            {
                TenantId = tenantId,
                ReportId = reportId,
                AuthorUserId = teacherUserId,
                CommentType = (int)ReportCommentType.TeacherComment,
                Content = latest?.Performance ?? latest?.Summary ?? "本期学习表现良好。",
                CreatedTime = now
            },
            new ReportComment
            {
                TenantId = tenantId,
                ReportId = reportId,
                AuthorUserId = teacherUserId,
                CommentType = (int)ReportCommentType.Suggestion,
                Content = latest?.NextPlan ?? latest?.Weakness ?? "继续保持每周练习频率。",
                CreatedTime = now
            }
        ];
    }

    private static ReportMetric Metric(string code, string name, decimal value, string? unit) => new()
    {
        MetricCode = code,
        MetricName = name,
        MetricValue = value,
        Unit = unit
    };
}
