using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;

namespace web_core_V2.Application.Ai;

/// <summary>
/// 动作档位。
///
/// 判据四条（全满足才是 <see cref="Confirm"/>）：① 对象能解析成唯一 ID；② 单条而非批量；
/// ③ 有反向或覆盖操作；④ 执行后能立刻看到结果。
/// 档位是**一个字段**，不是一个分支 —— 加一个动作只加一行数据，不写一个 if。
/// </summary>
public static class AiTier
{
    /// <summary>免确认：幂等、无业务后果</summary>
    public const string Free = "L0";

    /// <summary>确认后执行：单条、可回滚、执行前必须原样回显参数</summary>
    public const string Confirm = "L1";

    /// <summary>只跳转：批量 / 不可逆 / 需要摄像头或文件上传 / 参数歧义大</summary>
    public const string Jump = "L2";
}

/// <summary>
/// 参数键归一。
///
/// 模型和本地规则给的键是中英混杂的（学生 / student / 学员），
/// 而执行体模板、解析器、闸门都按**规范化后的键**工作。
/// 不归一就会出现「同一个学生，写进三条不同的键」，然后必填校验永远差一项。
/// </summary>
public static class AiActionArgs
{
    private static readonly Dictionary<string, string> Map = new(StringComparer.OrdinalIgnoreCase)
    {
        ["学生"] = "student",
        ["学员"] = "student",
        ["学员名单"] = "students",
        ["课程"] = "course",
        ["作业"] = "homework",
        ["截止时间"] = "deadline",
        ["截止"] = "deadline",
        ["时间"] = "time",
        ["日期"] = "time",
        ["新时间"] = "time",
        ["课次"] = "schedule",
        ["原因"] = "reason",
        ["地点"] = "location",
        ["标题"] = "title",
        ["内容"] = "content",
        ["正文"] = "content",
        ["反馈内容"] = "content",
        ["接收对象"] = "audience",
        ["备注"] = "remark",
        ["分数"] = "score",
        ["评语"] = "comment",
        ["结论"] = "conclusion",
        ["订阅项"] = "subscriptions"
    };

    /// <summary>把任意键名归一到 canonical key；认不出就原样小写返回（不丢参数）</summary>
    public static string Canonical(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return string.Empty;
        }

