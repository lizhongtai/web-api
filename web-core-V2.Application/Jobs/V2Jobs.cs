using Hangfire;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SqlSugar;
using web_core_V2.Application.Export;
using web_core_V2.Application.Reports;
using web_core_V2.Core.Common.Extensions;
using web_core_V2.Core.Common.Logging;
using web_core_V2.Core.Domain.Entities;
using web_core_V2.Core.Domain.Enums;
using web_core_V2.Core.Infrastructure.Repositories;
using web_core_V2.Core.Infrastructure.Support;

namespace web_core_V2.Application.Jobs;

/// <summary>学生每日快照：每晚 02:00（doc 8.8）</summary>
[DisableConcurrentExecution(timeoutInSeconds: 300)]
public sealed class DailySnapshotJob(IServiceScopeFactory scopeFactory)
{
    public Task RunAsync() => JobScope.ExecuteAsync(scopeFactory, async scope =>
    {
        var sysTenantRepo = scope.ServiceProvider.GetRequiredService<IRepository<SysTenant>>();
        var generator = scope.ServiceProvider.GetRequiredService<ReportGenerationService>();

        var yesterday = DateTime.UtcNow.ToChinaTime().Date.AddDays(-1);
        foreach (var tenantId in await JobTenants.GetTenantIdsAsync(sysTenantRepo))
        {
            try
            {
                await generator.GenerateDailySnapshotsAsync(tenantId, yesterday);
            }
            catch (Exception ex)
            {
                JobConsole.Write("DailySnapshotJob", $"tenant={tenantId} error={ex.Message}");
            }
        }
    });
}

/// <summary>月度正式报告：每月 1 日 02:30（doc 8.8）</summary>
[DisableConcurrentExecution(timeoutInSeconds: 300)]
public sealed class MonthlyReportJob(IServiceScopeFactory scopeFactory)
{
    public Task RunAsync() => JobScope.ExecuteAsync(scopeFactory, async scope =>
    {
        var sysTenantRepo = scope.ServiceProvider.GetRequiredService<IRepository<SysTenant>>();
        var studentRepo = scope.ServiceProvider.GetRequiredService<IRepository<Student>>();
        var generator = scope.ServiceProvider.GetRequiredService<ReportGenerationService>();

        var lastMonth = DateTime.UtcNow.ToChinaTime().Date.AddMonths(-1);
        var from = new DateTime(lastMonth.Year, lastMonth.Month, 1);
        var to = from.AddMonths(1).AddDays(-1);

        foreach (var tenantId in await JobTenants.GetTenantIdsAsync(sysTenantRepo))
        {
            var students = await studentRepo.AsQueryable()
                .Where(x => x.TenantId == tenantId && x.IsDeleted == false && x.Status == (int)CommonStatus.Enabled)
                .Select(x => x.Id)
                .ToListAsync();

            foreach (var studentId in students)
            {
                try
                {
                    await generator.GenerateStudentReportAsync(
                        tenantId,
                        studentId,
                        (int)ReportPeriodType.Month,
                        from,
                        to);
                }
                catch (Exception ex)
                {
                    JobConsole.Write("MonthlyReportJob", $"student={studentId} error={ex.Message}");
                }
            }
        }
    });
}

/// <summary>报告刷新：每天 05:00，刷新当前月报告（doc 8.8）</summary>
[DisableConcurrentExecution(timeoutInSeconds: 300)]
public sealed class ReportRefreshJob(IServiceScopeFactory scopeFactory)
{
    public Task RunAsync() => JobScope.ExecuteAsync(scopeFactory, async scope =>
    {
        var sysTenantRepo = scope.ServiceProvider.GetRequiredService<IRepository<SysTenant>>();
        var studentRepo = scope.ServiceProvider.GetRequiredService<IRepository<Student>>();
        var generator = scope.ServiceProvider.GetRequiredService<ReportGenerationService>();

        foreach (var tenantId in await JobTenants.GetTenantIdsAsync(sysTenantRepo))
        {
            var students = await studentRepo.AsQueryable()
                .Where(x => x.TenantId == tenantId && x.IsDeleted == false && x.Status == (int)CommonStatus.Enabled)
                .Select(x => x.Id)
                .ToListAsync();

            foreach (var studentId in students)
            {
                try
                {
                    await generator.GenerateStudentReportAsync(tenantId, studentId, (int)ReportPeriodType.Month);
                }
                catch (Exception ex)
                {
                    JobConsole.Write("ReportRefreshJob", $"student={studentId} error={ex.Message}");
                }
            }
        }
    });
}

/// <summary>
/// Outbox 消费者：把业务事务中写入的事件推送到 SignalR（doc 11）
/// </summary>
[DisableConcurrentExecution(timeoutInSeconds: 300)]
public sealed class OutboxWorkerJob(IServiceScopeFactory scopeFactory)
{
    public Task RunAsync() => JobScope.ExecuteAsync(scopeFactory, async scope =>
    {
        var eventOutboxRepo = scope.ServiceProvider.GetRequiredService<IRepository<EventOutbox>>();
        var realtime = scope.ServiceProvider.GetRequiredService<IRealtimeNotificationService>();

        var events = await eventOutboxRepo.AsQueryable()
            .Where(x => x.Status == (int)OutboxStatus.Pending && x.RetryCount < 5)
            .OrderBy(x => x.CreatedTime)
            .Take(200)
            .ToListAsync();

        foreach (var item in events)
        {
            try
            {
                var evt = JsonSerializer.Deserialize<RealtimeEvent>(item.Payload ?? "{}") ?? new RealtimeEvent();
                await realtime.PublishAsync(evt);

                var processed = (int)OutboxStatus.Processed;
                var now = DateTime.UtcNow;

                await eventOutboxRepo.Updateable()
                    .SetColumns(x => x.Status == processed)
                    .SetColumns(x => x.ProcessedTime == now)
                    .Where(x => x.Id == item.Id)
                    .ExecuteCommandAsync();
            }
            catch (Exception ex)
            {
                await eventOutboxRepo.Updateable()
                    .SetColumns(x => x.RetryCount == x.RetryCount + 1)
                    .SetColumns(x => x.ErrorMessage == ex.Message)
                    .Where(x => x.Id == item.Id)
                    .ExecuteCommandAsync();
            }
        }
    });
}

/// <summary>导出任务消费者（doc 18）</summary>
[DisableConcurrentExecution(timeoutInSeconds: 300)]
public sealed class ExportWorkerJob(IServiceScopeFactory scopeFactory)
{
    public Task RunAsync() => JobScope.ExecuteAsync(scopeFactory, async scope =>
    {
        var exportTaskRepo = scope.ServiceProvider.GetRequiredService<IRepository<ExportTask>>();
        var export = scope.ServiceProvider.GetRequiredService<IExportAppService>();

        var tasks = await exportTaskRepo.AsQueryable()
            .Where(x => x.Status == (int)ExportStatus.Pending)
            .OrderBy(x => x.CreatedTime)
            .Take(20)
            .ToListAsync();

        foreach (var task in tasks)
        {
            await export.ProcessAsync(task.Id);
        }
    });
}

internal static class JobTenants
{
    public static async Task<List<long>> GetTenantIdsAsync(IRepository<SysTenant> sysTenantRepo)
        => await sysTenantRepo.AsQueryable()
            .Where(x => x.Status == (int)CommonStatus.Enabled && x.IsDeleted == false)
            .Select(x => x.Id)
            .ToListAsync();
}
