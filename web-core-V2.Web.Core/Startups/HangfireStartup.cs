using Furion;
using Hangfire;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;
using web_core_V2.Application.Jobs;
using web_core_V2.Core.Common.Extensions;

namespace web_core_V2.Web.Core.Startups;

/// <summary>
/// Hangfire 周期任务模块启动配置（在 ApplicationStarted 阶段通过 DI IRecurringJobManager 可靠注册，
/// 避免与 DbInitializer / JobStorage 初始化竞态导致定时任务列表为空）
/// </summary>
[AppStartup(800)]
public sealed class HangfireStartup : AppStartup
{
    public void ConfigureServices(IServiceCollection services, IConfiguration configuration)
    {
        if (!configuration.GetValue<bool>("Hangfire:Enabled"))
        {
            return;
        }

        services.AddTransient<GenerateScheduleJob>();
        services.AddTransient<ScheduleReminderJob>();
        services.AddTransient<NotificationRetryJob>();
        services.AddTransient<ScheduleOvertimeJob>();
        services.AddTransient<HomeworkDeadlineJob>();
        services.AddTransient<HomeworkReminderJob>();
        services.AddTransient<CourseStatisticsJob>();
        services.AddTransient<DailySnapshotJob>();
        services.AddTransient<MonthlyReportJob>();
        services.AddTransient<ReportRefreshJob>();
        services.AddTransient<OutboxWorkerJob>();
        services.AddTransient<ExportWorkerJob>();
    }

    public void Configure(IApplicationBuilder app, IWebHostEnvironment env)
    {
        if (!App.Configuration.GetValue<bool>("Hangfire:Enabled"))
        {
            return;
        }

        var lifetime = app.ApplicationServices.GetRequiredService<IHostApplicationLifetime>();
        lifetime.ApplicationStarted.Register(() =>
        {
            try
            {
                using var scope = app.ApplicationServices.CreateScope();
                var manager = scope.ServiceProvider.GetRequiredService<IRecurringJobManager>();
                RegisterAllRecurringJobs(manager);
                // 首次启动即刻触发一次轻量 Outbox 任务预热调度器，避免任务中心显示全空
                manager.Trigger("teacherhub-outbox-worker");
                Log.Information("[Hangfire] 已成功注册全部 12 个周期定时任务并完成首次调度预热（时区：{Tz}）", DateTimeExtensions.ChinaTimeZone.Id);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "[Hangfire] 注册周期定时任务失败，请检查 PostgreSQL 中 hangfire 表结构");
            }
        });
    }

    public static void RegisterAllRecurringJobs(IRecurringJobManager manager)
    {
        var jobOptions = new RecurringJobOptions
        {
            TimeZone = DateTimeExtensions.ChinaTimeZone
        };

        manager.AddOrUpdate<GenerateScheduleJob>("teacherhub-generate-schedule", x => x.RunAsync(), Cron.Daily(2), jobOptions);
        manager.AddOrUpdate<ScheduleReminderJob>("teacherhub-schedule-reminder", x => x.RunAsync(), "*/5 * * * *", jobOptions);
        manager.AddOrUpdate<NotificationRetryJob>("teacherhub-notification-retry", x => x.RunAsync(), "*/10 * * * *", jobOptions);
        manager.AddOrUpdate<ScheduleOvertimeJob>("teacherhub-schedule-overtime", x => x.RunAsync(), "*/10 * * * *", jobOptions);
        manager.AddOrUpdate<HomeworkDeadlineJob>("teacherhub-homework-deadline", x => x.RunAsync(), Cron.Hourly(), jobOptions);
        manager.AddOrUpdate<HomeworkReminderJob>("teacherhub-homework-reminder", x => x.RunAsync(), "0 */2 * * *", jobOptions);
        manager.AddOrUpdate<CourseStatisticsJob>("teacherhub-course-statistics", x => x.RunAsync(), Cron.Daily(3), jobOptions);
        manager.AddOrUpdate<DailySnapshotJob>("teacherhub-daily-snapshot", x => x.RunAsync(), Cron.Daily(2, 10), jobOptions);
        manager.AddOrUpdate<MonthlyReportJob>("teacherhub-monthly-report", x => x.RunAsync(), "30 2 1 * *", jobOptions);
        manager.AddOrUpdate<ReportRefreshJob>("teacherhub-report-refresh", x => x.RunAsync(), Cron.Daily(5), jobOptions);
        manager.AddOrUpdate<OutboxWorkerJob>("teacherhub-outbox-worker", x => x.RunAsync(), "* * * * *", jobOptions);
        manager.AddOrUpdate<ExportWorkerJob>("teacherhub-export-worker", x => x.RunAsync(), "*/2 * * * *", jobOptions);
    }
}