        var k = key.Trim();
        return Map.TryGetValue(k, out var canonical) ? canonical : k.ToLowerInvariant();
    }

    /// <summary>
    /// canonical key → 给人看的中文标签。翻译表只此一份：
    /// 待办卡的行名（<c>AiChatService</c>）与「缺参数」那句拦截提示
    /// （<c>AiActionService</c>）都从这里取，否则同一件事在两处会露出两种口径。
    /// </summary>
    private static readonly Dictionary<string, string> Labels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["student"] = "学生",
        ["students"] = "学生",
        ["course"] = "课程",
        ["time"] = "时间",
        ["date"] = "时间",
        ["starttime"] = "时间",
        ["deadline"] = "截止",
        ["location"] = "地点",
        ["classroom"] = "地点",
        ["title"] = "标题",
        ["content"] = "内容",
        ["reason"] = "原因",
        ["schedule"] = "课次",
        ["lesson"] = "课次",
        ["remark"] = "备注",
        ["score"] = "分数",
        ["comment"] = "评语",
        ["conclusion"] = "结论",
        ["homework"] = "作业",
        ["subscriptions"] = "订阅项",
        ["audience"] = "接收对象"
    };

    /// <summary>键名翻成人话；认不出的原样返回（内部键不该被编个假中文名）</summary>
    public static string Label(string key)
    {
        var canonical = Canonical(key);
        return Labels.TryGetValue(canonical, out var label) ? label : key.Trim();
    }

    /// <summary>
    /// 模型表达「这里没有值」的各种写法 —— 一律当空处理。
    ///
    /// ═══ 为什么必须集中在这里判 ═══
    /// 大模型不会「留空」，它会**编一个看起来像值的值**填进去。真实踩到的三种：
    /// <c>"null"</c>（字面串，导致必填校验以为齐全、拿 "null" 去查课程）、
    /// 「未知」（换一次跑就换一个词）、<c>STUDENT</c>（学生问「我这个月出勤怎么样」时，
    /// 它想表达「学员就是我自己」，却填了个类型名）。
    ///
    /// 后果都一样：一句本可以答对的问句，变成「没找到叫 STUDENT 的学生」。
    /// 服务端兜底 + prompt 侧明确禁止，两头治。
    ///
    /// 注意：这里做的是**全等**匹配（<c>Contains(value.Trim())</c>），不是子串，
    /// 所以「我观察到他进步很大」这类正文不会被误吞。
    /// </summary>
    private static readonly HashSet<string> Placeholders = new(StringComparer.OrdinalIgnoreCase)
    {
        // 空值
        "null", "undefined", "none", "nil", "n/a", "na", "-", "—", "空", "无", "（无）", "(无)",
        // 不知道
        "未知", "不详", "待补充", "待确认", "待定", "不清楚", "未指定", "未提供", "unknown", "tbd",
        // 自我指代：用户说的是自己，这个键就**不该有值**，交给「当前用户」去解析
        "我", "本人", "自己", "我自己", "当前用户", "当前学生", "本学生",
        "me", "self", "myself", "student", "current_user", "student_id", "current_student"
    };

    /// <summary>整表归一；同键冲突时保留后出现的非空值</summary>
    public static Dictionary<string, string> Normalize(Dictionary<string, string>? args)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (args is null)
        {
            return result;
        }

        foreach (var (key, value) in args)
        {
            if (string.IsNullOrWhiteSpace(value) || Placeholders.Contains(value.Trim()))
            {
                continue;
            }

            result[Canonical(key)] = value.Trim();
        }

        return result;
    }

    public static string? Get(Dictionary<string, string> args, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (args.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return null;
    }
}

/// <summary>解析结果：要么给出唯一 ID，要么给出一句「为什么不行」（绝不猜）</summary>
public sealed class AiResolveOutcome
{
    public bool Ok { get; private init; }

    /// <summary>不唯一 / 找不到 / 缺参数时的说明，直接给用户看</summary>
    public string? Problem { get; private init; }

    /// <summary>歧义时的候选（供用户选，不是让我们挑一个）</summary>
    public List<string> Candidates { get; private init; } = [];

    /// <summary>路径模板占位符 → 真实 ID</summary>
    public Dictionary<string, long> Ids { get; private init; } = [];

    /// <summary>回显与回执用的事实（中文标签 → 值），一个字段都不许省</summary>
    public Dictionary<string, string> Facts { get; private init; } = new();

    /// <summary>渲染占位符用的计算值（如 newStart / approved / students），优先于用户原始 args</summary>
    public Dictionary<string, string> Values { get; private init; } = new(StringComparer.OrdinalIgnoreCase);

    public static AiResolveOutcome Fail(string problem, List<string>? candidates = null)
        => new() { Ok = false, Problem = problem, Candidates = candidates ?? [] };

    public static AiResolveOutcome Success(
        Dictionary<string, long> ids,
        Dictionary<string, string> facts,
        Dictionary<string, string>? values = null)
        => new() { Ok = true, Ids = ids, Facts = facts, Values = values ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) };
}

/// <summary>一次性确认票据（执行凭据）</summary>
public sealed class AiActionTicket
{
    public string Ticket { get; init; } = string.Empty;

    public long UserId { get; init; }

    public long TenantId { get; init; }

    public string ConversationKey { get; init; } = string.Empty;

    public string Code { get; init; } = string.Empty;

    public string Title { get; init; } = string.Empty;

    public string Method { get; init; } = string.Empty;

    public string Path { get; init; } = string.Empty;

