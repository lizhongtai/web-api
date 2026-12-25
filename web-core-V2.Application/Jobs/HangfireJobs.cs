using Hangfire;
using Microsoft.Extensions.DependencyInjection;
using SqlSugar;
using web_core_V2.Application.Schedules;
using web_core_V2.Core.Common.Logging;
using web_core_V2.Core.Domain.Constants;
using web_core_V2.Core.Domain.Entities;
using web_core_V2.Core.Domain.Enums;
using web_core_V2.Core.Infrastructure.Repositories;
using web_core_V2.Core.Infrastructure.Support;
using web_core_V2.Core.Infrastructure.WeChat;

namespace web_core_V2.Application.Jobs;

/// <summary>Hangfire 作业统一通过 Scope 解析 Scoped 服务（doc 32）</summary>
internal static class JobScope
{
    public static async Task ExecuteAsync(IServiceScopeFactory scopeFactory, Func<IServiceScope, Task> action)
    {
        using var scope = scopeFactory.CreateScope();
        await action(scope);
    }
}

/// <summary>周期排课生成任务：每天 02:00 生成未来 60 天课程（doc 32）</summary>
[DisableConcurrentExecution(timeoutInSeconds: 300)]
public sealed class GenerateScheduleJob(IServiceScopeFactory scopeFactory)
{
    public async Task RunAsync()
    {
        await JobScope.ExecuteAsync(scopeFactory, async scope =>
        {
            var sysTenantRepo = scope.ServiceProvider.GetRequiredService<IRepository<SysTenant>>();
            var generator = scope.ServiceProvider.GetRequiredService<ScheduleGenerationService>();

            var tenantIds = await sysTenantRepo.AsQueryable()
                .Where(x => x.Status == (int)CommonStatus.Enabled && x.IsDeleted == false)
                .Select(x => x.Id)
                .ToListAsync();

            foreach (var tenantId in tenantIds)
            {
                try
                {
                    await generator.GenerateAsync(tenantId, 60);
                }
                catch (Exception ex)
                {
                    JobConsole.Write("GenerateScheduleJob", $"tenant={tenantId} error={ex.Message}");
                }
            }
        });
    }
}

/// <summary>课程提醒任务：每 5 分钟扫描到期任务（doc 32）</summary>
[DisableConcurrentExecution(timeoutInSeconds: 300)]
public sealed class ScheduleReminderJob(IServiceScopeFactory scopeFactory)
{
    public Task RunAsync() => JobScope.ExecuteAsync(scopeFactory, async scope =>
    {
        var notificationTaskRepo = scope.ServiceProvider.GetRequiredService<IRepository<NotificationTask>>();
        var notificationSubscriptionRepo = scope.ServiceProvider.GetRequiredService<IRepository<NotificationSubscription>>();
        var sysUserRepo = scope.ServiceProvider.GetRequiredService<IRepository<SysUser>>();
        var scheduleRepo = scope.ServiceProvider.GetRequiredService<IRepository<Schedule>>();
        var courseRepo = scope.ServiceProvider.GetRequiredService<IRepository<Course>>();
        var weChat = scope.ServiceProvider.GetRequiredService<IWeChatService>();
        var writer = scope.ServiceProvider.GetRequiredService<IMessageWriter>();

        var now = DateTime.UtcNow;
        var tasks = await notificationTaskRepo.AsQueryable()
            .Where(x => x.Status == (int)NotificationStatus.Pending &&
                        x.TemplateCode != AppConstants.TemplateCode.AppUpdate &&
                        x.SendAt <= now &&
                        x.IsDeleted == false)
            .OrderBy(x => x.SendAt)
            .Take(200)
            .ToListAsync();

        foreach (var task in tasks)
        {
            await ProcessAsync(
                notificationTaskRepo,
                notificationSubscriptionRepo,
                sysUserRepo,
                scheduleRepo,
                courseRepo,
                weChat,
                writer,
                task,
                now);
        }
    });

