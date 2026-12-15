using Furion;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using web_core_V2.Application.Ai;

namespace web_core_V2.Web.Core.Startups;

/// <summary>
/// AI 助手模块启动配置（Furion 模块化 AppStartup）
/// </summary>
[AppStartup(850)]
public sealed class AiStartup : AppStartup
{
    public void ConfigureServices(IServiceCollection services, IConfiguration configuration)
    {
        var aiOptions = configuration.GetSection("Ai").Get<AiOptions>() ?? new AiOptions();

        services.AddScoped<AiSessionStore>();
        services.AddSingleton<AiTicketStore>();
        services.AddSingleton<AiCircuitBreaker>();
        services.AddSingleton<AiLocalFirstPolicy>();

        services.AddScoped<AiToolkit>();
        services.AddScoped<AiActionService>();
        services.AddScoped<AiUsageService>();
        services.AddScoped<AiChatService>();
        services.AddScoped<AiStudentAnalysisService>();

        services.AddHttpClient(nameof(AiActionService));
        services.AddHttpClient(nameof(AiContentSafety));
        services.AddScoped<IAiContentSafety, AiContentSafety>();

        if (aiOptions.IsRemote)
        {
            services.AddHttpClient(nameof(OpenAiCompatiblePlanner));
            services.AddScoped<IAiPlanner, OpenAiCompatiblePlanner>();
        }
        else
        {
            services.AddSingleton<IAiPlanner, NullPlanner>();
        }
    }

    public void Configure(IApplicationBuilder app, IWebHostEnvironment env)
    {
        var aiOptions = App.Configuration.GetSection("Ai").Get<AiOptions>() ?? new AiOptions();
        if (aiOptions.IsRemote)
        {
            Log.Information(
                "[AI] 已启用大模型：{Provider} / {Model} @ {BaseUrl}（ApiKey {KeyState}，超时 {Timeout}s，重试 {Retries} 次）",
                aiOptions.Provider,
                aiOptions.Model,
                aiOptions.BaseUrl,
                string.IsNullOrWhiteSpace(aiOptions.ApiKey) ? "缺失" : "已配置",
                aiOptions.TimeoutSeconds,
                aiOptions.MaxRetries);
        }
        else
        {
            Log.Information("[AI] 未配置大模型，使用本地规则引擎（Ai:Provider=none）");
        }
    }
}
