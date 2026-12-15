using Serilog;
using SqlSugar;
using web_core_V2.Core.Common.Logging;
using web_core_V2.Core.Infrastructure.Database;

// 控制台输出强制 AutoFlush（跟随代码页避免中文乱码）
{
    var stdout = new StreamWriter(Console.OpenStandardOutput(), Console.OutputEncoding)
    {
        AutoFlush = true
    };
    Console.SetOut(stdout);
}

var builder = WebApplication.CreateBuilder(args).Inject();

// Serilog 结构化日志（控制台 + 每日/单文件限额滚动日志 + 可选 VS 输出窗口）
builder.Host.UseSerilog((context, configuration) =>
{
    configuration
        .ReadFrom.Configuration(context.Configuration)
        .Enrich.FromLogContext();

    if (!Console.IsOutputRedirected)
    {
        configuration.WriteTo.Console(outputTemplate: LogFormat.ConsoleTemplate);
    }

    configuration.WriteTo.File(
        "logs/teacherhub-.log",
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: 31,
        rollOnFileSizeLimit: true,
        fileSizeLimitBytes: 50 * 1024 * 1024L,
        outputTemplate: LogFormat.FileTemplate,
        shared: true);

    if (context.Configuration.GetValue("Logging:VisualStudioOutput", false))
    {
        configuration.WriteTo.Sink(new VisualStudioOutputSink());
    }
});

var app = builder.Build();

// PostgreSQL CodeFirst 自动建库 + 建表 + 种子数据（生产环境默认关闭，避免多实例并发 DDL）
var autoMigrate = app.Configuration.GetValue<bool>("Database:AutoMigrate", false);
if (autoMigrate)
{
    await using var scope = app.Services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<ISqlSugarClient>();
    var configuration = scope.ServiceProvider.GetRequiredService<IConfiguration>();

    try
    {
        var connectionString = configuration.GetConnectionString("PostgreSql")
            ?? throw new InvalidOperationException("未配置 ConnectionStrings:PostgreSql");

        DbInitializer.EnsureDatabaseCreated(connectionString);
        DbInitializer.InitializeCodeFirst(db);
        await DbSeed.SeedAsync(db, configuration);
    }
    catch (Exception ex)
    {
        Log.Fatal(ex, "PostgreSQL 数据库初始化失败，请检查 ConnectionStrings:PostgreSql 配置");
        if (app.Environment.IsProduction())
        {
            throw;
        }
    }
}

await app.RunAsync();
