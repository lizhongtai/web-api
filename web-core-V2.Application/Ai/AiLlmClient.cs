using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace web_core_V2.Application.Ai;

/// <summary>AI 相关配置（appsettings → "Ai"）。Provider=none 即走本地规则引擎。</summary>
public sealed class AiOptions
{
    /// <summary>none（本地规则，零依赖）/ openai（任意 OpenAI 兼容端点：DeepSeek / 通义 / 智谱 / Kimi / Ollama / vLLM）</summary>
    public string Provider { get; set; } = "none";

    /// <summary>完整基址，需自带版本段，如 https://api.deepseek.com/v1</summary>
    public string BaseUrl { get; set; } = string.Empty;

    public string ApiKey { get; set; } = string.Empty;

    public string Model { get; set; } = string.Empty;

    public double Temperature { get; set; } = 0.2;

    public int TimeoutSeconds { get; set; } = 20;

    /// <summary>
    /// 关闭思维链（厂商私有参数 thinking.type=disabled，智谱 GLM-4.5+ / 4.7 支持）。
    /// 默认关闭：别的厂商收到未知参数会报 400，只在该端点确认支持时打开。
    /// </summary>
    public bool DisableThinking { get; set; }

    /// <summary>单次回答的 token 上限；0 = 不限制（别设太小，推理模型会被思考吃光导致 content 为空）</summary>
    public int MaxTokens { get; set; }

    /// <summary>限流 / 5xx 的重试次数（不含首次）；超时与鉴权失败不重试</summary>
    public int MaxRetries { get; set; } = 2;

    /// <summary>重试基础退避毫秒，按次数线性增长</summary>
    public int RetryDelayMs { get; set; } = 600;

    /// <summary>是否让大模型二次润色回答（多一次调用、多一份延迟；默认关闭）</summary>
    public bool PolishReply { get; set; }

    /// <summary>单次对话携带的历史轮数上限</summary>
    public int MaxHistoryTurns { get; set; } = 6;

    /// <summary>
    /// 送进模型的近期对话**字符**预算（从最近一轮往旧累加，装不下就丢更旧的）。
    ///
    /// 为什么要单独设一道字符闸：轮数闸门只管条数，管不了长短。
    /// 一张课表全文上千字，三条就能吃掉整个上下文预算，把真正带指代对象的那些问句挤出去 ——
    /// 那样 token 花更多、答得更差，比加长前还糟。
    /// 定 2400：按单轮上限 400 算约等于最近 6 条消息。问句短（十几字）时能多带几轮，
    /// 卡片长时自动只留最近两三轮 —— 让预算跟着信息密度走，而不是跟着条数走。
    /// 4 天日志里 429 出现 469 次，端点已在限流，加长必须封顶。
    /// </summary>
    public int HistoryCharBudget { get; set; } = 2400;

    public bool IsRemote => !string.IsNullOrWhiteSpace(BaseUrl)
                            && !string.IsNullOrWhiteSpace(Model)
                            && !string.Equals(Provider, "none", StringComparison.OrdinalIgnoreCase);
}

/// <summary>一次调用的结果分类。分类的意义在于「谁该重试、谁该冷却」。</summary>
public enum AiCallStatus
{
    /// <summary>未发起远程调用（未配置 / 熔断中 / 本地规则命中）</summary>
    NotCalled = 0,

    Ok,

    /// <summary>429：服务在、但忙。几秒后就好，重试有意义，不该触发两分钟冷却</summary>
    RateLimited,

    /// <summary>超时：用户已经等满一个 TimeoutSeconds，再试就是双倍等待</summary>
    Timeout,

    /// <summary>401/403：Key 错或过期，重试一百次也一样</summary>
    Unauthorized,

    /// <summary>5xx / 网络异常：可能瞬时，值得重试一次</summary>
    ServerError,

    /// <summary>非 JSON / 缺 choices / 端点把错误包在 200 里</summary>
    BadResponse,

    /// <summary>content 为空（推理模型把 token 预算全花在思维链上）</summary>
    EmptyContent
}

/// <summary>单次调用的 token 账（成本护栏用；拿不到时为 0，不编造）</summary>
public readonly record struct AiUsage(int PromptTokens, int CompletionTokens, int TotalTokens, int CachedTokens = 0)
{
    public static readonly AiUsage Zero = new(0, 0, 0);

    /// <summary>缓存命中率（0~1）。命中部分的价格与首字延迟都远低于未命中部分。</summary>
    public double CacheHitRate => PromptTokens <= 0 ? 0 : Math.Min(1, CachedTokens * 1.0 / PromptTokens);

    public AiUsage Add(AiUsage other)
        => new(PromptTokens + other.PromptTokens,
               CompletionTokens + other.CompletionTokens,
               TotalTokens + other.TotalTokens,
               CachedTokens + other.CachedTokens);
}

/// <summary>
/// 规划结果：除了 plan 本身，还带上「这次调用发生了什么」。
///
/// 为什么要带状态：熔断、超时、解析失败原本对用户是同一句通用错误，
/// 用户不知道该重试、换问法，还是等一会儿。状态透上去才能给三种不同的文案与处理方式。
/// </summary>
public sealed class AiPlanResult
{
    public AiPlan? Plan { get; set; }

    public AiCallStatus Status { get; set; } = AiCallStatus.NotCalled;

    public AiUsage Usage { get; set; } = AiUsage.Zero;

    public int ElapsedMs { get; set; }

    /// <summary>熔断中（没发起调用）</summary>
    public bool CircuitOpen { get; set; }

    public static AiPlanResult NotCalled(AiCallStatus status = AiCallStatus.NotCalled)
        => new() { Status = status };
}

/// <summary>大模型给出的「路线图」：选一个只读工具或一个代办动作，并填参数。</summary>
public sealed class AiPlan
{
    [JsonPropertyName("tool")]
    public string? Tool { get; set; }

    [JsonPropertyName("todo")]
    public string? Todo { get; set; }

