using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using web_core_V2.Application.Ai;

namespace web_core_V2.Application.Ai;

/// <summary>
/// AI 助手接口（问答 · 代办 · 确认后执行）。
///
/// ═══ 写边界（2026-10 更新，必读）═══
/// 本控制器仍然**没有**自己的业务写端点：
///   · <c>chat</c> / <c>chat/stream</c> 只调用只读工具，返回的待办卡仅描述「去哪个页面做什么」；
///   · <c>actions/{ticket}/confirm</c> 不写业务表，它把用户确认过的请求**转发**到
///     <c>/api/schedules</c>、<c>/api/homeworks</c> 等既有端点 ——
///     权限校验、操作日志、状态机闸门全部照常生效。
///
/// 也就是说：「AI 能不能改数据」这个问题的答案是「能，但走的是别人的路，且要有你的一次点击」。
/// </summary>
[ApiDescriptionSettings("Default")]
[Authorize]
public sealed class AiAppService(
    AiChatService service,
    AiActionService actions,
    AiStudentAnalysisService analysis,
    AiUsageService usage,
    IHostEnvironment env) : IAiAppService, IDynamicApiController, IScoped
{
    private const string SseContentType = "text/event-stream; charset=utf-8";

    /// <summary>门禁／灰度专用：跳过一次本地规则前置，强制问模型</summary>
    private const string ForceModelHeader = "X-AI-Force-Model";

    private static readonly JsonSerializerOptions SseJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = global::System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        Encoder = global::System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>对话：一次一问，返回文本 + 卡片（非流式，弱网与低版本基础库的降级路径）</summary>
    [Route("/api/ai/chat")]
    [HttpPost]
    public Task<AiChatResult> ChatAsync([FromBody] AiChatInput input)
    {
        input.ForceModel = ForceModelRequested();
        return service.ChatAsync(input);
    }

    /// <summary>
    /// 学员档案分析（指标 + AI 解读）。
    ///
    /// 为什么单独一个端点而不走 <c>chat</c>：<c>chat</c> 是**意图路由**，
    /// 「分析一下这个学员」会被判成「查学员出勤」然后去匹配学生名 —— 分析请求根本走不到模型。
    /// 这里服务端先把出勤率 / 作业完成率 / 课时进度算准，再喂给模型写解读：
    /// 数字不会错，模型也不参与算数。
    /// </summary>
    [Route("/api/ai/student-analysis")]
    [HttpPost]
    public Task<StudentAnalysisResult> StudentAnalysisAsync([FromBody] StudentAnalysisInput input, CancellationToken ct)
        => analysis.AnalyzeAsync(input.StudentId, ct);

    /// <summary>
    /// 「这次跳过本地前置，走模型」。
    ///
    /// 只有一件事需要它：证明前置是**无损**的 —— 同一条问法在两条路径上各跑一次，
    /// 结论（工具 + 理解回显）必须一模一样。没有这个开关，「前置没错」就只能靠人工抽查。
    /// 生产环境一律忽略，避免把这个后门变成客户端可以关掉优化的入口。
    /// </summary>
    private bool ForceModelRequested()
        => !env.IsProduction()
           && App.HttpContext.Request.Headers.TryGetValue(ForceModelHeader, out var raw)
           && raw.ToString().Trim() == "1";

    /// <summary>
    /// 对话（流式）。四类事件：
    /// <c>ack</c>（立即返回会话 Id，首字节 &lt;100ms）→
    /// <c>interp</c>（理解回显，最快能让用户确认「它有没有听懂」）→
    /// <c>delta</c>（正文分块）→ <c>card</c>（卡片一次性推）→ <c>done</c>（完整结果，客户端以此为准）。
    ///
    /// 断流时前端**保留已收内容**并给「继续」，不清屏重来 —— 那是流式最容易被忽略的体验细节。
    /// </summary>
    [Route("/api/ai/chat/stream")]
    [HttpPost]
    public async Task ChatStreamAsync([FromBody] AiChatInput input, CancellationToken ct)
    {
        input.ForceModel = ForceModelRequested();

        App.HttpContext.Response.StatusCode = 200;
        App.HttpContext.Response.ContentType = SseContentType;
        App.HttpContext.Response.Headers.CacheControl = "no-cache";
        App.HttpContext.Response.Headers["Connection"] = "keep-alive";
        // 反向代理（nginx）默认会缓冲，缓冲就不叫流式了
        App.HttpContext.Response.Headers["X-Accel-Buffering"] = "no";

        await App.HttpContext.Response.StartAsync(ct);

        try
        {
            // ① ack：先把手里的东西给出去，用户至少知道「发到了」
            var convId = await service.EnsureConversationAsync(input.ConversationId);
            var convReset = !string.IsNullOrWhiteSpace(input.ConversationId)
                            && !string.Equals(input.ConversationId, convId, StringComparison.Ordinal);
            await WriteEventAsync("ack", new { conversationId = convId, reset = convReset }, ct);

            // ①b 预判理解（毫秒级）：真正的规划要 ~1-2s，先给用户一行「我理解成了什么」。
            var peek = service.PeekInterpretation(input.Message);
            if (!string.IsNullOrWhiteSpace(peek))
            {
                await WriteEventAsync("interp", new { interpretation = peek, provisional = true }, ct);
            }

            // ② 实时推送后端阶段进度（planning → querying → composing），彻底告别干等黑盒
            var result = await service.ChatAsync(
                new AiChatInput
                {
                    ConversationId = convId,
                    Message = input.Message,
                    ForceModel = input.ForceModel
                },
                onStage: (stage, label) => WriteEventAsync("stage", new { stage, label }, ct),
                ct: ct);

            // ③ interp：正式理解回显
            if (!string.IsNullOrWhiteSpace(result.Interpretation)
                && !string.Equals(result.Interpretation, peek, StringComparison.Ordinal))
            {
                await WriteEventAsync("interp", new { interpretation = result.Interpretation, provisional = false }, ct);
            }

            // ④ 多意图逐段流式推送（带 blockIndex），避免 done 那一帧才突然从一段裂成多段
            var blocks = result.Results is { Count: > 0 }
                ? result.Results
                : [new AiResultItem { Reply = result.Reply, Interpretation = result.Interpretation, Cards = result.Cards }];

            for (var bi = 0; bi < blocks.Count; bi++)
            {
                var blk = blocks[bi];
                foreach (var chunk in Chunk(blk.Reply, 10))
                {
                    if (ct.IsCancellationRequested)
                    {
                        return;
                    }

                    await WriteEventAsync("delta", new { blockIndex = bi, text = chunk }, ct);
                    await Task.Delay(14, ct);
                }

                if (blk.Cards is { Count: > 0 })
                {
                    await WriteEventAsync("card", new { blockIndex = bi, cards = blk.Cards }, ct);
                }
            }

            // ⑤ done：完整结果兜底对齐
            await WriteEventAsync("done", result, ct);
        }
        catch (OperationCanceledException)
        {
            // 客户端主动断开：正常现象（切页/返回），不记错误
        }
        catch (Exception ex)
        {
            try
            {
                await WriteEventAsync("error", new { message = "这条没答完，重试一次试试", kind = "server", detail = ex.Message }, ct);
            }
            catch
            {
                // 响应已经断了，无处可写
            }
        }
    }

    /// <summary>当前角色能用哪些能力（能力面板 / 空态引导）</summary>
    [Route("/api/ai/capabilities")]
    [HttpGet]
    public Task<AiCapabilityDto> CapabilitiesAsync() => service.CapabilitiesAsync();

    /// <summary>首屏建议问法（按角色，学员姓名取自本人可见的真实数据）</summary>
    [Route("/api/ai/starters")]
    [HttpGet]
    public Task<List<string>> StartersAsync() => service.StartersAsync();

    /// <summary>
    /// 确认执行。只有用户点了确认卡才会走到这里。
    ///
    /// 请求体带 conversationId 是必要的：票据绑定「用户 + 会话 + 动作 + 参数」，
    /// 少了会话就分不清这张卡是在哪个对话里出的。
    /// </summary>
    [Route("/api/ai/actions/{ticket}/confirm")]
    [HttpPost]
    public Task<AiActionReceipt> ConfirmAsync(string ticket, [FromBody] AiConfirmInput input)
        => actions.ConfirmAsync(ticket, input.ConversationId ?? string.Empty);

    /// <summary>用户点了「不要了」。令牌直接作废，别让它躺到 5 分钟后还能被点。</summary>
    [Route("/api/ai/actions/{ticket}/cancel")]
    [HttpPost]
    public bool Cancel(string ticket, [FromBody] AiConfirmInput input)
        => actions.Cancel(ticket, input.ConversationId ?? string.Empty);

    /// <summary>
    /// 能力声明导出（MCP 风格 mcp.json）。
    /// 产物，不是源 —— 想改能力请改 AiCatalog，别改这里。
    /// </summary>
    [Route("/api/ai/manifest")]
    [HttpGet]
    public ContentResult Manifest()
        => new ContentResult { Content = AiManifestBuilder.ToJson(), ContentType = "application/json; charset=utf-8" };

    /// <summary>
    /// 用量与成本报表：昨天花了多少 token / 哪个工具零命中 / 哪类问题最慢。
    /// 角色闸门在 <see cref="AiUsageService.SummaryAsync"/> 里 —— 这是机构级经营数据，
    /// <c>[Authorize]</c> 只保证「登录了」，不区分谁能看账本。
    /// </summary>
    [Route("/api/ai/usage/summary")]
    [HttpGet]
    public Task<AiUsageSummaryDto> UsageSummaryAsync([FromQuery] DateTime? date)
        => usage.SummaryAsync(date);

    /// <summary>
    /// 近 N 天逐日汇总（含今天，默认 7 天，上限 30）。
    /// 报表页的趋势线靠它 —— 单日的比率没有基线，看起来都像正常。
    /// </summary>
    [Route("/api/ai/usage/trend")]
    [HttpGet]
    public Task<List<AiUsageDayDto>> UsageTrendAsync([FromQuery] int days = 7)
        => usage.TrendAsync(days);

    /* ───────────────── 内部 ───────────────── */

    private async Task WriteEventAsync(string name, object payload, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(payload, SseJson);
        var frame = $"event: {name}\ndata: {json}\n\n";
        await App.HttpContext.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(frame), ct);
        await App.HttpContext.Response.Body.FlushAsync(ct);
    }

    /// <summary>按字符数切块，但不切断代理对（emoji）与换行</summary>
    private static IEnumerable<string> Chunk(string text, int size)
    {
        if (string.IsNullOrEmpty(text))
        {
            yield break;
        }

        var index = 0;
        while (index < text.Length)
        {
            var take = Math.Min(size, text.Length - index);

            // 不要把代理对切成两半，否则前端会看到半个 emoji
            if (index + take < text.Length && char.IsHighSurrogate(text[index + take - 1]))
            {
                take--;
            }

            yield return text.Substring(index, take);
            index += take;
        }
    }
}