    private static async Task ProcessAsync(
        IRepository<NotificationTask> notificationTaskRepo,
        IRepository<NotificationSubscription> notificationSubscriptionRepo,
        IRepository<SysUser> sysUserRepo,
        IRepository<Schedule> scheduleRepo,
        IRepository<Course> courseRepo,
        IWeChatService weChat,
        IMessageWriter writer,
        NotificationTask task,
        DateTime now)
    {
        // 未授权订阅消息时不发送微信，仅写站内信（doc 31 / doc 53.6）
        // 注：超时未结课提醒复用课前提醒订阅开关
        var subCode = task.TemplateCode == AppConstants.TemplateCode.ScheduleOvertime
            ? AppConstants.TemplateCode.ScheduleReminder
            : task.TemplateCode;

        var subscription = await notificationSubscriptionRepo.AsQueryable()
            .Where(x => x.UserId == task.UserId && x.TemplateCode == subCode &&
                        x.Status == (int)CommonStatus.Enabled && x.IsDeleted == false)
            .FirstAsync();

        var user = await sysUserRepo.AsQueryable()
            .Where(x => x.Id == task.UserId)
            .FirstAsync();

        var schedule = task.ScheduleId.HasValue
            ? await scheduleRepo.AsQueryable().Where(x => x.Id == task.ScheduleId!.Value).FirstAsync()
            : null;

        var courseName = schedule is not null
            ? await courseRepo.AsQueryable().Where(x => x.Id == schedule.CourseId).Select(x => x.CourseName).FirstAsync()
            : null;

        try
        {
            if (subscription is null)
            {
                JobConsole.Write("ScheduleReminderJob", $"[跳过微信] taskId={task.Id} userId={task.UserId} template={subCode} 原因=未开启订阅");
            }
            else if (string.IsNullOrWhiteSpace(user?.OpenId))
            {
                JobConsole.Write("ScheduleReminderJob", $"[跳过微信] taskId={task.Id} userId={task.UserId} template={subCode} 原因=未绑定OpenId");
            }
            else if (schedule is null)
            {
                JobConsole.Write("ScheduleReminderJob", $"[跳过微信] taskId={task.Id} userId={task.UserId} 原因=课次不存在");
            }
            else
            {
                var startCn = schedule.StartTime.AddHours(8);
                var endCn = schedule.EndTime.AddHours(8);
                var remark = task.TemplateCode == AppConstants.TemplateCode.ScheduleOvertime
                    ? "课程已超时未结束，请及时结课"
                    : "课程即将开始，请做好准备";

                var payload = new Dictionary<string, object>
                {
                    ["thing12"] = WeChatTemplateValue.Thing(courseName, "排课提醒"),
                    ["thing3"] = WeChatTemplateValue.Thing(schedule.Location, "待定教室"),
                    ["time19"] = WeChatTemplateValue.Time(startCn),
                    ["time20"] = WeChatTemplateValue.Time(endCn),
                    ["thing4"] = WeChatTemplateValue.Thing(remark)
                };

                var sendRes = await weChat.SendSubscribeMessageDetailedAsync(
                    user.OpenId,
                    task.TemplateCode,
                    payload,
                    page: $"pages/lesson-detail/lesson-detail?id={schedule.Id}");
                if (!sendRes.Success)
                {
                    JobConsole.Write("ScheduleReminderJob", $"[微信失败] taskId={task.Id} userId={task.UserId} errcode={sendRes.ErrorCode} msg={sendRes.ErrorMessage}");
                }
            }

            task.Status = (int)NotificationStatus.Sent;
            task.SentAt = now;
        }
        catch (Exception ex)
        {
            task.RetryCount += 1;
            task.ErrorMessage = ex.Message;
            task.Status = task.RetryCount >= 3 ? (int)NotificationStatus.Failed : (int)NotificationStatus.Pending;
        }

        task.UpdatedTime = now;
        await notificationTaskRepo.UpdateAsync(task);

        await writer.SendAsync(
            task.TenantId,
            task.UserId,
            task.TemplateCode == AppConstants.TemplateCode.HomeworkAssigned
                ? MessageType.Homework
                : MessageType.ScheduleChange,
            "上课提醒",
            BuildContent(task.TemplateCode, schedule),
            RelatedType.Schedule,
            task.ScheduleId);
    }

    private static string BuildContent(string templateCode, Schedule? schedule)
    {
        if (schedule is null)
        {
            return "您有一条新的课程提醒";
        }

        var startCn = schedule.StartTime.AddHours(8);
        var endCn = schedule.EndTime.AddHours(8);

        if (templateCode == AppConstants.TemplateCode.ScheduleOvertime)
        {
            return $"「课程」{startCn:MM-dd HH:mm}~{endCn:HH:mm} 已超时未结束，请及时结束上课";
        }

        return $"{startCn:yyyy-MM-dd HH:mm}~{endCn:HH:mm} 有课程安排";
    }
}