    /// <summary>
    /// 「我查不了，你自己说要查什么」。
    ///
    /// 这个字段存在的理由：只有 tool / todo 两个槽时，模型**没有任何办法表达"我没这个能力"**，
    /// 于是它只能在有限目录里挑一个最接近的 —— 数字是真的、对象是错的，
    /// 比老实说「查不了」危险得多。给它一个合法的出口，才能把"错答"变成"反问"。
    ///
    /// 非空时 tool / todo 必须为空，上层直接反问，**不再走本地兜底规则**
    /// （本地规则是关键词匹配，看到名词就会路由，会把模型的判断覆盖掉）。
    /// </summary>
    [JsonPropertyName("clarify")]
    public string? Clarify { get; set; }

    [JsonPropertyName("args")]
    public Dictionary<string, string> Args { get; set; } = [];

    [JsonPropertyName("confidence")]
    public double Confidence { get; set; }
}

/// <summary>规划输入（给大模型看的上下文）</summary>
public sealed class AiPlannerInput
{
    public string Role { get; set; } = string.Empty;

    public string Message { get; set; } = string.Empty;

    /// <summary>最近几轮对话，按时间正序；元素为 (user|assistant, text)</summary>
    public List<(string Role, string Text)> History { get; set; } = [];

    /// <summary>
    /// 超出近期原文范围的那些更早对话的滚动摘要（<c>AiSessionStore</c> 折叠生成）。
    /// 会话一超过保留窗口，更早的内容只剩这一句 —— 不带给它，
    /// 「刚才那个学生」指向窗口外的一轮时模型只能猜。
    /// </summary>
    public string? Summary { get; set; }

    public IReadOnlyList<AiToolDefinition> Tools { get; set; } = [];

    public IReadOnlyList<AiTodoDefinition> Todos { get; set; } = [];
}

/// <summary>
/// 意图规划器。
/// 只做「理解」不做「执行」——返回的 tool / todo 会被服务层白名单复核后才使用。
/// </summary>
public interface IAiPlanner
{
    bool Enabled { get; }

    /// <summary>调用失败一律返回 <see cref="AiPlanResult.Plan"/> = null（由上层降级到本地规则），不抛异常</summary>
    Task<AiPlanResult> PlanAsync(AiPlannerInput input, CancellationToken ct = default);

    /// <summary>可选润色；未启用或失败返回 null</summary>
    Task<string?> PolishAsync(string draft, CancellationToken ct = default);

    /// <summary>可选润色并返回 token 用量（默认委托给 PolishAsync，不破坏外部实现）</summary>
    async Task<(string? Text, AiUsage Usage)> PolishWithUsageAsync(string draft, CancellationToken ct = default)
        => (await PolishAsync(draft, ct), AiUsage.Zero);

    /// <summary>可选真流式润色（stream: true 逐 token 回调）；未启用或失败返回 null</summary>
    Task<string?> PolishStreamAsync(string draft, Func<string, Task> onToken, CancellationToken ct = default);

    /// <summary>
    /// 自由文本生成（**不走意图规划**）。
    /// 用于「指标已经算好、只需要模型写解读」的场景（如学员档案分析）：
    /// 数字由服务端给，模型只负责「怎么说」——
    /// 既绕开意图路由（问「分析这个学员」会被当成查数据），也堵住幻觉数字。
    /// 未启用 / 熔断中 / 调用失败一律返回 null，由上层降级。
    /// </summary>
    Task<string?> CompleteAsync(string system, string user, CancellationToken ct = default);

    /// <summary>自由文本生成并返回 token 用量（默认委托给 CompleteAsync，不破坏外部实现）</summary>
    async Task<(string? Text, AiUsage Usage)> CompleteWithUsageAsync(string system, string user, CancellationToken ct = default)
        => (await CompleteAsync(system, user, ct), AiUsage.Zero);
}