    /// <summary>请求体（已由模板渲染好的 JSON）</summary>
    public string? Body { get; init; }

    public string? Receipt { get; init; }

    public string? Impact { get; init; }

    public Dictionary<string, string> Facts { get; init; } = new();

    public DateTime ExpiresAt { get; init; }

    /// <summary>0 = 未消费；1 = 已消费。用 Interlocked 保证「连点两次只执行一次」。
    /// 刻意用字段而非属性：<c>Interlocked.CompareExchange</c> 需要 <c>ref</c>，属性取不到。</summary>
    public int Used;
}

/// <summary>准备结果：可以出确认卡了</summary>
public sealed class AiPrepareResult
{
    /// <summary>ok / missing / ambiguous / blocked / disabled</summary>
    public string Kind { get; init; } = "disabled";

    public string? Problem { get; init; }

    public List<string> Candidates { get; init; } = [];

    /// <summary>闸门拦下时也把已解析的 id 带出去：待办卡靠它直达那一条，丢了用户就得自己再找一遍。</summary>
    public Dictionary<string, long> Ids { get; init; } = [];

    public AiPreparedAction? Prepared { get; init; }

    public static AiPrepareResult Of(string kind, string? problem, List<string>? candidates = null,
        AiPreparedAction? prepared = null, Dictionary<string, long>? ids = null)
        => new() { Kind = kind, Problem = problem, Candidates = candidates ?? [], Prepared = prepared, Ids = ids ?? [] };
}

/// <summary>准备结果：可以出确认卡了</summary>
public sealed class AiPreparedAction
{
    public string Code { get; init; } = string.Empty;

    public string Title { get; init; } = string.Empty;

    public string Method { get; init; } = string.Empty;

    public string Path { get; init; } = string.Empty;

    public string? Body { get; init; }

    public string? Receipt { get; init; }

    public string? Impact { get; init; }

    public Dictionary<string, string> Facts { get; init; } = new();

    public string Ticket { get; init; } = string.Empty;

    public DateTime ExpiresAt { get; init; }
}

/// <summary>
/// 确认票据仓（进程内，5 分钟 TTL）。
///
/// 为什么不做成表：票据是「一次点击」的凭据，生命周期以分钟计，
/// 落库只会带来写放大与清理负担。代价是**多实例部署时不共享** ——
/// 这一点必须如实标注：单实例可用，横向扩容前要改成 Redis/表。
/// </summary>
public sealed class AiTicketStore
{
    private static readonly TimeSpan Life = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<string, AiActionTicket> _tickets = new();

    public AiActionTicket Put(
        long userId,
        long tenantId,
        string conversationKey,
        string code,
        string title,
        string method,
        string path,
        string? body,
        string? receipt,
        string? impact,
        Dictionary<string, string> facts)
    {
        Sweep();

        var ticket = new AiActionTicket
        {
            Ticket = Guid.NewGuid().ToString("N")[..20],
            UserId = userId,
            TenantId = tenantId,
            ConversationKey = conversationKey,
            Code = code,
            Title = title,
            Method = method,
            Path = path,
            Body = body,
            Receipt = receipt,
            Impact = impact,
            Facts = facts,
            ExpiresAt = DateTime.UtcNow.Add(Life)
        };

        _tickets[ticket.Ticket] = ticket;
        return ticket;
    }

    /// <summary>取票。过期即视为不存在（不返回「已过期」的详情，避免被探测）</summary>
    public AiActionTicket? Get(string? ticket)
    {
        if (string.IsNullOrWhiteSpace(ticket) || !_tickets.TryGetValue(ticket.Trim(), out var found))
        {
            return null;
        }

        if (found.ExpiresAt <= DateTime.UtcNow)
        {
            _tickets.TryRemove(ticket.Trim(), out _);
            return null;
        }

        return found;
    }

    /// <summary>原子消费：只有第一个调用者拿到 true</summary>
    public bool TryConsume(AiActionTicket ticket) => Interlocked.CompareExchange(ref ticket.Used, 1, 0) == 0;

