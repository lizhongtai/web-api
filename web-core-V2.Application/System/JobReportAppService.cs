using Microsoft.Extensions.Configuration;
using web_core_V2.Core.Common.Attributes;
using System.Text.Json;
using System.Text.RegularExpressions;
using Hangfire;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SqlSugar;
using web_core_V2.Application.System.Dto;
using web_core_V2.Core.Common.Exceptions;
using web_core_V2.Core.Domain.Constants;

namespace web_core_V2.Application.System;

/// <summary>定时任务执行报表服务（任务中心：仅管理员可查看和手动触发）</summary>
[ApiDescriptionSettings("Default")]
[Authorize]
[RequireMenu("system.jobs")]
public sealed partial class JobReportAppService : IJobReportAppService, IDynamicApiController, IScoped
{
    private readonly ISqlSugarClient _sqlSugarClient;
    private readonly IServiceProvider _serviceProvider;

    public JobReportAppService(ISqlSugarClient sqlSugarClient, IServiceProvider serviceProvider)
    {
        _sqlSugarClient = sqlSugarClient;
        _serviceProvider = serviceProvider;
    }

    private static readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        ["teacherhub-generate-schedule"] = "周期排课生成",
        ["teacherhub-schedule-reminder"] = "课程提醒推送",
        ["teacherhub-notification-retry"] = "通知失败重试",
        ["teacherhub-schedule-overtime"] = "课程超时未结束提醒",
        ["teacherhub-homework-deadline"] = "作业截止处理",
        ["teacherhub-homework-reminder"] = "作业未完成提醒",
        ["teacherhub-course-statistics"] = "课程统计汇总",
        ["teacherhub-daily-snapshot"] = "学生每日快照",
        ["teacherhub-monthly-report"] = "月度报告生成",
        ["teacherhub-report-refresh"] = "报告缓存刷新",
        ["teacherhub-outbox-worker"] = "事件 Outbox 消费",
        ["teacherhub-export-worker"] = "异步导出消费"
    };

    [Route("/api/admin/jobs/report")]
    [HttpGet]
    public async Task<JobReportDto> GetReportAsync()
    {
        var dto = new JobReportDto
        {
            ServerTime = DateTime.UtcNow.ToChinaTime().ToString("yyyy-MM-dd HH:mm:ss")
        };

        try
        {
            await LoadStatsAsync(dto);
            await LoadRecurringAsync(dto);
            // 若已开启 Hangfire 但周期任务表为空（如清库重启后），自动补注册全部 12 个周期任务并重查一次
            if (dto.Recurring.Count == 0 && App.Configuration.GetValue<bool>("Hangfire:Enabled"))
            {
                var manager = _serviceProvider.GetService(typeof(IRecurringJobManager)) as IRecurringJobManager;
                if (manager is not null)
                {
                    var opt = new RecurringJobOptions { TimeZone = DateTimeExtensions.ChinaTimeZone };
                    manager.AddOrUpdate<web_core_V2.Application.Jobs.GenerateScheduleJob>("teacherhub-generate-schedule", x => x.RunAsync(), Cron.Daily(2), opt);
                    manager.AddOrUpdate<web_core_V2.Application.Jobs.ScheduleReminderJob>("teacherhub-schedule-reminder", x => x.RunAsync(), "*/5 * * * *", opt);
                    manager.AddOrUpdate<web_core_V2.Application.Jobs.NotificationRetryJob>("teacherhub-notification-retry", x => x.RunAsync(), "*/10 * * * *", opt);
                    manager.AddOrUpdate<web_core_V2.Application.Jobs.ScheduleOvertimeJob>("teacherhub-schedule-overtime", x => x.RunAsync(), "*/10 * * * *", opt);
                    manager.AddOrUpdate<web_core_V2.Application.Jobs.HomeworkDeadlineJob>("teacherhub-homework-deadline", x => x.RunAsync(), Cron.Hourly(), opt);
                    manager.AddOrUpdate<web_core_V2.Application.Jobs.HomeworkReminderJob>("teacherhub-homework-reminder", x => x.RunAsync(), "0 */2 * * *", opt);
                    manager.AddOrUpdate<web_core_V2.Application.Jobs.CourseStatisticsJob>("teacherhub-course-statistics", x => x.RunAsync(), Cron.Daily(3), opt);
                    manager.AddOrUpdate<web_core_V2.Application.Jobs.DailySnapshotJob>("teacherhub-daily-snapshot", x => x.RunAsync(), Cron.Daily(2, 10), opt);
                    manager.AddOrUpdate<web_core_V2.Application.Jobs.MonthlyReportJob>("teacherhub-monthly-report", x => x.RunAsync(), "30 2 1 * *", opt);
                    manager.AddOrUpdate<web_core_V2.Application.Jobs.ReportRefreshJob>("teacherhub-report-refresh", x => x.RunAsync(), Cron.Daily(5), opt);
                    manager.AddOrUpdate<web_core_V2.Application.Jobs.OutboxWorkerJob>("teacherhub-outbox-worker", x => x.RunAsync(), "* * * * *", opt);
                    manager.AddOrUpdate<web_core_V2.Application.Jobs.ExportWorkerJob>("teacherhub-export-worker", x => x.RunAsync(), "*/2 * * * *", opt);
                    await LoadRecurringAsync(dto);
                }
            }
            await LoadRecentAsync(dto);
        }
        catch (Exception ex)
        {
            dto.Enabled = false;
            dto.Error = ex.Message;
        }

        return dto;
    }

    /// <summary>立即触发一次周期任务（白名单校验）</summary>
    [Route("/api/admin/jobs/recurring/{id}/trigger")]
    [HttpPost]
    public object TriggerJob(string id)
    {
        Trigger(id);
        return new { id, triggered = true };
    }

    [NonAction]
    public void Trigger(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || !Names.ContainsKey(id))
        {
            throw BusinessException.Param("未知的周期任务 ID");
        }

        var manager = _serviceProvider.GetService(typeof(IRecurringJobManager)) as IRecurringJobManager;
        if (manager is not null)
        {
            manager.Trigger(id);
            return;
        }
        Hangfire.RecurringJob.TriggerJob(id);
    }

    private async Task LoadStatsAsync(JobReportDto dto)
    {
        var states = await _sqlSugarClient.Ado.SqlQueryAsync<KeyCount>(
            "SELECT LOWER(statename) AS \"Key\", COUNT(*) AS \"Cnt\" FROM hangfire.job " +
            "WHERE statename IN ('Processing','Enqueued','Scheduled','Succeeded','Failed') GROUP BY LOWER(statename)");

        long Get(string key) => states.FirstOrDefault(x => x.Key == key)?.Cnt ?? 0;

        long aggSucceeded = 0, aggFailed = 0;
        try
        {
            var agg = await _sqlSugarClient.Ado.SqlQueryAsync<KeyValueRow>(
                """
                SELECT key AS "Key", SUM(value)::bigint AS "Value"
                FROM (
                    SELECT key, value FROM hangfire.aggregatedcounter WHERE key IN ('stats:succeeded','stats:failed')
                    UNION ALL
                    SELECT key, value FROM hangfire.counter WHERE key IN ('stats:succeeded','stats:failed')
                ) c
                GROUP BY key
                """);
            aggSucceeded = agg.FirstOrDefault(x => x.Key == "stats:succeeded")?.Value ?? 0;
            aggFailed = agg.FirstOrDefault(x => x.Key == "stats:failed")?.Value ?? 0;
        }
        catch
        {
            aggSucceeded = Get("succeeded");
            aggFailed = Get("failed");
        }

        try
        {
            var servers = await _sqlSugarClient.Ado.SqlQueryAsync<string>(
                "SELECT id FROM hangfire.server WHERE lastheartbeat > NOW() - INTERVAL '5 minutes' ORDER BY lastheartbeat DESC");
            dto.ServerNames = servers ?? [];
            dto.ActiveServers = dto.ServerNames.Count;
        }
        catch
        {
            dto.ActiveServers = 0;
            dto.ServerNames = [];
        }

        dto.Stats = new JobStatsDto
        {
            Succeeded = Math.Max(aggSucceeded, Get("succeeded")),
            Failed = Math.Max(aggFailed, Get("failed")),
            Processing = Get("processing"),
            Enqueued = Get("enqueued") + Get("scheduled")
        };
    }

    private async Task LoadRecurringAsync(JobReportDto dto)
    {
        var rows = await _sqlSugarClient.Ado.SqlQueryAsync<HashRow>(
            "SELECT key AS \"Key\", field AS \"Field\", value AS \"Value\" FROM hangfire.hash WHERE key LIKE 'recurring-job:%'");

        var tempRows = new List<RecurringJobRow>();
        var lastJobIds = new List<long>();

        foreach (var group in rows.GroupBy(x => x.Key))
        {
            var id = group.Key.Replace("recurring-job:", "");
            var map = group
                .Where(x => !string.IsNullOrEmpty(x.Field))
                .GroupBy(x => x.Field!)
                .ToDictionary(g => g.Key, g => g.First().Value ?? "");

            map.TryGetValue("Cron", out var cron);
            map.TryGetValue("LastExecution", out var lastExec);
            map.TryGetValue("NextExecution", out var nextExec);
            map.TryGetValue("LastJobId", out var lastJobId);

            if (long.TryParse(lastJobId, out var parsedJobId))
            {
                lastJobIds.Add(parsedJobId);
            }

            tempRows.Add(new RecurringJobRow
            {
                Id = id,
                Name = Names.TryGetValue(id, out var n) ? n : id,
                Cron = cron ?? "",
                CronText = Describe(cron),
                LastExecution = ParseTime(lastExec),
                NextExecution = ParseTime(nextExec),
                LastJobId = string.IsNullOrWhiteSpace(lastJobId) ? null : lastJobId,
                LastState = "never"
            });
        }

        // 批量查询所有周期任务最后一次运行状态，消除 N+1 查询
        if (lastJobIds.Count > 0)
        {
            var inClause = string.Join(",", lastJobIds.Distinct());
            var stateRows = await _sqlSugarClient.Ado.SqlQueryAsync<JobLastStateRow>(
                $"SELECT DISTINCT ON (jobid) jobid AS \"JobId\", name AS \"Name\" " +
                $"FROM hangfire.state WHERE jobid IN ({inClause}) ORDER BY jobid, createdat DESC");

            var stateMap = stateRows.ToDictionary(x => x.JobId, x => x.Name ?? "unknown");
            foreach (var item in tempRows)
            {
                if (long.TryParse(item.LastJobId, out var jid) && stateMap.TryGetValue(jid, out var state))
                {
                    item.LastState = state;
                }
            }
        }

        dto.Recurring = tempRows.OrderBy(x => x.Name, StringComparer.Ordinal).ToList();
    }

    private async Task LoadRecentAsync(JobReportDto dto)
    {
        var rows = await _sqlSugarClient.Ado.SqlQueryAsync<StateRow>(
            """
            SELECT t.jobid::text AS "JobId", t.name AS "Name", t.createdat AS "CreatedAt",
                   t.invocationdata AS "InvocationData", t.reason AS "Reason"
            FROM (
                SELECT s.jobid, s.name, s.createdat, j.invocationdata, s.reason,
                       ROW_NUMBER() OVER (PARTITION BY s.jobid ORDER BY s.createdat DESC) AS rn
                FROM hangfire.state s
                INNER JOIN hangfire.job j ON j.id = s.jobid
                WHERE s.name IN ('Processing','Enqueued','Succeeded','Failed')
            ) t
            WHERE t.rn = 1
            ORDER BY t.createdat DESC
            LIMIT 20
            """);

        dto.Recent = rows.Select(x => new JobRunRow
        {
            JobId = x.JobId ?? "",
            Name = JobNameFromInvocation(x.InvocationData),
            State = (x.Name ?? "").ToLowerInvariant() switch
            {
                "succeeded" => "success",
                "processing" => "processing",
                "enqueued" => "enqueued",
                _ => "failed"
            },
            At = x.CreatedAt,
            Error = (x.Name ?? "").Equals("Failed", StringComparison.OrdinalIgnoreCase) ? Trim(x.Reason, 120) : null
        }).ToList();
    }

    private static DateTime? ParseTime(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        if (long.TryParse(raw, out var ms) && ms > 1000000000000)
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime.ToChinaTime();
        }

        return DateTime.TryParse(
            raw,
            global::System.Globalization.CultureInfo.InvariantCulture,
            global::System.Globalization.DateTimeStyles.AdjustToUniversal | global::System.Globalization.DateTimeStyles.AssumeUniversal,
            out var dt)
            ? DateTime.SpecifyKind(dt, DateTimeKind.Utc).ToChinaTime()
            : null;
    }

    private static readonly Dictionary<string, string> ClassNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["GenerateScheduleJob"] = "周期排课生成",
        ["ScheduleReminderJob"] = "课程提醒推送",
        ["NotificationRetryJob"] = "通知失败重试",
        ["ScheduleOvertimeJob"] = "课程超时未结束提醒",
        ["HomeworkDeadlineJob"] = "作业截止处理",
        ["HomeworkReminderJob"] = "作业未完成提醒",
        ["CourseStatisticsJob"] = "课程统计汇总",
        ["DailySnapshotJob"] = "学生每日快照",
        ["MonthlyReportJob"] = "月度报告生成",
        ["ReportRefreshJob"] = "报告缓存刷新",
        ["OutboxWorkerJob"] = "事件 Outbox 消费",
        ["ExportWorkerJob"] = "异步导出消费"
    };

    private static string JobNameFromInvocation(string? invocationData)
    {
        if (string.IsNullOrWhiteSpace(invocationData))
        {
            return "未知任务";
        }

        string? typeRaw = null;
        try
        {
            using var doc = JsonDocument.Parse(invocationData);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Name.Equals("Type", StringComparison.OrdinalIgnoreCase) ||
                        prop.Name.Equals("t", StringComparison.OrdinalIgnoreCase))
                    {
                        typeRaw = prop.Value.GetString();
                        break;
                    }
                }
            }
        }
        catch
        {
            // 非标准 JSON 时回退到正则提取
        }

        if (string.IsNullOrWhiteSpace(typeRaw))
        {
            var m = TypeRegex().Match(invocationData);
            if (m.Success)
            {
                typeRaw = m.Groups[1].Value;
            }
        }

        if (string.IsNullOrWhiteSpace(typeRaw))
        {
            return "未知任务";
        }

        var full = typeRaw.Split(',')[0].Trim();
        var cls = full.Split('.').LastOrDefault() ?? full;
        return ClassNames.TryGetValue(cls, out var zh) ? zh : cls;
    }

    private static string Trim(string? s, int len)
        => string.IsNullOrEmpty(s) ? "" : (s.Length <= len ? s : s[..len] + "…");

    private static string Describe(string? cron)
    {
        var c = (cron ?? "").Trim();
        return c switch
        {
            "* * * * *" => "每分钟",
            "*/2 * * * *" => "每 2 分钟",
            "*/5 * * * *" => "每 5 分钟",
            "*/10 * * * *" => "每 10 分钟",
            "0 * * * *" => "每小时",
            "0 */2 * * *" => "每 2 小时",
            "0 2 * * *" => "每天 02:00",
            "0 3 * * *" => "每天 03:00",
            "0 5 * * *" => "每天 05:00",
            "10 2 * * *" => "每天 02:10",
            "30 2 1 * *" => "每月 1 日 02:30",
            _ => c
        };
    }

    [GeneratedRegex("\\\\?\"(?:Type|type|t)\\\\?\"\\s*:\\s*\\\\?\"([^\"\\\\]+)")]
    private static partial Regex TypeRegex();

    private sealed class HashRow
    {
        public string Key { get; set; } = "";
        public string? Field { get; set; }
        public string? Value { get; set; }
    }

    private sealed class KeyCount
    {
        public string Key { get; set; } = "";
        public long Cnt { get; set; }
    }

    private sealed class KeyValueRow
    {
        public string Key { get; set; } = "";
        public long Value { get; set; }
    }

    private sealed class StateRow
    {
        public string? JobId { get; set; }
        public string? Name { get; set; }
        public DateTime? CreatedAt { get; set; }
        public string? InvocationData { get; set; }
        public string? Reason { get; set; }
    }

    private sealed class JobLastStateRow
    {
        public long JobId { get; set; }
        public string? Name { get; set; }
    }
}