/// <summary>OpenAI 兼容端点客户端（/chat/completions + JSON Mode）</summary>
public sealed class OpenAiCompatiblePlanner(
    IHttpClientFactory httpFactory,
    IConfiguration config,
    AiCircuitBreaker breaker,
    ILogger<OpenAiCompatiblePlanner> logger) : IAiPlanner
{
    private AiOptions? _opt;

    private AiOptions Options => _opt ??= config.GetSection("Ai").Get<AiOptions>() ?? new AiOptions();

    public bool Enabled => Options.IsRemote;

    public async Task<AiPlanResult> PlanAsync(AiPlannerInput input, CancellationToken ct = default)
    {
        if (!Enabled)
        {
            return AiPlanResult.NotCalled();
        }

        // 熔断中直接返回，让上层走本地规则。这里**必须**带上 CircuitOpen，
        // 否则前端只能看到「没接大模型」，分不清是配置没开还是服务挂了。
        if (breaker.IsOpen)
        {
            return new AiPlanResult { CircuitOpen = true, Status = AiCallStatus.ServerError };
        }

        var started = Environment.TickCount64;

        var payload = BuildPayload(
            BuildMessages(input),
            Options.Temperature,
            jsonMode: true);

        var (content, status, usage) = await PostAsync(payload, ct);
        if (status != AiCallStatus.Ok || content is null)
        {
            Report(status);
            return new AiPlanResult
            {
                Status = status,
                Usage = usage,
                ElapsedMs = (int)(Environment.TickCount64 - started)
            };
        }

        if (TryParsePlan(content, out var plan))
        {
            breaker.ReportSuccess();

            // 注意：tool 与 todo 都为 null 是**合法结果**（模型判断这句话不需要查库、也不需要代办），
            // 上层会继续走本地规则做兜底回复。这里不记失败，否则每句「你好」都白算一次故障。
            return new AiPlanResult
            {
                Plan = plan,
                Status = AiCallStatus.Ok,
                Usage = usage,
                ElapsedMs = (int)(Environment.TickCount64 - started)
            };
        }

        logger.LogWarning("[AI] 规划结果不是可识别的 JSON，已降级到本地规则：{Text}", Truncate(content, 200));
        breaker.ReportFailure();
        return new AiPlanResult
        {
            Status = AiCallStatus.BadResponse,
            Usage = usage,
            ElapsedMs = (int)(Environment.TickCount64 - started)
        };
    }

    public async Task<string?> CompleteAsync(string system, string user, CancellationToken ct = default)
    {
        if (!Enabled)
        {
            return null;
        }

        // 熔断中直接返回，不白等一个超时
        if (breaker.IsOpen)
        {
            return null;
        }

        var payload = BuildPayload(
            new object[]
            {
                new { role = "system", content = system },
                new { role = "user", content = user }
            },
            Options.Temperature,
            jsonMode: false);

        var (content, status, _) = await PostAsync(payload, ct);
        if (status != AiCallStatus.Ok || content is null)
        {
            Report(status);
            return null;
        }

        breaker.ReportSuccess();
        return content;
    }

    public async Task<(string? Text, AiUsage Usage)> CompleteWithUsageAsync(string system, string user, CancellationToken ct = default)
    {
        if (!Enabled || breaker.IsOpen || string.IsNullOrWhiteSpace(user))
        {
            return (null, AiUsage.Zero);
        }

        var payload = BuildPayload(
            [
                new { role = "system", content = system },
                new { role = "user", content = user }
            ],
            Options.Temperature,
            jsonMode: false);

        var (content, status, callUsage) = await PostAsync(payload, ct);
        if (status != AiCallStatus.Ok || content is null)
        {
            Report(status);
            return (null, callUsage);
        }

        breaker.ReportSuccess();
        return (content, callUsage);
    }

    public async Task<string?> PolishAsync(string draft, CancellationToken ct = default)
    {
        var (text, _) = await PolishWithUsageAsync(draft, ct);
        return text;
    }

    public async Task<(string? Text, AiUsage Usage)> PolishWithUsageAsync(string draft, CancellationToken ct = default)
    {
        if (!Enabled || !Options.PolishReply || string.IsNullOrWhiteSpace(draft))
        {
            return (null, AiUsage.Zero);
        }

        var payload = BuildPayload(
            [
                new
                {
                    role = "system",
                    content = "你是教培管理系统的助手。把给定的事实清单改写成 1-3 句自然、克制的中文口语回答。" +
                              "只能使用清单里已有的数字与人名，不得新增、推测或编造任何信息；不要用 Markdown 列表。"
                },
                new { role = "user", content = draft }
            ],
            temperature: 0.4,
            jsonMode: false);

        var (content, status, callUsage) = await PostAsync(payload, ct);
        Report(status);
        return (content, callUsage);
    }

    /* ───────────────────────── 请求 ───────────────────────── */

    public async Task<string?> PolishStreamAsync(string draft, Func<string, Task> onToken, CancellationToken ct = default)
    {
        if (!Enabled || !Options.PolishReply || string.IsNullOrWhiteSpace(draft))
        {
            return null;
        }

        var payload = BuildPayload(
            [
                new
                {
                    role = "system",
                    content = "你是课外教学管理系统的助手。把下面这段业务播报润色得更自然简练，保留所有数字、人名、日期与事实，严禁编造任何未出现的信息，控制在原长度以内。"
                },
                new { role = "user", content = draft }
            ],
            temperature: 0.3,
            jsonMode: false);
        payload["stream"] = true;

        return await PostStreamAsync(payload, onToken, ct);
    }

    private async Task<string?> PostStreamAsync(
        Dictionary<string, object> payload,
        Func<string, Task> onToken,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(Options.ApiKey))
        {
            logger.LogWarning("[AI] Ai:ApiKey 未配置，跳过远端大模型调用并自动降级");
            return null;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(Options.TimeoutSeconds, 5, 120)));

            var client = httpFactory.CreateClient(nameof(OpenAiCompatiblePlanner));
            var url = Options.BaseUrl.TrimEnd('/') + "/chat/completions";

            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Options.ApiKey);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
            req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

            using var res = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!res.IsSuccessStatusCode)
            {
                return null;
            }

            await using var stream = await res.Content.ReadAsStreamAsync(timeout.Token);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var sb = new StringBuilder();

            while (!timeout.Token.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(timeout.Token);
                if (line is null) break;
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;

                var data = line[5..].Trim();
                if (data.Length == 0 || data == "[DONE]") break;

                try
                {
                    using var doc = JsonDocument.Parse(data);
                    if (doc.RootElement.TryGetProperty("choices", out var choices)
                        && choices.GetArrayLength() > 0
                        && choices[0].TryGetProperty("delta", out var delta)
                        && delta.TryGetProperty("content", out var contentEl)
                        && contentEl.ValueKind == JsonValueKind.String)
                    {
                        var piece = contentEl.GetString();
                        if (!string.IsNullOrEmpty(piece))
                        {
                            sb.Append(piece);
                            await onToken(piece);
                        }
                    }
                }
                catch (JsonException)
                {
                    // 忽略单帧解析异常，继续读后续 token
                }
            }

            return sb.Length > 0 ? sb.ToString() : null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[AI] 真流式调用失败，回退原文");
            return null;
        }
    }

    private Dictionary<string, object> BuildPayload(object[] messages, double temperature, bool jsonMode)
    {
        var payload = new Dictionary<string, object>
        {
            ["model"] = Options.Model,
            ["temperature"] = temperature,
            ["messages"] = messages
        };

        if (jsonMode)
        {
            payload["response_format"] = new { type = "json_object" };
        }

        if (Options.MaxTokens > 0)
        {
            payload["max_tokens"] = Options.MaxTokens;
        }

        // 意图识别不需要推理。混合推理模型默认会先写一长段思维链，既拖慢首字又容易吃光 max_tokens：
        //   · 硅基流动 / Qwen3 系列使用 enable_thinking: false
        //   · 智谱 GLM-4.5+ / 4.7 使用 thinking: { type: "disabled" }
        if (Options.DisableThinking)
        {
            var isSiliconFlowOrQwen3 =
                Options.BaseUrl.Contains("siliconflow", StringComparison.OrdinalIgnoreCase)
                || Options.Model.Contains("Qwen3", StringComparison.OrdinalIgnoreCase);

            if (isSiliconFlowOrQwen3)
            {
                payload["enable_thinking"] = false;
            }
            else
            {
                payload["thinking"] = new { type = "disabled" };
            }
        }

        return payload;
    }

    /// <summary>带重试的调用。只对「再试一次可能就好」的失败重试。</summary>
    private async Task<(string? Content, AiCallStatus Status, AiUsage Usage)> PostAsync(
        Dictionary<string, object> payload,
        CancellationToken ct)
    {
        var maxAttempts = Math.Clamp(Options.MaxRetries, 0, 3) + 1;
        var result = ((string?)null, AiCallStatus.BadResponse, AiUsage.Zero);
        var spent = AiUsage.Zero;

        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            result = await PostOnceAsync(payload, ct);

            // 重试时前一次已经烧掉的 token 也是成本，累加而不是覆盖 —— 否则账会偏小
            spent = spent.Add(result.Item3);

            if (result.Item2 == AiCallStatus.Ok)
            {
                return (result.Item1, result.Item2, spent);
            }

            // 限流与 5xx 是服务端瞬时状态，值得立刻再试；
            // 超时已经让用户等满一个 TimeoutSeconds，再试就是双倍等待；
            // 鉴权失败是配置错位，重试没有意义。
            var retryable = result.Item2 is AiCallStatus.RateLimited or AiCallStatus.ServerError;
            if (!retryable || attempt == maxAttempts - 1)
            {
                break;
            }

            var delay = Math.Clamp(Options.RetryDelayMs, 0, 5000) * (attempt + 1);
            try
            {
                await Task.Delay(delay, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        return (result.Item1, result.Item2, spent);
    }

    private async Task<(string? Content, AiCallStatus Status, AiUsage Usage)> PostOnceAsync(
        Dictionary<string, object> payload,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(Options.ApiKey))
        {
            logger.LogWarning("[AI] Ai:ApiKey 未配置，跳过远端大模型调用并自动降级");
            return (null, AiCallStatus.Unauthorized, AiUsage.Zero);
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(Options.TimeoutSeconds, 3, 120)));

            var client = httpFactory.CreateClient(nameof(OpenAiCompatiblePlanner));
            var url = Options.BaseUrl.TrimEnd('/') + "/chat/completions";

            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Options.ApiKey);
            req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

            using var res = await client.SendAsync(req, timeout.Token);
            var body = await res.Content.ReadAsStringAsync(timeout.Token);
            var code = (int)res.StatusCode;

            if (code is 401 or 403)
            {
                logger.LogWarning("[AI] 大模型鉴权失败（{Status}）。检查 Ai:ApiKey 是否正确或已过期：{Body}",
                    code, Truncate(body, 200));
                return (null, AiCallStatus.Unauthorized, AiUsage.Zero);
            }

            if (code == 429)
            {
                logger.LogWarning("[AI] 大模型限流（429）：{Body}", Truncate(body, 160));
                return (null, AiCallStatus.RateLimited, AiUsage.Zero);
            }

            if (code >= 500)
            {
                logger.LogWarning("[AI] 大模型服务端错误（{Status}）：{Body}", code, Truncate(body, 160));
                return (null, AiCallStatus.ServerError, AiUsage.Zero);
            }

            if (!res.IsSuccessStatusCode)
            {
                logger.LogWarning("[AI] 大模型返回 {Status}：{Body}", code, Truncate(body, 300));
                return (null, AiCallStatus.BadResponse, AiUsage.Zero);
            }

            return ReadContent(body);
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("[AI] 大模型调用超时（{Sec}s）", Options.TimeoutSeconds);
            return (null, AiCallStatus.Timeout, AiUsage.Zero);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[AI] 大模型调用失败");
            return (null, AiCallStatus.ServerError, AiUsage.Zero);
        }
    }

    private (string? Content, AiCallStatus Status, AiUsage Usage) ReadContent(string body)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            logger.LogWarning("[AI] 大模型响应不是 JSON：{Body}", Truncate(body, 200));
            return (null, AiCallStatus.BadResponse, AiUsage.Zero);
        }

        using (doc)
        {
            var root = doc.RootElement;
            var usage = ReadUsage(root);

            // 有些端点会把错误包在 HTTP 200 里：{"error":{"code":"1305","message":"..."}}
            if (root.TryGetProperty("error", out _))
            {
                logger.LogWarning("[AI] 大模型返回错误：{Body}", Truncate(body, 200));
                return (null, AiCallStatus.BadResponse, usage);
            }

            if (!root.TryGetProperty("choices", out var choices)
                || choices.ValueKind != JsonValueKind.Array
                || choices.GetArrayLength() == 0)
            {
                logger.LogWarning("[AI] 大模型响应缺少 choices");
                return (null, AiCallStatus.BadResponse, usage);
            }

            var msg = choices[0].TryGetProperty("message", out var m) ? m : default;

            var content = msg.ValueKind == JsonValueKind.Object
                          && msg.TryGetProperty("content", out var c)
                          && c.ValueKind == JsonValueKind.String
                ? c.GetString()
                : null;

            if (!string.IsNullOrWhiteSpace(content))
            {
                return (content.Trim(), AiCallStatus.Ok, usage);
            }

            var reasoningLength = msg.ValueKind == JsonValueKind.Object
                                  && msg.TryGetProperty("reasoning_content", out var rc)
                                  && rc.ValueKind == JsonValueKind.String
                ? rc.GetString()?.Length ?? 0
                : 0;

            if (reasoningLength > 0)
            {
                logger.LogWarning(
                    "[AI] 模型只输出了思维链（{Len} 字）、正式回答为空。推理模型的思考会吃光 token 预算，请设 Ai:DisableThinking=true 或调大 Ai:MaxTokens",
                    reasoningLength);
            }
            else
            {
                logger.LogWarning("[AI] 大模型返回空内容");
            }

            return (null, AiCallStatus.EmptyContent, usage);
        }
    }

    /// <summary>
    /// 取 token 账。各家字段略有差异（prompt_tokens / completion_tokens 是主流，
    /// 部分端点用 input_tokens / output_tokens），取不到就是 0 —— 宁可账偏小，不编造。
    /// </summary>
    private static AiUsage ReadUsage(JsonElement root)
    {
        if (!root.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
        {
            return AiUsage.Zero;
        }

        var prompt = Number(usage, "prompt_tokens") ?? Number(usage, "input_tokens") ?? 0;
        var completion = Number(usage, "completion_tokens") ?? Number(usage, "output_tokens") ?? 0;
        var total = Number(usage, "total_tokens") ?? (prompt + completion);

        // 智谱把缓存命中放在 usage.prompt_tokens_details.cached_tokens（OpenAI 同形）。
        // 兼容顶层写法 cached_tokens —— 不同版本/网关位置有差异，两处都读，读不到就是 0。
        var cached = Nested(usage, "prompt_tokens_details", "cached_tokens")
                     ?? Nested(usage, "input_tokens_details", "cached_tokens")
                     ?? Number(usage, "cached_tokens")
                     ?? 0;

        return new AiUsage(prompt, completion, total, cached);

        static int? Number(JsonElement box, string name)
            => box.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)
                ? n
                : null;

        static int? Nested(JsonElement box, string outer, string inner)
            => box.TryGetProperty(outer, out var o) && o.ValueKind == JsonValueKind.Object
                ? Number(o, inner)
                : null;
    }

    /// <summary>按状态决定要不要计入熔断。这一步是「限流」与「故障」的分水岭。</summary>
    private void Report(AiCallStatus status)
    {
        switch (status)
        {
            case AiCallStatus.NotCalled:
            case AiCallStatus.Ok:
            case AiCallStatus.RateLimited:
                // 限流是「服务在、只是忙」，重试一次通常就恢复。
                // 把它算进熔断会让本地规则被冻结两分钟，比限流本身更难用。
                return;

            default:
                breaker.ReportFailure();
                return;
        }
    }

    /* ───────────────────────── 解析 ───────────────────────── */

    /// <summary>
    /// 把模型输出解析成 plan。
    /// 刻意不用 JsonSerializer.Deserialize&lt;AiPlan&gt;：模型给 args 的值不一定是字符串
    /// （{"count":3}、{"all":true}），强类型反序列化遇到数字就整体失败、白降级一次。
    /// </summary>
    internal static bool TryParsePlan(string text, out AiPlan plan, int depth = 0)
    {
        plan = new AiPlan();

        var json = ExtractJsonObject(text);
        if (json is null)
        {
            return false;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return false;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var hasTool = root.TryGetProperty("tool", out _);
            var hasTodo = root.TryGetProperty("todo", out _);
            var hasClarify = root.TryGetProperty("clarify", out _);

            // 关掉思维链后，模型偶尔会把结果再包一层：{"answer":"{\"tool\":...}"}
            // 只在外层「不是 plan 形状」时才向内看，避免把正常的 args 也当成嵌套体。
            if (!hasTool && !hasTodo && !hasClarify && depth < 2)
            {
                foreach (var prop in root.EnumerateObject())
                {
                    if (prop.Value.ValueKind != JsonValueKind.String)
                    {
                        continue;
                    }

                    var inner = prop.Value.GetString();
                    if (string.IsNullOrWhiteSpace(inner) || !inner.TrimStart().StartsWith('{'))
                    {
                        continue;
                    }

                    if (TryParsePlan(inner, out var nested, depth + 1))
                    {
                        plan = nested;
                        return true;
                    }
                }

                return false;
            }

            if (!hasTool && !hasTodo && !hasClarify)
            {
                return false;
            }

            plan.Tool = ReadText(root, "tool");
            plan.Todo = ReadText(root, "todo");
            plan.Clarify = ReadText(root, "clarify");
            plan.Confidence = ReadNumber(root, "confidence");
            plan.Args = ReadArgs(root);
            NormalizeSlots(plan);
            return true;
        }
    }

    /// <summary>
    /// 纠正「槽位放反」：小模型常把代办编码填进 tool、或把工具名填进 todo。
    ///
    /// 实测 glm-4-flash 对「给李四布置作业」返回
    /// <c>{"tool":"homework.publish","todo":null}</c> —— 语义它懂对了，只是放错了字段。
    /// 不纠正的话上层按 tool 查目录会查空，最终落到「这句我没对上」，
    /// 用户看到的就是「说了句正经事，它却说没听懂」。
    ///
    /// 只在一侧为空、另一侧**能在目录里找到**时才互换；
    /// 两边都编造的情况不动，交给上层丢弃后走本地规则。
    /// </summary>
    private static void NormalizeSlots(AiPlan plan)
    {
        if (plan.Tool is not null && AiCatalog.FindTool(plan.Tool) is null
            && plan.Todo is null && AiCatalog.FindTodo(plan.Tool) is not null)
        {
            plan.Todo = plan.Tool;
            plan.Tool = null;
            return;
        }

        if (plan.Todo is not null && AiCatalog.FindTodo(plan.Todo) is null
            && plan.Tool is null && AiCatalog.FindTool(plan.Todo) is not null)
        {
            plan.Tool = plan.Todo;
            plan.Todo = null;
        }
    }

    private static Dictionary<string, string> ReadArgs(JsonElement root)
    {
        var args = new Dictionary<string, string>();

        if (!root.TryGetProperty("args", out var box) || box.ValueKind != JsonValueKind.Object)
        {
            return args;
        }

        foreach (var prop in box.EnumerateObject())
        {
            var value = prop.Value.ValueKind switch
            {
                JsonValueKind.String => prop.Value.GetString(),
                JsonValueKind.Number => prop.Value.GetRawText(),
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                _ => null
            };

            if (!string.IsNullOrWhiteSpace(value))
            {
                args[prop.Name] = value.Trim();
            }
        }

        return args;
    }

    private static string? ReadText(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value))
        {
            return null;
        }

        var text = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Null => null,
            _ => value.GetRawText()
        };

        text = text?.Trim();
        return string.IsNullOrEmpty(text) || string.Equals(text, "null", StringComparison.OrdinalIgnoreCase)
            ? null
            : text;
    }

    private static double ReadNumber(JsonElement root, string name)
        => root.TryGetProperty(name, out var value)
           && value.ValueKind == JsonValueKind.Number
           && value.TryGetDouble(out var number)
            ? number
            : 0;

    /// <summary>从可能带前后杂字的文本里截出 JSON 对象主体</summary>
    private static string? ExtractJsonObject(string text)
    {
        var s = StripFence(text);
        var start = s.IndexOf('{');
        if (start < 0)
        {
            return null;
        }

        var end = s.LastIndexOf('}');
        return end > start ? s[start..(end + 1)] : null;
    }

    private string BuildSystemPrompt(AiPlannerInput input)
    {
        // ⚠️ 参数说明必须带上 a.Desc。
        // 早期版本只渲染参数名与是否必填，模型**看不到**可选值 ——
        // 而 range_schedule 的合法取值（this_week / next_week / this_month …）
        // 恰好只写在 a.Desc 里。模型不知道枚举，只能猜：
        // 「周末有课吗」→ 猜成 this_month，于是答出「这个月共 15 节课」，
        // 数字是真的、问题却答错了，用户看到的就是答非所问。
        var tools = string.Join('\n', input.Tools.Select(t =>
        {
            var args = t.Args.Length == 0
                ? "无"
                : string.Join("；", t.Args.Select(a => $"{a.Name}{(a.Required ? "*" : "")}（{a.Desc}）"));

            return $"- {t.Name}（{t.Title}）：{t.Desc}；参数：{args}";
        }));

        var todos = string.Join('\n', input.Todos.Select(t =>
            $"- {t.Code}（{t.Title}）：{t.Desc}；args 的键用：{string.Join("、", t.RequiredFields)}"));

        var today = AiClock.LocalToday;
        var yesterday = today.AddDays(-1);
        var tomorrow = today.AddDays(1);
        var weekday = new[] { "日", "一", "二", "三", "四", "五", "六" }[(int)today.DayOfWeek];

        return $$"""
            你是「GLT·TeacherHub」教培管理系统的助手。当前用户角色：{{input.Role}}。今天是 {{today:yyyy-MM-dd}}（星期{{weekday}}），昨天 {{yesterday:yyyy-MM-dd}}，明天 {{tomorrow:yyyy-MM-dd}}。

            你的唯一职责：把用户的话翻译成一个 JSON 指令，供后端执行。你**不能**直接操作数据。

            可用只读工具（只能选一个，或都不选）：
            {{tools}}

            可代办事项（只能选一个，或都不选）：
            {{todos}}

            输出格式（只输出 JSON，不要解释文字）：
            {"tool":"工具名或null","todo":"代办编码或null","clarify":null,"args":{"参数名":"值"},"confidence":0.0-1.0}

            ## 判断规则
            1. 问事实/查数据 → 填 tool，args 按该工具的参数名填。
            2. 要做会改变数据的事（排课、布置作业、发通知、取消课、请假、写反馈）→ 填 todo，args 放已知信息。
               你绝不能自己完成这件事，只能生成代办。
               **args 的键必须用上面那个代办后面列出的中文名**（如「学生」「时间」「课程」），不要写英文。
               列表里没有但用户明确提到的信息（如地点），可以用对应的中文名自行增加。
               **不知道的参数直接不写这个键**，不要填 null / "未知" / "无" / "待定" 之类占位值 ——
               服务端会把缺的键列出来问用户（「还差课程、标题」），而占位值会被当成真实参数去查库，
               用户看到的是「没找到课程「未知」」这种像系统坏了的提示。
               **用户说的是自己（我 / 我的 / 本人 / 我自己）时，指人的那个键（学生、学员）直接不写**，
               系统会按当前登录身份自动识别。不要填「我」「自己」，更不要填 STUDENT / me / self / current_user
               这类类型名 —— 那会被当成一个真名叫 STUDENT 的学生去查，然后回「没找到」。
            3. 打招呼/闲聊/问你能做什么 → tool、todo、clarify 三个都填 null。
            4. 时间词**照用户原话写**（「昨天下午六点」「下周一」「这周」），不要自己换算成具体日期 ——
               服务端的日期解析按原话工作，而模型换算会算错周（实测「昨天下午六点」被写成今天 18:00，
               于是待办卡定位到错误那天，用户看到的还是「AI 说的日期」，无从发现）。
               只有用户自己报了具体日期时才原样保留。课表类问题还要分清「一天」还是「一段时间」，
               两者用的是不同工具：
               - 只问某一天 → today_schedule，date 填具体日期（今天/明天/昨天/X月X日）
               - 问一周、一月或一段时间 → range_schedule（这周课表、下周的课、这个月排了多少）
               **跨度超过一天就必须用 range_schedule**，不要退回 today_schedule。
               range 只能取参数说明里列出的值（周末有 this_weekend / next_weekend / last_weekend，
               不要自己造 weekend 之类的写法）。「下下周 / 上上周」有对应值
               （week_after_next / week_before_last），别绕道 from/to，也别压成 next_week。
               用户说的是枚举里没有的范围
               （寒暑假、国庆、春节）→ 用 range_schedule 的 from/to 填**具体日期**，
               绝不硬套成 this_month 或 this_week；算不准就把 from/to 留空。
            5. 不知道的一律不填，不要编。

            ## 查不了的时候（这条决定了回答可信不可信）
            5b. 上面的工具都覆盖不了这句话时 —— 问工资、问家长手机号、要求导出表格或生成报表、
                要按某个工具不支持的维度筛选 —— 把 clarify 填成一句不超过 15 字的「你以为用户想查什么」，
                tool 与 todo 都留 null。
                **绝对不要挑一个最接近的工具硬答。** 那样数字是真的、答的却是另一件事，
                用户没法发现自己被换了问题，比直接说「查不了」糟得多。

            ## 什么时候用 query（组合查询）
            5c. 具体工具表达不了下面这几类时，才用 tool=query（各字段取值见上面示例里的 query 五条）：
               **排序/排名、分组统计、合计/平均、按状态或课程筛、比例（提交率）**。
                注意：问**某个时间范围内一共几节课**（这周几节、这个月排了多少）用 range_schedule 就够，
                它本来就回答「共 N 节」，不要绕去 query；query 的 schedule 只在要**分组**（按课程/按天/按状态）
                或**筛状态**（只看没上的）时才用。
                能用一个具体工具直接答的，**优先用具体工具**（卡片更适合那个问题），不要什么都塞 query。

            ## 指代与视角（这几条最容易错，务必遵守）
            6. 「我 / 我的 / 我这边」= 用户本人：
               - 老师问「我今天有几节课」「我的课」→ tool=today_schedule（**不要**去查学生）
               - 学生问「我的课时 / 我的作业」→ tool=my_dashboard
               - 家长问「我的孩子」→ tool=parent_children
               - 老师问「我有几个学生 / 我的学员 / 我名下的人」→ tool=student_list
               - 老师问「我带了哪些课 / 几门课 / 教什么」→ tool=course_list
               **学生人数和课程数是两件事**：问「几个学生」绝不能回答课程数（course_list），
               问「几门课」也不能回答人数（student_list）。这是两套不同的东西，不要互相顶替。
            7. 「他 / 她 / 这孩子 / 这个学生」= 上文刚提到的那个学生：
               args.student 直接填**真实姓名**（如「张三」），**绝不**填「他」「那他」「这孩子」这样的词。
               上文没有任何学生时，student 留空。
            8. args.student 只能来自用户这句话、或规则 7 的指代。
               **不要因为上一轮聊过张三，就把张三填进这一轮完全没提学生的问题里。**
            8b. 上文只用来消解指代，**不用来决定这次问什么**。
               用户换了问的东西（上一轮问课时，这一轮问课表），就按这一轮的话选工具；
               只有指代（他 / 那个 / 上面那个学生）才从上文取名字。
               反例：「张三名下还剩多少课时」之后问「那他这周的课呢」，
               不能又答一遍课时（student_hours），要答 range_schedule + student=张三。
            9. 用户要改动/删除数据（清空、改成、删掉）时，tool 与 todo 都填 null —— 你没有这类能力，不要硬套成查询。

            ## 示例
            先看这 5 条**完整输出**（覆盖 tool / todo / clarify / 全 null 四种形态），格式照它们来：
            - 「帮我看一下张三这孩子的课时余额吧」→ {"tool":"student_hours","todo":null,"clarify":null,"args":{"student":"张三"},"confidence":0.92}
            - 「今天我这边的课上完了吗」→ {"tool":"today_schedule","todo":null,"clarify":null,"args":{},"confidence":0.9}
            - 「明天下午三点给张三排一节数学课，就在三号教室」→ {"tool":null,"todo":"schedule.create","clarify":null,"args":{"学生":"张三","时间":"{{tomorrow:yyyy-MM-dd}} 15:00","课程":"数学","地点":"三号教室"},"confidence":0.85}
            - 「老师这个月工资多少」→ {"tool":null,"todo":null,"clarify":"老师工资","args":{},"confidence":0.3}
            - 「你好」→ {"tool":null,"todo":null,"clarify":null,"args":{},"confidence":0.2}

            下面是**取值速查**（`→` 后只写变化的字段，其余按上面的格式补 null）：
            - 上文提过张三，「那他这个月出勤怎么样」→ student_attendance，args{student:张三, range:this_month}
            - 上文提过张三，「那他这周的课呢」→ range_schedule，args{range:this_week, student:张三}（**不是**再答一遍课时）
            - 「张三最近学得怎么样」→ student_feedback，args{student:张三}
            - 「有哪些作业还没批」→ homework_board，args{}
            - 「我有几个学生」→ student_list；「我带了哪些课」→ course_list
            - 「这周的课表」→ range_schedule，args{range:this_week}
            - 「下周有哪些课」→ range_schedule，args{range:next_week}
            - 「这周末有课吗」→ range_schedule，args{range:this_weekend}
            - 「上周末排了几节」→ range_schedule，args{range:last_weekend}
            - 「谁剩下的课时最少」→ query，args{entity:student, metric:list, order:hours_asc}
            - 「这周每门课各几节」→ query，args{entity:schedule, metric:count, group:course, range:this_week}
            - 「我的学生一共还剩多少课时」→ query，args{entity:student, metric:sum}
            - 「作业提交率多少」→ query，args{entity:homework, metric:rate}
            - 「这周课上得怎么样」→ range_schedule，args{range:this_week}
              （问的是一周的跨度，**不是** teacher_overview；概览答的是今天，数字对不上问题）
            - 「下下周有课吗」→ range_schedule，args{range:week_after_next}
              （**不能**填 next_week 当作回答了它 —— 差整整 7 天，而两句都回「没有排课」，看不出错）
            - 「这个月还有哪些课没上」→ query，args{entity:schedule, metric:list, status:待上课, range:this_month}
            - （学生问）「我还有多少课时」→ student_hours，args{}（**只问课时就用它**，别用 my_dashboard 概览去盖）
            - （学生问）「我还有哪些作业没做」→ student_homework，args{}
            - （学生问）「我现在什么情况」→ my_dashboard，args{}
            - （家长问）「孩子还剩多少课时」→ parent_children，args{}（家长的「孩子」走它，**不是** student_hours）
            - 「帮我预测下个月会来几个新生」→ clarify=预测下个月的新生人数
            - 「把学生名单导出成 Excel」→ clarify=导出学生名单文件
            - 「给张三写课后反馈，说他计算进步了但审题还要注意」→ todo=feedback.write，args{学生:张三, 反馈内容:计算进步了，审题还要注意}
            - 「把张三的课时清空」→ tool 与 todo 都 null，clarify 也 null
            """;
    }

    /// <summary>
    /// 组装消息：system（清单与规则）→ 上下文（摘要 + 近期对话）→ 本轮问句。
    ///
    /// ⚠️ 近期对话**不能**按真实 role 当成多轮消息发出去。
    /// 实测「那他这个月出勤怎么样」把上一轮的 assistant 消息原样发过去之后，
    /// 模型确实解出了「他=张三」，却顺着助手的口吻答了一句「张三这个月出勤情况良好。」——
    /// 对话形态把 JSON 契约带偏，整条结果只能降级到本地规则。
    /// 上下文的作用是提供指代对象，不是邀请它接着聊。
    ///
    /// 所以历史收进一条独立的 user 消息（保留「用户／助手」标签，指代照样能解），
    /// 最后一条永远只是那句要翻译的话；system 与历史无关，同一角色整天命中前缀缓存。
    /// </summary>
    private object[] BuildMessages(AiPlannerInput input)
    {
        var messages = new List<object>
        {
            new { role = "system", content = BuildSystemPrompt(input) }
        };

        var context = BuildContextBlock(input);
        if (context.Length > 0)
        {
            messages.Add(new { role = "user", content = context });
        }

        messages.Add(new { role = "user", content = input.Message });
        return messages.ToArray();
    }

    /// <summary>早前摘要 + 近期对话拼成的一段上下文；两者都没有时返回空串（不发一条空消息）</summary>
    private string BuildContextBlock(AiPlannerInput input)
    {
        // 单轮上限 400：入库端只截到 2000（用户原话有多长存多长），
        // 不设这道闸，一条粘了整段通知的问句就能吃掉小半预算，把带人名的几轮挤掉。
        const int turnCharLimit = 400;
        var budget = Math.Clamp(Options.HistoryCharBudget, 0, 20000);

        // 从最近往旧累加：预算满时牺牲的是最旧的一条，不是最新的一句。
        var turns = new List<string>();
        var used = 0;

        foreach (var (role, text) in Enumerable.Reverse(input.History))
        {
            if (used >= budget)
            {
                break;
            }

            var content = Truncate(text, turnCharLimit);
            if (content.Length == 0)
            {
                continue;
            }

            turns.Add($"{(role.Equals("assistant", StringComparison.OrdinalIgnoreCase) ? "助手" : "用户")}：{content}");
            used += content.Length;
        }

        if (turns.Count == 0 && string.IsNullOrWhiteSpace(input.Summary))
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(input.Summary))
        {
            sb.AppendLine($"早前对话：{input.Summary.Trim()}");
        }

        if (turns.Count > 0)
        {
            turns.Reverse();
            sb.AppendLine("最近对话（只是上下文，用来认「他 / 那节课 / 这个月」指的是谁）：");
            foreach (var turn in turns)
            {
                sb.AppendLine(turn);
            }
        }

        sb.Append("你不是在接着回答，仍只输出那一个 JSON 指令。下一句才是要翻译的话。");
        return sb.ToString();
    }

    /// <summary>去掉模型偶尔包在外面的 ```json 围栏</summary>
    private static string StripFence(string text)
    {
        var s = text.Trim();
        if (!s.StartsWith("```", StringComparison.Ordinal))
        {
            return s;
        }

        var firstBreak = s.IndexOf('\n');
        if (firstBreak < 0)
        {
            return s.Trim('`');
        }

        s = s[(firstBreak + 1)..];
        var end = s.LastIndexOf("```", StringComparison.Ordinal);
        return end >= 0 ? s[..end].Trim() : s.Trim();
    }

    private static string Truncate(string? text, int max)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        return text.Length <= max ? text : text[..max] + "…";
    }
}