    public void Discard(string? ticket)
    {
        if (!string.IsNullOrWhiteSpace(ticket))
        {
            _tickets.TryRemove(ticket.Trim(), out _);
        }
    }

    private void Sweep()
    {
        if (_tickets.Count < 64)
        {
            return;
        }

        var now = DateTime.UtcNow;
        foreach (var (key, value) in _tickets)
        {
            if (value.ExpiresAt <= now)
            {
                _tickets.TryRemove(key, out _);
            }
        }
    }
}

/// <summary>
/// 「明天下午三点」这类时间表达 → DateTime。
///
/// 为什么需要它：调课/补课/排课的动作参数里都有时间，
/// 解析不准就出不了确认卡。**解析不出来时必须是「不猜」**——
/// 返回 null 让上层退化成跳转，比猜成今天三点强得多。
/// </summary>
public static class AiTimeExpr
{
    private static readonly Regex ClockPattern = new(
        @"(\d{1,2})\s*[:：]\s*(\d{2})|(上午|早上|中午|下午|傍晚|晚上|晚)?\s*(\d{1,2})\s*[点时](半|(\d{1,2})\s*分)?",
        RegexOptions.Compiled);

    private static readonly Regex DatePattern = new(
        @"(\d{4})\s*[-/年]\s*(\d{1,2})\s*[-/月]\s*(\d{1,2})",
        RegexOptions.Compiled);

    /// <summary>解析成「今天/明天 + 几点」形式的本地时间；解析不出来返回 null</summary>
    public static DateTime? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var s = text.Trim();
        var day = ParseDay(s);
        var clock = ParseClock(s);

        if (day is null || clock is null)
        {
            return null;
        }

