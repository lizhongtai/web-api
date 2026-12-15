using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SqlSugar;

namespace web_core_V2.Core.Common.Logging;

/// <summary>
/// SQL 调试日志格式化（PostgreSQL 兼容 + 敏感参数脱敏）：
/// 1) BuildExecutableSql —— 把参数值按 PostgreSQL 字面量规则内联到占位符，敏感参数自动脱敏；
/// 2) Prettify —— 把 SqlSugar 生成的单行 SQL 按子句关键字折行缩进。
/// </summary>
public static class SqlDebugFormatter
{
    private static readonly string[] SensitiveParamKeywords =
    [
        "password", "passwd", "pwd", "secret", "token", "apikey", "api_key", "hash"
    ];

    public static string BuildErrorBlock(string? sql, IReadOnlyCollection<SugarParameter>? parameters, string exceptionMessage)
    {
        var hasParams = parameters is { Count: > 0 };
        var paramList = hasParams
            ? string.Join(", ", parameters!.Select(p => $"{p.ParameterName}={FormatSafeParameterValue(p)}"))
            : "（无）";

        return "========== SQL 出错 ==========" + Environment.NewLine +
               $"异常: {exceptionMessage}" + Environment.NewLine +
               (string.IsNullOrWhiteSpace(sql)
                   ? "（未捕获到 SQL 语句）"
                   : Prettify(BuildExecutableSql(sql, parameters ?? []))) + Environment.NewLine +
               $"参数({parameters?.Count ?? 0}): {paramList}";
    }

    public static string BuildExecutableSql(string sql, IReadOnlyCollection<SugarParameter> parameters)
    {
        if (parameters.Count == 0)
        {
            return sql;
        }

        var result = sql;
        foreach (var parameter in parameters.OrderByDescending(p => p.ParameterName?.Length ?? 0))
        {
            var name = parameter.ParameterName?.TrimStart('@', ':', '?');
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var replacement = IsSensitiveParameter(name, sql)
                ? "'***'"
                : FormatValue(parameter.Value);

            result = Regex.Replace(
                result,
                $"[@:?]{Regex.Escape(name)}\\b",
                _ => replacement,
                RegexOptions.IgnoreCase);
        }

        return result;
    }

    /// <summary>按 PostgreSQL 字面量规则格式化参数值</summary>
    public static string FormatValue(object? value) => value switch
    {
        null or DBNull => "NULL",
        bool b => b ? "TRUE" : "FALSE",
        byte[] bytes => $"'\\x{Convert.ToHexString(bytes)}'::bytea",
        DateTime dt => $"'{dt:yyyy-MM-dd HH:mm:ss.fff}'",
        DateTimeOffset dto => $"'{dto:yyyy-MM-dd HH:mm:ss.fff zzz}'",
        DateOnly d => $"'{d:yyyy-MM-dd}'",
        TimeOnly t => $"'{t:HH:mm:ss}'",
        Guid g => $"'{g:D}'",
        string s => QuoteString(s),
        char c => QuoteString(c.ToString()),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => QuoteString(value.ToString() ?? string.Empty)
    };

    private static string FormatSafeParameterValue(SugarParameter parameter)
    {
        var name = parameter.ParameterName?.TrimStart('@', ':', '?') ?? string.Empty;
        return IsSensitiveParameter(name, null) ? "***" : Convert.ToString(parameter.Value, CultureInfo.InvariantCulture) ?? "NULL";
    }

    private static bool IsSensitiveParameter(string paramName, string? sql)
    {
        foreach (var keyword in SensitiveParamKeywords)
        {
            if (paramName.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (!string.IsNullOrEmpty(sql) &&
            (sql.Contains("PasswordHash", StringComparison.OrdinalIgnoreCase) ||
             sql.Contains("RefreshToken", StringComparison.OrdinalIgnoreCase)) &&
            sql.Contains(paramName, StringComparison.OrdinalIgnoreCase))
        {
            // 检查该参数是否紧邻敏感列赋值或比较
            if (Regex.IsMatch(sql, $@"""?(PasswordHash|RefreshToken|SecretKey|ApiKey)""?\s*=\s*[@:?]{Regex.Escape(paramName)}\b", RegexOptions.IgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string QuoteString(string s) => $"'{s.Replace("'", "''")}'";

    private static readonly Regex ClauseRegex = new(
        @"\b(SELECT|INSERT\s+INTO|DELETE\s+FROM|VALUES|UPDATE|SET|FROM|WHERE|GROUP\s+BY|ORDER\s+BY|HAVING|UNION\s+ALL|UNION|INNER\s+JOIN|LEFT\s+JOIN|RIGHT\s+JOIN|FULL\s+JOIN|CROSS\s+JOIN|JOIN)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string Prettify(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            return sql;
        }

        var broken = ClauseRegex.Replace(sql, m => Environment.NewLine + m.Value.ToUpperInvariant());

        var lines = broken.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries);
        var builder = new StringBuilder();
        foreach (var (line, index) in lines.Select((x, i) => (x.Trim(), i)))
        {
            if (index == 0)
            {
                builder.Append(line);
            }
            else
            {
                builder.AppendLine().Append("  ").Append(line);
            }
        }

        return builder.ToString();
    }

    public static string FirstLine(string sql, int maxLength = 0)
    {
        var collapsed = Regex.Replace(sql ?? string.Empty, @"\s+", " ").Trim();
        return maxLength > 0 && collapsed.Length > maxLength ? collapsed[..maxLength] + "…" : collapsed;
    }
}