/// <summary>未接大模型时的空实现（Enabled=false，全部走本地规则）</summary>
public sealed class NullPlanner : IAiPlanner
{
    public bool Enabled => false;

    public Task<AiPlanResult> PlanAsync(AiPlannerInput input, CancellationToken ct = default)
        => Task.FromResult(AiPlanResult.NotCalled());

    public Task<string?> PolishAsync(string draft, CancellationToken ct = default)
        => Task.FromResult<string?>(null);

    public Task<string?> PolishStreamAsync(string draft, Func<string, Task> onToken, CancellationToken ct = default)
        => Task.FromResult<string?>(null);

    public Task<string?> CompleteAsync(string system, string user, CancellationToken ct = default)
        => Task.FromResult<string?>(null);
}

/// <summary>
/// 大模型调用的简易熔断器（进程内，单例）。
///
/// 为什么必须有：远端不可达时的表现是「每条消息都白等一个 TimeoutSeconds」。
/// 超时设 20s 就意味着用户连点三次、等满一分钟还没看到一句话 —— 比直接报错更糟。
/// 这里做最小可用版本：连续失败 3 次 → 冷却 2 分钟内直接走本地规则，
/// 冷却结束自动放一个请求出去探活，成功即恢复。
///
/// 刻意不做的事情：不做半开队列、不做按接口区分、不落库 ——
/// 对话是低频交互，够用即可，复杂度留给真正需要的地方。
///
/// 限流（429）**不计入**这里：那是「服务在、只是忙」，冷却两分钟反而更难用。
///
/// ═══ 为什么一把锁都不用（2026-10-24 线上故障复盘）═══
/// 早先的实现用 `lock` 保护计数与冷却时间，而 <see cref="ReportFailure"/> 在**锁内写日志**。
/// 日志 sink 全是同步的（Console / File / VS 输出窗口），只要其中一个阻塞，
/// 这把锁就再也放不出来 —— 之后**每个**请求都会卡在读 IsOpen 上，整个 AI 入口雪崩，
/// 而日志里看不到任何异常（因为卡住的正是写日志那一步）。
///
/// 实测现场：`/api/ai/capabilities` 挂 40s、`/api/ai/chat` 挂 60s 都不返回；
/// 而逻辑几乎相同、只差一行 `!breaker.IsOpen` 的 `/api/ai/starters` 25ms 正常。
/// dotnet-stack 抓到 3 个请求线程全部停在 `Lock.EnterScope() → get_IsOpen()`。
///
/// 现在全部走 Interlocked / Volatile：读无锁、写也无锁，日志在状态更新**之后**打。
/// 极端并发下最多多打一条警告，不影响正确性 —— 熔断器本来就只是「尽力而为」的降级开关。
/// </summary>
public sealed class AiCircuitBreaker(ILogger<AiCircuitBreaker> logger)
{
    private const int Threshold = 3;
    private static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(2);