        var dt = day.Value.Date.Add(clock.Value);
        return dt;
    }

    /// <summary>只解析日期部分（未提及时返回 null，交由调用方决定默认值）</summary>
    public static DateTime? ParseDay(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var s = text.Trim();
        var today = AiClock.LocalToday;

        var explicitDate = DatePattern.Match(s);
        if (explicitDate.Success
            && int.TryParse(explicitDate.Groups[1].Value, out var y)
            && int.TryParse(explicitDate.Groups[2].Value, out var m)
            && int.TryParse(explicitDate.Groups[3].Value, out var d)
            && m is >= 1 and <= 12 && d is >= 1 and <= 31)
        {
            return new DateTime(y, m, d);
        }

        if (s.Contains("大后天", StringComparison.Ordinal)) return today.AddDays(3);
        if (s.Contains("后天", StringComparison.Ordinal)) return today.AddDays(2);
        if (s.Contains("明天", StringComparison.Ordinal) || s.Contains("明日", StringComparison.Ordinal)) return today.AddDays(1);
        if (s.Contains("昨天", StringComparison.Ordinal)) return today.AddDays(-1);
        if (s.Contains("今天", StringComparison.Ordinal) || s.Contains("今日", StringComparison.Ordinal)) return today;

        // 英文枚举兜底。catalog 里 today_schedule 的 date 参数说明写的就是
        // 「today/tomorrow/昨天/2026-10-24」，模型照着说明填 tomorrow 是最自然的事，
        // 而这里原先只认中文 —— 于是「明天有几节课」解析失败、**静默**退回今天，
        // 答成「今天没有排课」。回显里写着「今天的课」，但用户问的是明天。
        // 参数说明给了什么枚举，解析器就必须认什么，否则等于在提示词里埋了个陷阱。
        switch (s.ToLowerInvariant())
        {
            case "today":
                return today;
            case "tomorrow":
            case "tmr":
                return today.AddDays(1);
            case "yesterday":
                return today.AddDays(-1);
            case "the day after tomorrow":
                return today.AddDays(2);
        }

        // 「下周一」「本周五」：只做最近一次匹配，避免歧义
        var weekday = MatchWeekday(s);
        if (weekday is not null)
        {
            return weekday;
        }

        return null;
    }

    private static DateTime? MatchWeekday(string s)
    {
        var names = new Dictionary<string, DayOfWeek>(StringComparer.Ordinal)
        {
            ["一"] = DayOfWeek.Monday, ["二"] = DayOfWeek.Tuesday, ["三"] = DayOfWeek.Wednesday,
            ["四"] = DayOfWeek.Thursday, ["五"] = DayOfWeek.Friday, ["六"] = DayOfWeek.Saturday,
            ["日"] = DayOfWeek.Sunday, ["天"] = DayOfWeek.Sunday
        };

        var today = AiClock.LocalToday;

        foreach (var (name, target) in names)
        {
            if (!s.Contains("周" + name, StringComparison.Ordinal) && !s.Contains("星期" + name, StringComparison.Ordinal))
            {
                continue;
            }

            var next = s.Contains("下周", StringComparison.Ordinal);
            var current = today.DayOfWeek;
            var delta = ((int)target - (int)current + 7) % 7;

            if (next)
            {
                delta = delta == 0 ? 7 : delta;
                // 「下周X」= 下周一所在周的周X
                var toNextMonday = ((int)DayOfWeek.Monday - (int)current + 7) % 7;
                toNextMonday = toNextMonday == 0 ? 7 : toNextMonday;
                return today.AddDays(toNextMonday + ((int)target - (int)DayOfWeek.Monday + 7) % 7);
            }

            // 「上周X」以前不认：走到下面那句，等于把它当成「周三」→ 取**未来**那个周三。
            // 用户说的是上周，卡片却定位到下周的一节课 —— 比定位不到更糟，所以补这一支。
            if (s.Contains("上周", StringComparison.Ordinal) || s.Contains("上星期", StringComparison.Ordinal)
                || s.Contains("上个星期", StringComparison.Ordinal) || s.Contains("上个周", StringComparison.Ordinal))
            {
                var daysSinceMonday = ((int)current - (int)DayOfWeek.Monday + 7) % 7;
                var lastMonday = today.AddDays(-(daysSinceMonday + 7));
                return lastMonday.AddDays(((int)target - (int)DayOfWeek.Monday + 7) % 7);
            }

            return today.AddDays(delta == 0 ? 7 : delta);
        }

        return null;
    }

    private static TimeSpan? ParseClock(string s)
    {
        var match = ClockPattern.Match(s);
        if (!match.Success)
        {
            return null;
        }

        // HH:mm / HH：mm
        if (match.Groups[1].Success)
        {
            if (!int.TryParse(match.Groups[1].Value, out var hh) || !int.TryParse(match.Groups[2].Value, out var mm))
            {
                return null;
            }

            return hh is >= 0 and <= 23 && mm is >= 0 and <= 59 ? new TimeSpan(hh, mm, 0) : null;
        }

        var period = match.Groups[3].Value;
        if (!int.TryParse(match.Groups[4].Value, out var hour) || hour is < 0 or > 24)
        {
            return null;
        }

        var minute = 0;
        if (match.Groups[6].Success && int.TryParse(match.Groups[6].Value, out var parsedMinute))
        {
            minute = parsedMinute;
        }
        else if (match.Groups[5].Value == "半")
        {
            minute = 30;
        }

        // 「下午三点」「晚上八点」在 12 小时制里要加 12；
        // 「中午十二点」不加，「凌晨」也不加。
        if (period is "下午" or "傍晚" or "晚上" or "晚" && hour < 12)
        {
            hour += 12;
        }

        if (hour == 24)
        {
            hour = 0;
        }

        return new TimeSpan(hour, minute, 0);
    }

    /// <summary>给人看的时间格式（回显与回执统一用它，避免一处中文一处 ISO）</summary>
    public static string Human(DateTime local) => local.ToString("M月d日 HH:mm", CultureInfo.InvariantCulture);
}
