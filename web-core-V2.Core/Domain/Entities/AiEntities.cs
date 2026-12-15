using SqlSugar;

namespace web_core_V2.Core.Domain.Entities;

/// <summary>
/// AI 会话（2.2 会话落库）。
///
/// 早先的会话记忆放在进程内的 ConcurrentDictionary 里：200 会话 × 12 轮，
/// 重启即失忆。对话本身不构成业务事实，但「用户刚说过的那个学生是谁」
/// 一旦丢了，下一句「那他这个月出勤怎么样」就必然答非所问 ——
/// 这不是体验问题，是正确性问题。
/// </summary>
[SugarTable("AI_CONVERSATION")]
public class AiConversation : EntityBase
{
    /// <summary>会话对外 Id（前端持有的 conversationId，语义不变，前端零改）</summary>
    [SugarColumn(Length = 64)]
    public string ConversationKey { get; set; } = string.Empty;

    public long UserId { get; set; }

    [SugarColumn(Length = 40, IsNullable = true)]
    public string? Role { get; set; }

    /// <summary>
    /// 滚动摘要：比「最近 N 轮」更早的内容折叠成一段。
    /// 无脑塞满全文既贵又会稀释最近的意图，所以只保留近 6 轮原文 + 这一段摘要。
    /// </summary>
    [SugarColumn(ColumnDataType = StaticConfig.CodeFirst_BigString, IsNullable = true)]
    public string? Summary { get; set; }

    /// <summary>已经被折叠进 Summary 的消息条数（避免重复折叠）</summary>
    public int SummarizedCount { get; set; }

    public int MessageCount { get; set; }

    /// <summary>最后一次活动时间（UTC）</summary>
    public DateTime TouchedTime { get; set; }

    /// <summary>过期时间（UTC，5 小时无活动）。清理任务按这一列删。</summary>
    public DateTime ExpireTime { get; set; }
}

/// <summary>AI 会话中的一条消息（只存角色与文本，不存卡片 —— 卡片由当时的数据实时生成，不重放）</summary>
[SugarTable("AI_MESSAGE")]
public class AiMessage : EntityBase
{
    [SugarColumn(Length = 64)]
    public string ConversationKey { get; set; } = string.Empty;

    /// <summary>会话内自增序号，用于压缩时定位「折叠到哪儿」</summary>
    public int Seq { get; set; }

    /// <summary>user / assistant</summary>
    [SugarColumn(Length = 16)]
    public string Role { get; set; } = "user";

    [SugarColumn(ColumnDataType = StaticConfig.CodeFirst_BigString)]
    public string Text { get; set; } = string.Empty;
}

/// <summary>
/// AI 用量与命中流水（2.4 观测与成本护栏）。
///
/// 云开发和百宝箱都带配额提醒，而在此之前我们连「昨天花了多少 token」都答不上来。
/// AI 的成本随使用量线性涨，没有一列一列的账，就只能靠感觉。
/// 这张表同时回答三个问题：昨天花了多少 / 哪个工具零命中 / 哪类问题最慢。
/// </summary>
[SugarTable("AI_USAGE_LOG")]
public class AiUsageLog : EntityBase
{
    [SugarColumn(Length = 64, IsNullable = true)]
    public string? ConversationKey { get; set; }

    public long UserId { get; set; }

    [SugarColumn(Length = 40, IsNullable = true)]
    public string? Role { get; set; }

    /// <summary>命中的只读工具名（未命中为空）</summary>
    [SugarColumn(Length = 64, IsNullable = true)]
    public string? ToolName { get; set; }

    /// <summary>命中的动作编码（未命中为空）</summary>
    [SugarColumn(Length = 64, IsNullable = true)]
    public string? ActionCode { get; set; }

    /// <summary>动作是否真的执行了（L1 确认后为 true）</summary>
    public bool ActionExecuted { get; set; }

    /// <summary>本次意图条数（&gt;1 说明发生了多意图拆分）</summary>
    public int IntentCount { get; set; } = 1;

    /// <summary>Planner 耗时（毫秒）。慢计划是答非所问的前兆，超过 3s 单独记。</summary>
    public int PlannerMs { get; set; }

    public int PromptTokens { get; set; }

    /// <summary>
    /// 命中的缓存 token 数（智谱隐式上下文缓存，按前缀精确匹配）。
    ///
    /// 为什么必须单独记：做「prompt 瘦身」时唯一能证明改动有效的证据就是它。
    /// 只记 prompt_tokens 会看不到缓存 —— 而缓存是把长固定前缀变便宜、变快的唯一办法，
    /// 10000 字的系统提示词里 4000 字是完全不变的工具与规则说明。
    /// </summary>
    public int CachedTokens { get; set; }

    public int CompletionTokens { get; set; }

    public int TotalTokens { get; set; }

    /// <summary>本次是否走了本地规则</summary>
    public bool LocalOnly { get; set; }

    /// <summary>
    /// 这条回答的路径：model / local / local-fallback。
    ///
    /// 为什么不能只靠 <see cref="LocalOnly"/>：本地前置命中时模型是好的、只是没调用，
    /// 那条流水 token 为 0、耗时 ~1ms。混进平均规划耗时会把它拉低成「变快了」的假象，
    /// 混进配额又会把用户白白扣一次额度。
    /// </summary>
    [SugarColumn(Length = 16, IsNullable = true)]
    public string? Route { get; set; }

    /// <summary>ok / blocked / degraded / refused / dropped</summary>
    [SugarColumn(Length = 20)]
    public string Outcome { get; set; } = "ok";

    /// <summary>结果说明（失败原因 / 拦截原因），便于排查</summary>
    [SugarColumn(Length = 300, IsNullable = true)]
    public string? Note { get; set; }

    /// <summary>用户原话（截断，便于看「哪类问题最慢/最常失败」；不含凭证）</summary>
    [SugarColumn(Length = 300, IsNullable = true)]
    public string? Question { get; set; }
}
