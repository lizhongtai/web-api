using SqlSugar;
using web_core_V2.Core.Common;
using web_core_V2.Core.Common.Exceptions;
using web_core_V2.Core.Domain.Constants;
using web_core_V2.Core.Domain.Entities;

namespace web_core_V2.Application.Ai;

/// <summary>一条用量流水（由 <see cref="AiChatService"/> 填，写库失败不影响回答）</summary>
public sealed class AiUsageRecord
{
    public string? ConversationKey { get; init; }

    public string? Role { get; init; }

    public string? ToolName { get; init; }

    public string? ActionCode { get; init; }

    public bool ActionExecuted { get; init; }

    public int IntentCount { get; init; } = 1;

    public int PlannerMs { get; init; }

    public AiUsage Usage { get; init; } = AiUsage.Zero;

    public bool LocalOnly { get; init; }

    /// <summary>model / local / local-fallback（见 <see cref="AiChatResult.Route"/>）</summary>
    public string? Route { get; init; }

    public string Outcome { get; init; } = "ok";

    public string? Note { get; init; }

    public string? Question { get; init; }
}

/// <summary>用量汇总（回答「昨天花了多少 / 哪个工具零命中 / 哪类问题最慢」）</summary>
public sealed class AiUsageSummaryDto
{
    public DateTime Date { get; set; }

    /// <summary>问答次数（不含确认执行 —— 执行不烧 token，混在一起会让平均耗时失真）</summary>
    public int Requests { get; set; }

    /// <summary>用户点「确认」并真正执行的次数</summary>
    public int Executions { get; set; }

    /// <summary>执行失败次数（后端闸门拦下、端点报错）</summary>
    public int FailedExecutions { get; set; }

    public int TotalTokens { get; set; }

    public int PromptTokens { get; set; }

    /// <summary>其中命中了上下文中缓存的 token 数（未命中部分才需要重新计算）</summary>
    public int CachedTokens { get; set; }

    /// <summary>缓存命中率。做 prompt 结构优化时，这是唯一能证明改动有效的指标。</summary>
    public double CacheHitRate { get; set; }

    public int CompletionTokens { get; set; }

    public int AvgPlannerMs { get; set; }

    /// <summary>规划耗时超过 3s 的次数（慢计划是答非所问的前兆；只统计真正问了模型的请求）</summary>
    public int SlowPlans { get; set; }

    /// <summary>本地规则前置命中的次数（没调模型、零 token）</summary>
    public int LocalFirst { get; set; }

    /// <summary>前置命中率。它掉下去通常意味着白名单之外的长句变多了，而不是前置坏了。</summary>
    public double LocalFirstRate { get; set; }

    /// <summary>走本地规则的占比（越高说明大模型越不可用）</summary>
    public double LocalOnlyRate { get; set; }

    public int Blocked { get; set; }

    public int Degraded { get; set; }

    public List<AiToolHitDto> Tools { get; set; } = [];

    /// <summary>
    /// 写动作的两段账：提了几次 / 真执行了几次。
    /// 「提得多、执行得少」说明确认卡没说服人（或用户在试探），是产品信号不是技术指标。
    /// </summary>
    public List<AiActionUsageDto> Actions { get; set; } = [];

    /// <summary>注册了但一次都没命中的工具 —— 它们是模型选错时的干扰项，长期零命中就该删</summary>
    public List<string> ZeroHitTools { get; set; } = [];
}

public sealed class AiActionUsageDto
{
    public string Code { get; set; } = string.Empty;

    /// <summary>模型提出这条写意图的次数（= 弹出确认卡的次数）</summary>
    public int Proposed { get; set; }

    /// <summary>用户确认并执行成功的次数</summary>
    public int Executed { get; set; }

    /// <summary>确认了但没成功（闸门拦下 / 端点报错）的次数</summary>
    public int Failed { get; set; }
}

public sealed class AiToolHitDto
{
    public string Name { get; set; } = string.Empty;

    public int Count { get; set; }
}

