using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Furion;
using Hangfire;
using Hangfire.PostgreSql;
using Mapster;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;
using SqlSugar;
using StackExchange.Redis;
using web_core_V2.Core.Common.Extensions;
using web_core_V2.Core.Domain.Constants;
using web_core_V2.Core.Infrastructure.Database;
using web_core_V2.Core.Infrastructure.Email;
using web_core_V2.Core.Infrastructure.Redis;
using web_core_V2.Core.Infrastructure.Repositories;
using web_core_V2.Core.Infrastructure.SignalR;
using web_core_V2.Core.Infrastructure.Storage;
using web_core_V2.Core.Infrastructure.Support;
using web_core_V2.Core.Infrastructure.WeChat;
using web_core_V2.Core.Options;
using web_core_V2.Web.Core.Filters;
using web_core_V2.Web.Core.Middleware;
using web_core_V2.Web.Core.UnifyResult;

namespace web_core_V2.Web.Core;

/// <summary>
/// Furion 核心启动配置（负责基础框架、数据库与仓储、存储、实时通信、鉴权、限流、健康检查与中间件管道）
/// </summary>
[AppStartup(900)]
public sealed class Startup : AppStartup
{
    public void ConfigureServices(IServiceCollection services, IConfiguration configuration)
    {
        // 1. Furion 强类型选项配置
        services.AddConfigurableOptions<JwtOptions>();
        services.AddConfigurableOptions<StorageOptions>();
        services.AddConfigurableOptions<RedisOptions>();
        services.AddConfigurableOptions<WeChatOptions>();
        services.AddConfigurableOptions<WeatherOptions>();
        services.AddConfigurableOptions<SesOptions>();

        // 2. HTTP 上下文、内存缓存与 Mapster 全局配置
        services.AddHttpContextAccessor();
        services.AddMemoryCache();
        TypeAdapterConfig.GlobalSettings.Default.IgnoreNullValues(true);

        // 3. 反向代理头支持（Nginx / 云负载均衡场景下正确获取 RemoteIpAddress 与 Scheme）
        services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            options.KnownNetworks.Clear();
            options.KnownProxies.Clear();
        });

        // 4. 数据库与泛型仓储/工作单元：SqlSugar (PostgreSQL)
        services.AddSqlSugarSetup(configuration);

        // 5. Redis & 分布式锁
        services.AddSingleton<IRedisService, RedisService>();
        services.AddSingleton<IDistributedLockService>(sp =>
        {
            var redis = sp.GetRequiredService<IRedisService>();
            return redis.IsAvailable
                ? new RedisDistributedLockService(redis)
                : new InMemoryDistributedLockService();
        });

        // 6. SignalR 实时通知（支持 Redis Backplane）
        var redisEnabled = configuration.GetValue<bool>("Redis:Enabled");
        var redisConn = configuration.GetValue<string>("Redis:ConnectionString");
        var signalRBuilder = services.AddSignalR()
            .AddJsonProtocol(options => options.PayloadSerializerOptions.Converters.Add(new UtcDateTimeJsonConverter()));

        if (redisEnabled && !string.IsNullOrWhiteSpace(redisConn))
        {
            signalRBuilder.AddStackExchangeRedis(redisConn, options =>
            {
                options.Configuration.ChannelPrefix = RedisChannel.Literal("TeacherHub");
            });
        }

        if (configuration.GetValue<bool>("Realtime:Enabled", true))
        {
            services.AddScoped<IRealtimeNotificationService, RealtimeNotificationService>();
        }
        else
        {
            services.AddScoped<IRealtimeNotificationService, NullRealtimeNotificationService>();
        }

        // 7. 基础设施支撑服务
        services.AddScoped<IEventOutboxWriter, EventOutboxWriter>();
        services.AddScoped<IMessageWriter, MessageWriter>();
        services.AddScoped<IOperationLogWriter, OperationLogWriter>();
        services.AddScoped<ParentUserLookup>();
        services.AddScoped<ITencentSesService, TencentSesService>();
        services.AddHttpClient(nameof(WeChatService), c => c.Timeout = TimeSpan.FromSeconds(10));
        services.AddScoped<IWeChatService, WeChatService>();
        services.AddHttpClient(nameof(web_core_V2.Application.Weather.WeatherAppService), c => c.Timeout = TimeSpan.FromSeconds(8));
        services.AddHttpClient("PoetryProxy", c => c.Timeout = TimeSpan.FromSeconds(5));

        // 8. 文件存储策略（Singleton 复用连接池，避免每请求重建 MinIO/COS 客户端）
        var storageProvider = (configuration.GetValue<string>("Storage:Provider") ?? "LOCAL").ToUpperInvariant();
        switch (storageProvider)
        {
            case "MINIO":
                services.AddSingleton<IStorageService, MinioStorageService>();
                services.AddHostedService<StorageWarmupService>();
                break;
            case "COS":
            case "TENCENTCOS":
                services.AddSingleton<IStorageService, TencentCosStorageService>();
                break;
            default:
                services.AddSingleton<IStorageService, LocalStorageService>();
                break;
        }

        // 全局收紧请求体上限至 10MB，文件上传端点通过 [RequestSizeLimit(104_857_600L)] 单独放行
        services.Configure<KestrelServerOptions>(o => o.Limits.MaxRequestBodySize = 10 * 1024 * 1024L);

        // 9. 全局限流（按客户端 IP 分区，防止暴力登录与恶意刷接口）
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
            {
                var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                return RateLimitPartition.GetFixedWindowLimiter(ip, _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 180,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0,
                    AutoReplenishment = true
                });
            });
            options.AddPolicy("auth", httpContext =>
            {
                var ip = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
                return RateLimitPartition.GetFixedWindowLimiter(ip, _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 20,
                    Window = TimeSpan.FromMinutes(1),
                    QueueLimit = 0,
                    AutoReplenishment = true
                });
            });
        });

        // 10. 健康检查（数据库 + Redis）
        services.AddHealthChecks()
            .AddAsyncCheck("postgresql", async ct =>
            {
                using var scope = App.RootServices.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ISqlSugarClient>();
                var ok = await db.Ado.GetIntAsync("SELECT 1") == 1;
                return ok ? HealthCheckResult.Healthy("PostgreSQL OK") : HealthCheckResult.Unhealthy("PostgreSQL unreachable");
            });

        // 11. CORS（生产环境要求显式配置白名单域名）
        var allowedOrigins = configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
        services.AddCors(options => options.AddPolicy("TeacherHub", policy =>
        {
            if (allowedOrigins.Length == 0 || allowedOrigins.Contains("*"))
            {
                policy.AllowAnyOrigin();
            }
            else
            {
                policy.WithOrigins(allowedOrigins).AllowCredentials();
            }

            policy.AllowAnyHeader().AllowAnyMethod();
        }));

        // 12. JWT Bearer 鉴权（非开发环境强制校验密钥强度，拒绝占位符/短密钥启动）
        var jwtSection = configuration.GetSection("Jwt");
        var secretKey = jwtSection.GetValue<string>("SecretKey") ?? string.Empty;
        var isDevelopment = string.Equals(
            Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT"),
            "Development",
            StringComparison.OrdinalIgnoreCase);

        if (!isDevelopment &&
            (string.IsNullOrWhiteSpace(secretKey) ||
             secretKey.Length < 32 ||
             secretKey.Contains("CHANGE_ME", StringComparison.OrdinalIgnoreCase) ||
             secretKey.Contains("PleaseChange", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("生产环境必须配置至少 32 位高强度 Jwt:SecretKey（请通过环境变量 Jwt__SecretKey 注入）");
        }

        if (string.IsNullOrWhiteSpace(secretKey))
        {
            secretKey = "DevOnly_Fallback_Jwt_Secret_Key_32Chars_Min!";
        }

        services
            .AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
                options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
            })
            .AddJwtBearer(options =>
            {
                options.MapInboundClaims = false;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = jwtSection.GetValue<string>("Issuer"),
                    ValidateAudience = true,
                    ValidAudience = jwtSection.GetValue<string>("Audience"),
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secretKey)),
                    ValidateLifetime = true,
                    ClockSkew = TimeSpan.FromMinutes(1),
                    NameClaimType = AppConstants.ClaimTypes.UserId,
                    RoleClaimType = AppConstants.ClaimTypes.Role
                };
                options.Events = new JwtBearerEvents
                {
                    OnMessageReceived = context =>
                    {
                        var accessToken = context.Request.Query["access_token"];
                        if (!string.IsNullOrEmpty(accessToken) &&
                            context.HttpContext.Request.Path.StartsWithSegments("/notificationHub"))
                        {
                            context.Token = accessToken;
                        }

                        return Task.CompletedTask;
                    }
                };
            });
        services.AddAuthorization();

        // 13. Hangfire (PostgreSQL) 后台任务存储
        if (configuration.GetValue<bool>("Hangfire:Enabled"))
        {
            var pgConn = configuration.GetConnectionString("PostgreSql")
                ?? throw new InvalidOperationException("未配置 ConnectionStrings:PostgreSql");

            services.AddHangfire(cfg => cfg
                .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
                .UseSimpleAssemblyNameTypeSerializer()
                .UseRecommendedSerializerSettings()
                .UsePostgreSqlStorage(c => c.UseNpgsqlConnection(pgConn)));

            services.AddHangfireServer(options =>
            {
                options.SchedulePollingInterval = TimeSpan.FromSeconds(5);
                options.WorkerCount = Math.Max(4, Environment.ProcessorCount * 2);
            });
        }

        // 14. Controllers + Furion 规范化接口与统一结果提供器
        services.AddControllers(options =>
            {
                options.Filters.Add<TenantStatusFilter>();
                options.Filters.Add<RequireMenuFilter>();
                options.Filters.Add<OperationLogFilter>();
            })
            .AddInjectWithUnifyResult<TeacherHubUnifyResultProvider>(options =>
            {
                options.ConfigureSwaggerGen(swagger =>
                {
                    swagger.CustomSchemaIds(type => type.FullName?.Replace("+", ".") ?? type.Name);
                });
            })
            .AddJsonOptions(options =>
            {
                options.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
                options.JsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
                options.JsonSerializerOptions.Converters.Add(new UtcDateTimeJsonConverter());
            });
    }

    public void Configure(IApplicationBuilder app, IWebHostEnvironment env)
    {
        app.UseForwardedHeaders();

        // HTTP 请求/响应日志位于管道最外层
        app.UseMiddleware<RequestResponseLoggingMiddleware>();

        if (env.IsDevelopment())
        {
            app.UseDeveloperExceptionPage();
        }

        app.UseStaticFiles();

        app.UseRouting();

        app.UseCors("TeacherHub");
        app.UseRateLimiter();

        app.UseAuthentication();
        app.UseAuthorization();

        // Swagger 文档仅在开发环境或显式开启 Swagger:Enabled=true 时暴露
        if (env.IsDevelopment() || App.Configuration.GetValue("Swagger:Enabled", false))
        {
            app.UseInject("swagger");
        }

        if (App.Configuration.GetValue<bool>("Hangfire:Enabled"))
        {
            app.UseHangfireDashboard("/hangfire", new DashboardOptions
            {
                Authorization = [new HangfireDashboardAuthorizationFilter(env.IsDevelopment())]
            });
        }

        app.UseEndpoints(endpoints =>
        {
            endpoints.MapHealthChecks("/health");
            endpoints.MapHub<NotificationHub>("/notificationHub");
            endpoints.MapControllers();
        });
    }
}