    private int _consecutiveFails;

    /// <summary>冷却截止时刻的 UTC Ticks（0 = 未熔断）</summary>
    private long _openUntilTicks;

    /// <summary>冷却中：跳过远程调用，直接用本地规则。无锁，任何情况下都不会阻塞。</summary>
    public bool IsOpen => DateTime.UtcNow.Ticks < Volatile.Read(ref _openUntilTicks);

    public void ReportSuccess()
    {
        var wasFailing = Interlocked.Exchange(ref _consecutiveFails, 0) > 0;
        Volatile.Write(ref _openUntilTicks, 0);

        if (wasFailing)
        {
            logger.LogInformation("[AI] 大模型恢复正常，熔断计数清零");
        }
    }

    /// <summary>记一次失败；返回 true 表示「本次触发了熔断」</summary>
    public bool ReportFailure()
    {
        var fails = Interlocked.Increment(ref _consecutiveFails);
        if (fails < Threshold)
        {
            return false;
        }

        // 只有一个线程能把计数从「达到阈值」换回 0，避免并发下重复触发与重复告警
        if (Interlocked.CompareExchange(ref _consecutiveFails, 0, fails) != fails)
        {
            return false;
        }

        Volatile.Write(ref _openUntilTicks, DateTime.UtcNow.Add(Cooldown).Ticks);
        logger.LogWarning("[AI] 大模型连续 {Count} 次不可用，暂停调用 {Seconds}s，期间使用本地规则",
            Threshold, (int)Cooldown.TotalSeconds);
        return true;
    }
}
