using System.Diagnostics;
using Serilog.Core;
using Serilog.Events;

namespace web_core_V2.Core.Common.Logging;

/// <summary>
/// Visual Studio「输出」窗口 Sink（2026-09 日志优化，需求二）。
///
/// 把经过 Serilog 的每条日志，按与文件/控制台相同的模板手工渲染后，用 Debug.WriteLine
/// 同步打到 VS 输出窗口（调试时「输出 → 显示以下输出: 调试」可见）。
/// 不引额外包（Serilog 4.x 核心已不含 MessageTemplateTextFormatter，手写渲染反而零依赖）。
///
/// 非 VS 调试场景（命令行 dotnet run / 生产）Debug.WriteLine 是空操作，零副作用。
/// </summary>
public sealed class VisualStudioOutputSink : ILogEventSink
{
    public void Emit(LogEvent logEvent)
    {
        var message = logEvent.RenderMessage();
        if (string.IsNullOrEmpty(message) && logEvent.Exception is null)
        {
            return;
        }

        var builder = new System.Text.StringBuilder();
        builder.Append(logEvent.Timestamp.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff"));
        builder.Append(" [").Append(ShortLevel(logEvent.Level)).Append("] ");

        // SourceContext：类名（业务日志）或固定模块名（HttpLog / SqlSugar）
        if (logEvent.Properties.TryGetValue("SourceContext", out var source) &&
            source is ScalarValue { Value: string sourceName })
        {
            builder.Append(sourceName).Append(": ");
        }

        builder.Append(message);

        if (logEvent.Exception is not null)
        {
            builder.AppendLine().Append(logEvent.Exception);
        }

        // VS 输出窗口按行接收，多行消息（SQL 块 / HTTP 块）原样透传，内容不丢
        Debug.WriteLine(builder.ToString());
    }

    /// <summary>级别缩写，与控制台模板的 {Level:u3} 保持一致</summary>
    private static string ShortLevel(LogEventLevel level) => level switch
    {
        LogEventLevel.Verbose => "VRB",
        LogEventLevel.Debug => "DBG",
        LogEventLevel.Information => "INF",
        LogEventLevel.Warning => "WRN",
        LogEventLevel.Error => "ERR",
        _ => "FTL"
    };
}
