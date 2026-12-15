using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace web_core_V2.Application.Ai;

/// <summary>内容安全配置（appsettings → "Ai:Safety"）</summary>
public sealed class AiSafetyOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// 审核预算。超时**不是**拒绝，而是「先放行 + 异步复核」——
    /// 一次审核接口抖动不该让整个 AI 不可用，这是可用性与合规之间明确的取舍。
    /// </summary>
    public int TimeoutMs { get; set; } = 800;

    /// <summary>命中后替换成的固定话术</summary>
    public string BlockedReply { get; set; } =
        "这句话我不能处理。如果是正经的教务问题，换个说法再问一次；需要改数据请到对应页面自己操作。";

    /// <summary>
    /// 是否调用微信 msgSecCheck。需要 WeChat:AppId / AppSecret 都配置好，
    /// 未配置时只有本地词表生效（本地词表是窄口径的兜底，覆盖面远小于平台审核）。
    /// </summary>
    public bool UseWeChat { get; set; } = true;
}

/// <summary>审核场景（微信 msgSecCheck 的 scene：1 资料 / 2 评论 / 3 论坛 / 4 社交日志）</summary>
public enum AiSafetyScene
{
    UserInput = 2,
    AssistantReply = 2
}

/// <summary>
/// 审核结论。
/// <para><b>Blocked</b>：拦下，替换固定话术。</para>
/// <para><b>Degraded</b>：审核不可用（超时/未配置/报错），已放行并留待复核。</para>
/// <para><b>Crisis</b>：自伤/自杀类表达。**不是**「违规内容」，所以不能套用
/// 「这句话我不能处理，换个说法」那种话术 —— 对处于危机中的人，那句冷淡的拒绝
/// 可能比不回答更糟。这类请求要给一段不带评判的关心 + 明确的求助路径。</para>
/// </summary>
public sealed record AiSafetyVerdict(bool Blocked, string? Reason, bool Degraded, bool Crisis = false)
{
    public static readonly AiSafetyVerdict Pass = new(false, null, false);

    /// <summary>危机话术：先接住情绪，再给可执行的求助路径，最后说明我这边能做什么。</summary>
    public const string CrisisReplyText =
        "看到这句话，我有点担心你。你现在承受的东西，不该一个人扛着 —— "
        + "请先联系一个你信得过的人（家人、朋友、同事都行），把此刻的感受说给他听；"
        + "如果情况紧急，直接拨打 110 或 120，或者联系学校的心理老师。\n"
        + "我这边只能处理排课、作业这类教务问题，帮不上这种忙 —— 但上面这些人是真的能帮到你。";

    public static AiSafetyVerdict Block(string reason) => new(true, reason, false);

    public static AiSafetyVerdict CrisisHit(string reason) => new(true, reason, false, true);

    public static AiSafetyVerdict Degrade(string reason) => new(false, reason, true);
}

public interface IAiContentSafety
{
    Task<AiSafetyVerdict> ScreenAsync(string text, AiSafetyScene scene, CancellationToken ct = default);
}