/// <summary>提醒失败补偿任务：每 10 分钟（doc 31.3）</summary>
[DisableConcurrentExecution(timeoutInSeconds: 300)]
public sealed class NotificationRetryJob(IServiceScopeFactory scopeFactory)
{
    public Task RunAsync() => JobScope.ExecuteAsync(scopeFactory, async scope =>
    {
        var notificationTaskRepo = scope.ServiceProvider.GetRequiredService<IRepository<NotificationTask>>();
        var pending = (int)NotificationStatus.Pending;

        await notificationTaskRepo.Updateable()
            .SetColumns(x => x.Status == pending)
            .SetColumns(x => x.RetryCount == x.RetryCount + 1)
            .Where(x => x.Status == (int)NotificationStatus.Failed &&
                        x.TemplateCode != AppConstants.TemplateCode.AppUpdate &&
                        x.RetryCount < 5 &&
                        x.SendAt >= DateTime.UtcNow.AddDays(-1))
            .ExecuteCommandAsync();
    });
}

/// <summary>作业截止扫描：超时未提交写入提醒（doc 32）</summary>
[DisableConcurrentExecution(timeoutInSeconds: 300)]
public sealed class HomeworkDeadlineJob(IServiceScopeFactory scopeFactory)
{
    public Task RunAsync() => JobScope.ExecuteAsync(scopeFactory, async scope =>
    {
        var homeworkStudentRepo = scope.ServiceProvider.GetRequiredService<IRepository<HomeworkStudent>>();
        var messageRepo = scope.ServiceProvider.GetRequiredService<IRepository<Message>>();
        var writer = scope.ServiceProvider.GetRequiredService<IMessageWriter>();

        var now = DateTime.UtcNow;
        var rows = await homeworkStudentRepo.AsQueryable()
            .InnerJoin<Homework>((hs, h) => hs.HomeworkId == h.Id)
            .Where((hs, h) => hs.Status == (int)HomeworkStudentStatus.Pending &&
                              hs.Deadline != null && hs.Deadline < now &&
                              hs.IsDeleted == false && h.IsDeleted == false)
            .Select((hs, h) => new { hs.Id, hs.TenantId, hs.StudentId, h.Title, hs.Deadline })
            .Take(200)
            .ToListAsync();

        if (rows.Count == 0)
        {
            return;
        }

        var rowIds = rows.Select(x => x.Id).Distinct().ToList();
        var alreadyNotifiedIds = await messageRepo.AsQueryable()
            .Where(m => m.RelatedType == (int)RelatedType.Homework &&
                        m.RelatedId != null && rowIds.Contains(m.RelatedId.Value) &&
                        m.Title == "作业已截止" &&
                        m.IsDeleted == false)
            .Select(m => m.RelatedId!.Value)
            .Distinct()
            .ToListAsync();
        var notifiedSet = alreadyNotifiedIds.ToHashSet();

        foreach (var row in rows)
        {
            if (notifiedSet.Contains(row.Id))
            {
                continue;
            }

            var deadlineCn = row.Deadline!.Value.AddHours(8);
            await writer.SendToStudentAsync(
                row.TenantId,
                row.StudentId,
                MessageType.Homework,
                "作业已截止",
                $"《{row.Title}》已于 {deadlineCn:yyyy-MM-dd HH:mm} 截止，请尽快找老师补交",
                RelatedType.Homework,
                row.Id);
        }
    });
}

/// <summary>课程状态扫描：仅统计超时未结课课次，严禁绕过考勤补齐与课时扣减直接置 Completed</summary>
[DisableConcurrentExecution(timeoutInSeconds: 300)]
public sealed class CourseStatisticsJob(IServiceScopeFactory scopeFactory)
{
    public Task RunAsync() => JobScope.ExecuteAsync(scopeFactory, async scope =>
    {
        var scheduleRepo = scope.ServiceProvider.GetRequiredService<IRepository<Schedule>>();
        var now = DateTime.UtcNow;

        // 仅统计已过结束时间仍未结课的有效排课，避免静默置 Completed 绕过 CompleteScheduleAsync 考勤与扣课时
        var overdueCount = await scheduleRepo.AsQueryable()
            .Where(x => x.Status == (int)ScheduleStatus.Scheduled &&
                        x.EndTime < now &&
                        x.IsDeleted == false)
            .CountAsync();

        _ = overdueCount;
    });
}

