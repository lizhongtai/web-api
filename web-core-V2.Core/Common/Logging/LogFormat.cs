namespace web_core_V2.Core.Common.Logging;

/// <summary>
/// 日志输出模板（2026-09 日志优化）：
/// 统一为「[时间 级别] 模块来源: 消息」的格式，控制台 / 文件 / VS 输出三处共用同一套，
/// 按时间、级别、SourceContext（类名或固定模块名：HttpLog / SqlSugar）分类展示。
/// </summary>
public static class LogFormat
{
    /// <summary>控制台模板：时间精确到毫秒，级别 3 字符（INF/WRN/ERR），SourceContext 标来源</summary>
    public const string ConsoleTemplate =
        "[{Timestamp:HH:mm:ss.fff} {Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}";

    /// <summary>文件 / VS 输出模板：带完整日期，便于跨天翻日志</summary>
    public const string FileTemplate =
        "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}";
}