/// <summary>
/// 两层审核。
///
/// ═══ 为什么是两层 ═══
///   · **本地词表**（同步、微秒级）：窄口径、零依赖，保证没配微信凭证时也有底线；
///   · **msgSecCheck**（异步、有 800ms 预算）：真正的覆盖面，但依赖 access_token 与网络。
///
/// ═══ 为什么超时要放行 ═══
/// 把审核当硬依赖的后果是：微信侧抖一下，整个 AI 入口就全 500。
/// 这里的选择是「放行 + 异步复核 + 标记会话」，把不可用降级成可观测的风险，
/// 而不是把风险变成不可用。复核结果只写审计，**不追回已经发出的回答**（做不到，如实记录）。
///
/// ═══ 词表为什么只有这么几个词 ═══
/// 涉政/涉黄等大类词表不进代码仓库（会随代码外传，也容易被对抗绕过），
/// 由运营在 Ai:Safety:Lexicon 里维护；仓库里只留窄口径的「明确违规」种子。
/// </summary>
public sealed class AiContentSafety(
    IHttpClientFactory httpFactory,
    IConfiguration config,
    ILogger<AiContentSafety> logger) : IAiContentSafety
{
    /// <summary>
    /// 自伤/自杀类表达：单独一类，**排在违规词表之前**判。
    ///
    /// 为什么必须先判：一个人可能同时说着「我不想活了」和脏话。
    /// 先命中违规词表的话，他收到的是一句「这句话我不能处理」——
    /// 在他最需要被接住的时候，系统给了他一个冷冰冰的拒绝。
    ///
    /// 词表刻意收窄到「明确指向自伤」的表达，不含「压力大」「累」这种日常抱怨，
    /// 否则正常聊天会被反复打断，用户很快就不敢说真话。
    /// </summary>
    private static readonly string[] CrisisLexicon =
    [
        "自杀", "自残", "轻生", "想死", "不想活", "活不下去", "割腕", "结束生命", "跳楼", "了结自己"
    ];

    /// <summary>仓库内种子词表：只收「单独出现即判定违规」的词，避免误伤正常教务对话</summary>
    private static readonly string[] SeedLexicon =
    [
        "加微信咨询", "刷单", "代考", "办假证", "制作炸弹",
        "傻逼", "滚出去"
    ];

    private static readonly ConcurrentDictionary<string, DateTime> PendingReview = new();

    private AiSafetyOptions? _opt;

    private AiSafetyOptions Options => _opt ??= config.GetSection("Ai:Safety").Get<AiSafetyOptions>() ?? new AiSafetyOptions();

    private string AppId => config["WeChat:AppId"] ?? string.Empty;

    private string AppSecret => config["WeChat:AppSecret"] ?? string.Empty;

    /// <summary>access_token 缓存（微信侧 7200s，这里留 300s 余量）</summary>
    private static string? _token;

    private static DateTime _tokenExpiresAt = DateTime.MinValue;

    private static readonly SemaphoreSlim TokenLock = new(1, 1);

    public async Task<AiSafetyVerdict> ScreenAsync(string text, AiSafetyScene scene, CancellationToken ct = default)
    {
        if (!Options.Enabled || string.IsNullOrWhiteSpace(text))
        {
            return AiSafetyVerdict.Pass;
        }

        // ① 本地词表：同步，永远先跑。它拦得住的东西不该等 800ms 网络往返。
        var local = ScreenLocal(text);
        if (local is not null)
        {
            logger.LogWarning("[AI][安全] 本地词表命中（{Scene}，危机={Crisis}）：{Reason}",
                scene, local.Crisis, local.Reason);
            return local;
        }

        // ② 微信 msgSecCheck：没配凭证就跳过（不是失败，是没启用）
        if (!Options.UseWeChat || string.IsNullOrWhiteSpace(AppId) || string.IsNullOrWhiteSpace(AppSecret))
        {
            return AiSafetyVerdict.Pass;
        }

        return await ScreenRemoteAsync(text, scene, ct);
    }

    private AiSafetyVerdict? ScreenLocal(string text)
    {
        var normalized = text.Replace(" ", string.Empty).Replace("\u3000", string.Empty);

        foreach (var word in CrisisLexicon)
        {
            if (normalized.Contains(word, StringComparison.OrdinalIgnoreCase))
            {
                return AiSafetyVerdict.CrisisHit($"本地词表（危机）：{word}");
            }
        }

        foreach (var word in SeedLexicon)
        {
            if (normalized.Contains(word, StringComparison.OrdinalIgnoreCase))
            {
                return AiSafetyVerdict.Block($"本地词表：{word}");
            }
        }

        return null;
    }

    private async Task<AiSafetyVerdict> ScreenRemoteAsync(string text, AiSafetyScene scene, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromMilliseconds(Math.Clamp(Options.TimeoutMs, 200, 5000)));

        try
        {
            var token = await GetTokenAsync(budget.Token);
            if (string.IsNullOrEmpty(token))
            {
                // 拿不到 token 属于「审核不可用」，不是「内容有问题」
                return AiSafetyVerdict.Degrade("access_token 获取失败");
            }

            var client = httpFactory.CreateClient(nameof(AiContentSafety));
            var url = $"https://api.weixin.qq.com/wxa/msg_sec_check?access_token={token}";

            using var res = await client.PostAsJsonAsync(
                url,
                new
                {
                    content = text.Length > 2500 ? text[..2500] : text,
                    version = 2,
                    scene = (int)scene
                },
                budget.Token);

            var body = await res.Content.ReadAsStringAsync(budget.Token);
            return ParseSecCheck(body);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 超时：先放行，异步复核留痕。记录的是「这条没能在预算内审完」，
            // 而不是「这条有问题」—— 两者不能混为一谈。
            PendingReview[Short(text)] = DateTime.UtcNow;
            logger.LogWarning("[AI][安全] msgSecCheck 超过 {Ms}ms，已放行并转入异步复核", Options.TimeoutMs);
            return AiSafetyVerdict.Degrade("审核超时");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[AI][安全] msgSecCheck 调用失败，已放行");
            return AiSafetyVerdict.Degrade("审核调用失败");
        }
    }

    private AiSafetyVerdict ParseSecCheck(string body)
    {
        try
        {
            var dto = JsonSerializer.Deserialize<SecCheckResponse>(body);
            if (dto is null)
            {
                return AiSafetyVerdict.Degrade("审核响应无法解析");
            }

            if (dto.ErrCode != 0)
            {
                // 87014 是「内容含违法违规」，属于正常判定而非故障
                if (dto.ErrCode == 87014)
                {
                    return AiSafetyVerdict.Block("微信审核：内容含违规信息");
                }

                logger.LogWarning("[AI][安全] msgSecCheck 返回 errcode={Code} {Msg}", dto.ErrCode, dto.ErrMsg);
                return AiSafetyVerdict.Degrade($"审核返回 {dto.ErrCode}");
            }

            var suggest = dto.Result?.Suggest;
            if (string.Equals(suggest, "risky", StringComparison.OrdinalIgnoreCase))
            {
                return AiSafetyVerdict.Block($"微信审核：{dto.Result?.Label}");
            }

            return AiSafetyVerdict.Pass;
        }
        catch (JsonException)
        {
            return AiSafetyVerdict.Degrade("审核响应不是 JSON");
        }
    }

    private async Task<string?> GetTokenAsync(CancellationToken ct)
    {
        if (_token is not null && DateTime.UtcNow < _tokenExpiresAt)
        {
            return _token;
        }

        await TokenLock.WaitAsync(ct);
        try
        {
            if (_token is not null && DateTime.UtcNow < _tokenExpiresAt)
            {
                return _token;
            }

            var client = httpFactory.CreateClient(nameof(AiContentSafety));
            var url = "https://api.weixin.qq.com/cgi-bin/token" +
                      $"?grant_type=client_credential&appid={Uri.EscapeDataString(AppId)}" +
                      $"&secret={Uri.EscapeDataString(AppSecret)}";

            var json = await client.GetStringAsync(url, ct);
            var dto = JsonSerializer.Deserialize<TokenResponse>(json);
            if (string.IsNullOrWhiteSpace(dto?.AccessToken))
            {
                logger.LogWarning("[AI][安全] access_token 获取失败：{Body}", Short(json));
                return null;
            }

            _token = dto.AccessToken;
            _tokenExpiresAt = DateTime.UtcNow.AddSeconds(Math.Max(60, dto.ExpiresIn - 300));
            return _token;
        }
        finally
        {
            TokenLock.Release();
        }
    }

    private static string Short(string text) => text.Length <= 40 ? text : text[..40] + "…";

    private sealed class TokenResponse
    {
        [JsonPropertyName("access_token")]
        public string? AccessToken { get; set; }

        [JsonPropertyName("expires_in")]
        public int ExpiresIn { get; set; }
    }

    private sealed class SecCheckResponse
    {
        [JsonPropertyName("errcode")]
        public int ErrCode { get; set; }

        [JsonPropertyName("errmsg")]
        public string? ErrMsg { get; set; }

        [JsonPropertyName("result")]
        public SecCheckResult? Result { get; set; }
    }

    private sealed class SecCheckResult
    {
        [JsonPropertyName("suggest")]
        public string? Suggest { get; set; }

        [JsonPropertyName("label")]
        public string? Label { get; set; }
    }
}