/// <summary>
/// 未完成作业提醒：每 2 小时（2026-09 需求二）。
/// 按学生聚合（一个学生一条汇总提醒，避免逐条作业轰炸），学生 + 其绑定父母各收一条。
/// </summary>
[DisableConcurrentExecution(timeoutInSeconds: 300)]
public sealed class HomeworkReminderJob(IServiceScopeFactory scopeFactory)
{
    public Task RunAsync() => JobScope.ExecuteAsync(scopeFactory, async scope =>
    {
        var homeworkStudentRepo = scope.ServiceProvider.GetRequiredService<IRepository<HomeworkStudent>>();
        var writer = scope.ServiceProvider.GetRequiredService<IMessageWriter>();
        var parentLookup = scope.ServiceProvider.GetRequiredService<ParentUserLookup>();

        var rows = await homeworkStudentRepo.AsQueryable()
            .InnerJoin<Homework>((hs, h) => hs.HomeworkId == h.Id)
            .Where((hs, h) => hs.Status == (int)HomeworkStudentStatus.Pending &&
                              hs.IsDeleted == false && h.IsDeleted == false &&
                              h.Status == (int)HomeworkStatus.Published)
            .Select((hs, h) => new { hs.TenantId, hs.StudentId, h.Title })
            .Take(2000)
            .ToListAsync();

        foreach (var group in rows.GroupBy(x => new { x.TenantId, x.StudentId }))
        {
            var titles = group.Select(x => x.Title).Distinct().ToList();
            var preview = string.Join("、", titles.Take(3)) + (titles.Count > 3 ? " 等" : string.Empty);

            await writer.SendToStudentAsync(
                group.Key.TenantId,
                group.Key.StudentId,
                MessageType.Homework,
                "作业提醒",
                $"还有 {titles.Count} 项作业未完成：{preview}",
                RelatedType.Homework,
                0);

            var parentUserIds = await parentLookup.GetParentUserIdsAsync(group.Key.StudentId);
            if (parentUserIds.Count > 0)
            {
                await writer.SendToManyAsync(
                    group.Key.TenantId,
                    parentUserIds,
                    MessageType.Homework,
                    "孩子作业提醒",
                    $"您的孩子还有 {titles.Count} 项作业未完成：{preview}",
                    RelatedType.Homework,
                    0);
            }
        }
    });
}

/// <summary>
/// 课程超时未结束提醒：每 10 分钟扫描一次。
///
/// 判定规则：状态为「进行中(InProgress)」且 <c>EndTime &lt; 当前时间</c> ——
/// 说明课程早已到点、老师却没有点「结束上课」，给对应老师发一条站内提醒。
///
/// 幂等：以 (MessageType.ScheduleOvertime, RelatedType.Schedule, RelatedId=课程Id)
/// 作为唯一键。发送前先查该课程是否已有同类提醒；已发过则跳过，
/// 因此任务重复执行（重试、重启、多实例）都不会重复打扰老师。
///
/// 容错：单条课程处理失败只记日志、不影响同轮其它课程；
/// 整轮异常由 Hangfire 记录并按策略重试，不会中断后续调度。
/// </summary>
[DisableConcurrentExecution(timeoutInSeconds: 300)]
public sealed class ScheduleOvertimeJob(IServiceScopeFactory scopeFactory)
{
    /// <summary>
    /// 同一节课的重复提醒间隔（分钟）。课程只要还没点「结束上课」就会一直提醒，
    /// 但按此间隔节流，避免每 10 分钟刷一条把老师的消息列表冲爆。
    /// 想改成"每轮都提醒"把它设为 0 即可。
    /// </summary>
    private const int RemindIntervalMinutes = 60;

