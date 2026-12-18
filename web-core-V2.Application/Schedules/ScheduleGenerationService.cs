using SqlSugar;
using web_core_V2.Core.Infrastructure.Support;
using web_core_V2.Core.Common.Extensions;
using web_core_V2.Core.Domain.Constants;
using web_core_V2.Core.Domain.Entities;
using web_core_V2.Core.Domain.Enums;

namespace web_core_V2.Application.Schedules;

/// <summary>
/// 周期规则 → 课程实例生成器（doc 11）
/// 不依赖登录上下文，既可以被 Service 调用，也可以被 Hangfire Job 按租户调用。
/// </summary>
public sealed class ScheduleGenerationService(
    ILogger<ScheduleGenerationService> logger,
    IRepository<CourseStudent> courseStudentRepo,
    IRepository<NotificationTask> notificationTaskRepo,
    IRepository<ParentStudent> parentStudentRepo,
    IRepository<Schedule> scheduleRepo,
    IRepository<ScheduleRule> scheduleRuleRepo,
    IRepository<ScheduleStudent> scheduleStudentRepo,
    IRepository<Teacher> teacherRepo) : IScoped
{
    private readonly IRepository<CourseStudent> _courseStudentRepo = courseStudentRepo;
    private readonly IRepository<NotificationTask> _notificationTaskRepo = notificationTaskRepo;
    private readonly IRepository<ParentStudent> _parentStudentRepo = parentStudentRepo;
    private readonly IRepository<Schedule> _scheduleRepo = scheduleRepo;
    private readonly IRepository<ScheduleRule> _scheduleRuleRepo = scheduleRuleRepo;
    private readonly IRepository<ScheduleStudent> _scheduleStudentRepo = scheduleStudentRepo;
    private readonly IRepository<Teacher> _teacherRepo = teacherRepo;


    private static int _scheduleNoSeq;

    public async Task<int> GenerateAsync(long tenantId, int days = 60, long operatorId = 0)
    {
        // 统一使用 Unspecified 的中国时区日期，避免 DateTimeKind.Utc 导致后续 ToUtc() 跳过 -8h 转换
        var today = DateTime.SpecifyKind(DateTime.UtcNow.AddHours(8).Date, DateTimeKind.Unspecified);
        var horizon = today.AddDays(days);
        var now = DateTime.UtcNow;

        var rules = await _scheduleRuleRepo.AsQueryable()
            .Where(x => x.TenantId == tenantId && x.IsDeleted == false &&
                        x.Status == (int)CommonStatus.Enabled)
            .ToListAsync();

        var generated = 0;

        foreach (var rule in rules)
        {
            if (rule.RepeatType == (int)RepeatType.Weekly && rule.Weekdays.Count == 0)
            {
                continue;
            }

            var ruleStartDate = DateTime.SpecifyKind(rule.StartDate.Date, DateTimeKind.Unspecified);
            var ruleEndDate = DateTime.SpecifyKind(rule.EndDate.Date, DateTimeKind.Unspecified);
            if (ruleEndDate < today)
            {
                continue;
            }
            var from = ruleStartDate < today ? today : ruleStartDate;
            var to = ruleEndDate > horizon ? horizon : ruleEndDate;
            var startTime = TimeSpan.Parse(rule.StartTime);
            var endTime = TimeSpan.Parse(rule.EndTime);

            for (var date = from; date <= to; date = date.AddDays(1))
            {
                if (rule.RepeatType == (int)RepeatType.Weekly && !rule.Weekdays.Contains((int)date.DayOfWeek))
                {
                    continue;
                }

                if (rule.RepeatType == (int)RepeatType.Monthly && date.Day != ruleStartDate.Day)
                {
                    continue;
                }

                var start = DateTime.SpecifyKind(date + startTime, DateTimeKind.Unspecified).ToUtc();
                var end = DateTime.SpecifyKind(date + endTime, DateTimeKind.Unspecified).ToUtc();

                if (end <= now)
                {
                    continue;
                }

                if (await HasConflictAsync(tenantId, rule.TeacherId, start, end))
                {
                    continue;
                }

                var duplicated = await _scheduleRepo.AsQueryable()
                    .AnyAsync(x => x.TenantId == tenantId && x.RuleId == rule.Id &&
                                   x.TeacherId == rule.TeacherId && x.StartTime == start && x.IsDeleted == false);

                if (duplicated)
                {
                    continue;
                }

                var schedule = new Schedule
                {
                    TenantId = tenantId,
                    TeacherId = rule.TeacherId,
                    CourseId = rule.CourseId,
                    RuleId = rule.Id,
                    ScheduleNo = GenerateScheduleNo(),
                    StartTime = start,
                    EndTime = end,
                    Location = rule.Location,
                    Status = (int)ScheduleStatus.Scheduled,
                    SourceType = (int)ScheduleSourceType.Rule,
                    Remark = rule.Remark,
                    CreatedTime = now,
                    CreatedUserId = operatorId > 0 ? operatorId : rule.CreatedUserId
                };

                try
                {
                    schedule.Id = await _scheduleRepo.Insertable(schedule).ExecuteReturnBigIdentityAsync();
                    await SyncStudentsByCourseAsync(tenantId, schedule, rule.CourseId, operatorId);
                    await CreateReminderTasksAsync(schedule, now);
                    generated++;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "周期排课生成跳过 date={Date} ruleId={RuleId}", date, rule.Id);
                }
            }
        }

        return generated;
    }

    private async Task<bool> HasConflictAsync(long tenantId, long teacherId, DateTime start, DateTime end)
        => await _scheduleRepo.AsQueryable()
            .Where(x => x.TenantId == tenantId)
            .Where(x => x.TeacherId == teacherId)
            .Where(x => ScheduleConflictStatuses.Value.Contains(x.Status))
            .Where(x => x.IsDeleted == false)
            .Where(x => x.StartTime < end && x.EndTime > start)
            .AnyAsync();

    private async Task SyncStudentsByCourseAsync(long tenantId, Schedule schedule, long courseId, long operatorId)
    {
        var studentIds = await _courseStudentRepo.AsQueryable()
            .Where(x => x.CourseId == courseId && x.TenantId == tenantId && x.IsDeleted == false &&
                        x.Status == (int)CommonStatus.Enabled)
            .Select(x => x.StudentId)
            .ToListAsync();

        if (studentIds.Count == 0)
        {
            return;
        }

        var rows = studentIds.Distinct().Select(studentId => new ScheduleStudent
        {
            TenantId = tenantId,
            ScheduleId = schedule.Id,
            StudentId = studentId,
            Status = (int)ScheduleStudentStatus.Normal,
            CreatedTime = DateTime.UtcNow,
            CreatedUserId = operatorId > 0 ? operatorId : null
        }).ToArray();

        await _scheduleStudentRepo.Insertable(rows).ExecuteCommandAsync();
    }

    private async Task CreateReminderTasksAsync(Schedule schedule, DateTime now)
    {
        var studentRows = await _scheduleStudentRepo.AsQueryable()
            .InnerJoin<Student>((ss, s) => ss.StudentId == s.Id)
            .Where((ss, s) => ss.ScheduleId == schedule.Id && ss.TenantId == schedule.TenantId && ss.IsDeleted == false)
            .Select((ss, s) => new { ss.StudentId, s.UserId })
            .ToListAsync();

        var targetUserIds = studentRows
            .Where(x => x.UserId.HasValue && x.UserId.Value > 0)
            .Select(x => x.UserId!.Value)
            .ToList();

        // 授课老师
        var teacherUserId = await _teacherRepo.AsQueryable()
            .Where(x => x.Id == schedule.TeacherId && x.TenantId == schedule.TenantId)
            .Select(x => x.UserId)
            .FirstAsync();
        if (teacherUserId > 0)
        {
            targetUserIds.Add(teacherUserId);
        }

        // 绑定家长
        var studentIds = studentRows.Select(x => x.StudentId).Where(x => x > 0).Distinct().ToList();
        if (studentIds.Count > 0)
        {
            var parentUserIds = await _parentStudentRepo.AsQueryable()
                .InnerJoin<Parent>((ps, p) => ps.ParentId == p.Id)
                .Where((ps, p) =>
                    studentIds.Contains(ps.StudentId) &&
                    ps.TenantId == schedule.TenantId &&
                    ps.IsDeleted == false &&
                    ps.Status == (int)CommonStatus.Enabled &&
                    p.TenantId == schedule.TenantId &&
                    p.IsDeleted == false &&
                    p.UserId > 0)
                .Select((ps, p) => p.UserId)
                .Distinct()
                .ToListAsync();
            targetUserIds.AddRange(parentUserIds);
        }

        var tasks = NotificationTaskHelper.BuildScheduleTasks(schedule, targetUserIds.Distinct(), now);

        if (tasks.Count > 0)
        {
            await _notificationTaskRepo.Insertable(tasks).ExecuteCommandAsync();
        }
    }

    internal static string GenerateScheduleNo()
    {
        var seq = Math.Abs(Interlocked.Increment(ref _scheduleNoSeq) % 1000);
        return $"SCH{DateTime.UtcNow:yyyyMMddHHmmssfff}{seq:D3}";
    }
}
