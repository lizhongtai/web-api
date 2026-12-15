namespace web_core_V2.Core.Common.Logging;

/// <summary>
/// 后台任务的控制台输出（Hangfire Jobs）。
///
/// 统一格式：[HH:mm:ss] [模块名] 消息
/// 与 Serilog 的 [yyyy-MM-dd HH:mm:ss.fff 级别] 相比更轻，便于运维在 cmd 里 tail 时一眼分清"任务进度"与"请求/SQL 日志"。
/// 这里不走 Serilog：任务的进度统计（扫描 N 节、跳过 M 条）属运维可见度信息，直接打 stdout 更合适。
/// </summary>
public static class JobConsole
{
    public static void Write(string module, string message)
    {
        Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] [{module}] {message}");
        // 立刻刷出：非终端（重定向/管道）下 Console.Out 是块缓冲，不刷会"攒着看不到"
        Console.Out.Flush();
    }
}