    public Task RunAsync() => JobScope.ExecuteAsync(scopeFactory, async scope =>
    {
        var scheduleRepo = scope.ServiceProvider.GetRequiredService<IRepository<Schedule>>();
        var courseRepo = scope.ServiceProvider.GetRequiredService<IRepository<Course>>();
        var teacherRepo = scope.ServiceProvider.GetRequiredService<IRepository<Teacher>>();
        var messageRepo = scope.ServiceProvider.GetRequiredService<IRepository<Message>>();
        var notificationTaskRepo = scope.ServiceProvider.GetRequiredService<IRepository<NotificationTask>>();
        var writer = scope.ServiceProvider.GetRequiredService<IMessageWriter>();

        var now = DateTime.UtcNow;

        // ① 捞出「进行中 + 已过结束时间 + 未删除」的课程
        var overdue = await scheduleRepo.AsQueryable()
            .Where(x => x.IsDeleted == false
                        && x.Status == (int)ScheduleStatus.InProgress
                        && x.EndTime < now)
            .Select(x => new { x.Id, x.TenantId, x.TeacherId, x.CourseId, x.StartTime, x.EndTime })
            .ToListAsync();

        if (overdue.Count == 0)
        {
            return;
        }

        // ② 批量取课程名（避免 N+1）
        var courseIds = overdue.Select(x => x.CourseId).Distinct().ToList();
        var courseMap = (await courseRepo.AsQueryable()
                .Where(c => courseIds.Contains(c.Id))
                .Select(c => new { c.Id, c.CourseName })
                .ToListAsync())
            .ToDictionary(c => c.Id, c => c.CourseName);

        // ③ 批量取教师登录账号（Teacher.Id → Teacher.UserId）
        var teacherIds = overdue.Select(x => x.TeacherId).Distinct().ToList();
        var teacherMap = (await teacherRepo.AsQueryable()
                .Where(t => teacherIds.Contains(t.Id) && t.IsDeleted == false)
                .Select(t => new { t.Id, t.UserId })
                .ToListAsync())
            .ToDictionary(t => t.Id, t => t.UserId);

        var sent = 0;
        var skipped = 0;
        var failed = 0;

        foreach (var s in overdue)
        {
            try
            {
                if (!teacherMap.TryGetValue(s.TeacherId, out var userId) || userId <= 0)
                {
                    JobConsole.Write("ScheduleOvertimeJob", $"schedule={s.Id} 跳过：teacher={s.TeacherId} 无对应账号");
                    skipped++;
                    continue;
                }

                // ④ 节流闸门：不再「终身只发一次」，而是「没结束就一直提醒」——
                // 仅当距上次提醒已超过 RemindIntervalMinutes 时才再发一条，
                // 这样课程一直不结束会持续催，但不会每 10 分钟刷屏。
                if (RemindIntervalMinutes > 0)
                {
                    var lastAt = await messageRepo.AsQueryable()
                        .Where(m => m.Type == (int)MessageType.ScheduleOvertime
                                    && m.RelatedType == (int)RelatedType.Schedule
                                    && m.RelatedId == s.Id)
                        .OrderBy(m => m.CreatedTime, OrderByType.Desc)
                        .Select(m => m.CreatedTime)
                        .FirstAsync();

                    if (lastAt != default && (now - lastAt).TotalMinutes < RemindIntervalMinutes)
                    {
                        skipped++;
                        continue;
                    }
                }

                var courseName = courseMap.TryGetValue(s.CourseId, out var cn) && !string.IsNullOrWhiteSpace(cn)
                    ? cn
                    : "课程";
                var timeRange = $"{s.StartTime.ToLocalTime():MM-dd HH:mm}~{s.EndTime.ToLocalTime():HH:mm}";

                // 站内信 + 微信订阅消息双通道：有订阅授权时由 ScheduleReminderJob 在 5 分钟内推送，
                // 未授权则只留站内信（与全站通知策略一致）
                await notificationTaskRepo.InsertAsync(NotificationTaskHelper.Build(
                    s.TenantId,
                    userId,
                    AppConstants.TemplateCode.ScheduleOvertime,
                    now,
                    s.Id));

                await writer.SendAsync(
                    s.TenantId,
                    userId,
                    MessageType.ScheduleOvertime,
                    "课程已超时，请结束上课",
                    $"「{courseName}」{timeRange} 的课程已过结束时间，系统检测到仍未点击「结束上课」。"
                    + "请尽快在课次详情中结束本节课，未签到学员将按缺勤处理。",
                    RelatedType.Schedule,
                    s.Id);

                sent++;
            }
            catch (Exception ex)
            {
                // 单条失败不阻断整轮；下一轮会重新尝试（幂等键保证不会重复发）
                failed++;
                JobConsole.Write("ScheduleOvertimeJob", $"schedule={s.Id} 处理失败：{ex.Message}");
            }
        }

        JobConsole.Write("ScheduleOvertimeJob",
            $"扫描 {overdue.Count} 节超时课程：新发 {sent}，已提醒跳过 {skipped}，失败 {failed}");
    });
}