/// <summary>趋势里的一天。字段口径与 <see cref="AiUsageSummaryDto"/> 完全一致，只是去掉明细列表。</summary>
public sealed class AiUsageDayDto
{
    public DateTime Date { get; set; }

    public int Requests { get; set; }

    public int LocalFirst { get; set; }

    public int Executions { get; set; }

    public int TotalTokens { get; set; }

    public int PromptTokens { get; set; }

    public int CompletionTokens { get; set; }

    /// <summary>只算走了模型的那些（前置命中是 ~1ms，混进来会把曲线压平）</summary>
    public int AvgPlannerMs { get; set; }

    public int SlowPlans { get; set; }
}

/// <summary>
/// AI 用量计量与配额。
///
/// ═══ 为什么必须有 ═══
/// 云开发和百宝箱都带配额提醒，而在做这件事之前，我们连「昨天花了多少 token」都答不上来。
/// AI 成本随使用量线性涨，没有账就只能靠感觉；而「工具命中率」还多一层价值：
/// **长期零命中的工具该删** —— 它们留在目录里只会稀释模型的选择。
/// </summary>
public sealed class AiUsageService(
    IConfiguration config,
    ILogger<AiUsageService> logger,
    IRepository<AiUsageLog> aiUsageLogRepo)
{
    private readonly IRepository<AiUsageLog> _aiUsageLogRepo = aiUsageLogRepo;

    private long TenantId => CurrentUser.TenantId;

    /// <summary>单用户日配额；0 或负数 = 不限</summary>
    public int DailyQuota => Math.Max(0, config.GetValue("Ai:DailyQuotaPerUser", 200));

    /// <summary>当日已用次数（含失败调用 —— 失败也烧了 token）</summary>
    public async Task<int> TodayCountAsync()
    {
        if (DailyQuota == 0)
        {
            return 0;
        }

        try
        {
            var since = AiClock.ToUtc(AiClock.LocalToday);
            // 只算实际消耗模型的「提问」：确认执行、本地前置与被风控拦截(blocked)的请求均不扣用户日额度。
            return await _aiUsageLogRepo.AsQueryable()
                .Where(x => x.TenantId == TenantId && x.UserId == CurrentUser.UserId && x.CreatedTime >= since
                            && (x.Outcome == "ok" || x.Outcome == "degraded")
                            && (x.Route == null || x.Route != "local"))
                .CountAsync();
        }
        catch (Exception ex)
        {
            // 计量失败不能变成「不让你用」：读不到就当没超
            logger.LogDebug(ex, "[AI] 读取当日配额失败，本次放行");
            return 0;
        }
    }

    /// <summary>写一条流水。**刻意吞掉异常**：记账不该让一次正常问答失败。</summary>
    public async Task RecordAsync(AiUsageRecord record)
    {
        try
        {
            await _aiUsageLogRepo.Insertable(new AiUsageLog
            {
                TenantId = TenantId,
                ConversationKey = record.ConversationKey,
                UserId = CurrentUser.UserId,
                Role = record.Role,
                ToolName = record.ToolName,
                ActionCode = record.ActionCode,
                ActionExecuted = record.ActionExecuted,
                IntentCount = record.IntentCount,
                PlannerMs = record.PlannerMs,
                PromptTokens = record.Usage.PromptTokens,
                CachedTokens = record.Usage.CachedTokens,
                CompletionTokens = record.Usage.CompletionTokens,
                TotalTokens = record.Usage.TotalTokens,
                LocalOnly = record.LocalOnly,
                Route = Truncate(record.Route, 16),
                Outcome = record.Outcome,
                Note = Truncate(record.Note, 300),
                Question = Truncate(record.Question, 300),
                CreatedTime = DateTime.UtcNow,
                CreatedUserId = CurrentUser.UserId
            }).ExecuteCommandAsync();

            if (record.PlannerMs > 3000)
            {
                logger.LogWarning("[AI] 慢计划 {Ms}ms（超过 3s，是答非所问的前兆）：{Question}",
                    record.PlannerMs, Truncate(record.Question, 60));
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "[AI] 写用量流水失败（不影响回答）");
        }
    }

    /// <summary>
    /// 机构级成本报表。
    ///
    /// ═══ 为什么要在这里挡一道 ═══
    /// 控制器只挂了 <c>[Authorize]</c>，那只保证「登录了」。学生、家长拿自己**合法**的
    /// token 一样能调通 —— 于是机构的 token 花费、能力使用分布就成了人人可查的东西。
    /// 这不是越权改数据那么严重，但属于把经营账本发给了所有端用户。
    /// </summary>
    public async Task<AiUsageSummaryDto> SummaryAsync(DateTime? dayLocal = null)
    {
        EnsureUsageReader();

        var day = (dayLocal ?? AiClock.LocalToday).Date;
        var from = AiClock.ToUtc(day);
        var to = AiClock.ToUtc(day.AddDays(1));

        var rows = await _aiUsageLogRepo.AsQueryable()
            .Where(x => x.TenantId == TenantId && x.CreatedTime >= from && x.CreatedTime < to)
            .ToListAsync();

        // 两类流水必须分开统计：执行不烧 token、PlannerMs 恒 0，
        // 混进平均值会把「慢计划」这个指标稀释掉 —— 而那正是最该被看到的告警。
        var asks = rows.Where(x => x.Outcome is "ok" or "blocked" or "degraded").ToList();
        var execs = rows.Where(x => x.Outcome is "executed" or "failed").ToList();

        // 本地前置命中的问法（没调模型、token=0、耗时 ~1ms）也要单独摘出来：
        // 它们混进平均规划耗时会把整体拉成一条很漂亮的假曲线，
        // 而真正该盯的「模型这条路上有多慢」反而看不见了。历史行 Route 为 NULL → 按 model 算。
        var localAsks = asks.Where(x => x.Route == "local").ToList();
        var modelAsks = asks.Where(x => x.Route != "local").ToList();

        var dto = new AiUsageSummaryDto
        {
            Date = day,
            Requests = asks.Count,
            Executions = execs.Count(x => x.Outcome == "executed"),
            FailedExecutions = execs.Count(x => x.Outcome == "failed"),
            TotalTokens = asks.Sum(x => x.TotalTokens),
            PromptTokens = asks.Sum(x => x.PromptTokens),
            CachedTokens = asks.Sum(x => x.CachedTokens),
            CacheHitRate = asks.Sum(x => x.PromptTokens) == 0
                ? 0
                : Math.Round(asks.Sum(x => x.CachedTokens) * 1.0 / asks.Sum(x => x.PromptTokens), 3),
            CompletionTokens = asks.Sum(x => x.CompletionTokens),
            // 平均耗时与慢计划只算**问了模型**的那些：前置命中的 1ms 不是「模型变快了」
            AvgPlannerMs = modelAsks.Count == 0 ? 0 : (int)modelAsks.Average(x => x.PlannerMs),
            SlowPlans = modelAsks.Count(x => x.PlannerMs > 3000),
            LocalFirst = localAsks.Count,
            LocalFirstRate = asks.Count == 0 ? 0 : Math.Round(localAsks.Count * 1.0 / asks.Count, 3),
            LocalOnlyRate = asks.Count == 0 ? 0 : Math.Round(asks.Count(x => x.LocalOnly) * 1.0 / asks.Count, 3),
            Blocked = asks.Count(x => x.Outcome == "blocked"),
            Degraded = asks.Count(x => x.Outcome == "degraded")
        };

        dto.Tools = asks
            .Where(x => !string.IsNullOrWhiteSpace(x.ToolName))
            .GroupBy(x => x.ToolName!)
            .Select(g => new AiToolHitDto { Name = g.Key, Count = g.Count() })
            .OrderByDescending(x => x.Count)
            .ToList();

        // 写动作：提案（提问侧）+ 结果（执行侧）合成一行
        dto.Actions = rows
            .Where(x => !string.IsNullOrWhiteSpace(x.ActionCode))
            .GroupBy(x => x.ActionCode!)
            .Select(g => new AiActionUsageDto
            {
                Code = g.Key,
                Proposed = g.Count(x => x.Outcome is "ok" or "blocked" or "degraded"),
                Executed = g.Count(x => x.Outcome == "executed"),
                Failed = g.Count(x => x.Outcome == "failed")
            })
            .OrderByDescending(x => x.Proposed)
            .ToList();

        var hit = dto.Tools.Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
        dto.ZeroHitTools = AiCatalog.Tools.Select(x => x.Name).Where(x => !hit.Contains(x)).ToList();

        return dto;
    }

    /// <summary>
    /// 近 N 天（含今天）逐日汇总。
    ///
    /// ═══ 为什么单日汇总不够 ═══
    /// 「今天 27% 前置率」「慢计划 54%」这类比率**离开基线就没有意义** ——
    /// 是高是低，只能跟昨天、跟上周比。报表页真正的用处不是报数，是让人看出「这两天不对劲」。
    ///
    /// 按**本地日**分桶（库里存 UTC）：直接按 UTC 日期分组会让 08:00 前的请求落到前一天，
    /// 每天的数字都错一截，而且错得不容易发现。
    /// </summary>
    public async Task<List<AiUsageDayDto>> TrendAsync(int days = 7)
    {
        EnsureUsageReader();

        var span = Math.Clamp(days, 1, 30);
        var today = AiClock.LocalToday;
        var from = AiClock.ToUtc(today.AddDays(-(span - 1)));
        var to = AiClock.ToUtc(today.AddDays(1));

        var rows = await _aiUsageLogRepo.AsQueryable()
            .Where(x => x.TenantId == TenantId && x.CreatedTime >= from && x.CreatedTime < to)
            .ToListAsync();

        var buckets = rows
            .GroupBy(x => AiClock.ToLocal(x.CreatedTime).Date)
            .ToDictionary(g => g.Key, g => g.ToList());

        var list = new List<AiUsageDayDto>(span);
        // 从早到晚补齐每一天：没有请求的那天也要有一条 0，否则折线会把两天连成一条直线，
        // 看上去像「这两天都有人用」，实际是空的。
        for (var i = span - 1; i >= 0; i--)
        {
            var day = today.AddDays(-i).Date;
            var items = buckets.TryGetValue(day, out var got) ? got : [];
            var asks = items.Where(x => x.Outcome is "ok" or "blocked" or "degraded").ToList();
            var modelAsks = asks.Where(x => x.Route != "local").ToList();

            list.Add(new AiUsageDayDto
            {
                Date = day,
                Requests = asks.Count,
                LocalFirst = asks.Count(x => x.Route == "local"),
                Executions = items.Count(x => x.Outcome == "executed"),
                PromptTokens = asks.Sum(x => x.PromptTokens),
                CompletionTokens = asks.Sum(x => x.CompletionTokens),
                TotalTokens = asks.Sum(x => x.TotalTokens),
                AvgPlannerMs = modelAsks.Count == 0 ? 0 : (int)modelAsks.Average(x => x.PlannerMs),
                SlowPlans = modelAsks.Count(x => x.PlannerMs > 3000)
            });
        }

        return list;
    }

    /// <summary>
    /// 谁能看账本。放在服务层而不是控制器特性上 ——
    /// 新增任何一个读账端点都会自动继承，不必每次记得加。
    /// </summary>
    private void EnsureUsageReader()
    {
        if (!CurrentUser.IsSuperAdmin
            && !CurrentUser.IsInRole(AppConstants.Role.TenantAdmin)
            && !CurrentUser.IsInRole(AppConstants.Role.Teacher))
        {
            throw BusinessException.Forbidden("用量报表仅对老师和管理员开放");
        }
    }

    private static string? Truncate(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return text.Length <= max ? text : text[..max] + "…";
    }
}
