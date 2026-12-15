using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SqlSugar;
using web_core_V2.Core.Common.Logging;
using web_core_V2.Core.Domain.Entities;
using web_core_V2.Core.Infrastructure.Repositories;

namespace web_core_V2.Core.Infrastructure.Database;

/// <summary>
/// Furion + SqlSugar (PostgreSQL) 统一数据访问配置与仓储注册
/// </summary>
public static class SqlSugarSetup
{
    private static readonly AsyncLocal<string?> LastSqlHolder = new();
    private static readonly AsyncLocal<SugarParameter[]?> LastParamsHolder = new();

    static SqlSugarSetup()
    {
        AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);
        AppContext.SetSwitch("Npgsql.DisableDateTimeInfinityConversions", true);
    }

    public static IServiceCollection AddSqlSugarSetup(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<ISqlSugarClient>(_ => CreateClient(configuration));
        services.AddScoped(typeof(IRepository<>), typeof(SqlSugarRepository<>));
        return services;
    }

    public static SqlSugarClient CreateClient(IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("PostgreSql")
            ?? throw new InvalidOperationException("未配置 ConnectionStrings:PostgreSql");

        var client = new SqlSugarClient(new ConnectionConfig
        {
            ConfigId = "main",
            ConnectionString = connectionString,
            DbType = DbType.PostgreSQL,
            IsAutoCloseConnection = true,
            InitKeyType = InitKeyType.Attribute,
            MoreSettings = new ConnMoreSettings
            {
                IsAutoRemoveDataCache = true,
                PgSqlIsAutoToLower = false,
                PgSqlIsAutoToLowerCodeFirst = false
            },
            ConfigureExternalServices = new ConfigureExternalServices
            {
                EntityService = (property, column) =>
                {
                    if (property.PropertyType == typeof(string) ||
                        Nullable.GetUnderlyingType(property.PropertyType) is not null)
                    {
                        column.IsNullable = true;
                    }
                }
            }
        });

        // 全局软删除过滤器：所有继承 EntityBase 的实体默认过滤 IsDeleted == false
        // 如需查询已软删记录（如回收站），可显式调用 .ClearFilter<EntityBase>()
        client.QueryFilter.AddTableFilter<EntityBase>(x => x.IsDeleted == false);

        var sqlLogEnabled = configuration.GetValue<bool>("SqlLog:Enabled");
        var sqlLog = Serilog.Log.ForContext("SourceContext", "SqlSugar");

        client.Aop.OnLogExecuting = (sql, parameters) =>
        {
            LastSqlHolder.Value = sql;
            LastParamsHolder.Value = parameters;

            if (!sqlLogEnabled)
            {
                return;
            }

            var block = "========== SQL >>> ==========" + Environment.NewLine +
                        SqlDebugFormatter.Prettify(SqlDebugFormatter.BuildExecutableSql(sql, parameters)) + Environment.NewLine +
                        $"参数数量: {parameters.Length}";
            sqlLog.Information("{SqlBlock}", block);
        };

        if (sqlLogEnabled)
        {
            client.Aop.OnLogExecuted = (sql, parameters) =>
            {
                var elapsed = client.Ado.SqlExecutionTime;
                var fullSql = SqlDebugFormatter.FirstLine(SqlDebugFormatter.BuildExecutableSql(sql, parameters ?? []));
                sqlLog.Information("{DoneBlock}",
                    $"========== SQL <<< ({elapsed.TotalMilliseconds:0.###} ms) {fullSql}");
            };
        }

        client.Aop.OnError = exp =>
        {
            var sql = exp is SqlSugarException sugarError && !string.IsNullOrWhiteSpace(sugarError.Sql)
                ? sugarError.Sql
                : LastSqlHolder.Value;
            var block = SqlDebugFormatter.BuildErrorBlock(sql, LastParamsHolder.Value, exp.Message);
            sqlLog.Error(exp, "{SqlErrorBlock}", block);
        };

        return client;
    }
}
