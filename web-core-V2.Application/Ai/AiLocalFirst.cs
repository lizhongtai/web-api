namespace web_core_V2.Application.Ai;

/// <summary>
/// 本地规则前置（local-first）的开关。
///
/// 配置项 <c>Ai:LocalFirst</c>：
///   · <c>off</c>  —— 每条都问大模型（原来的行为）；
///   · <c>safe</c> —— 命中最窄白名单的问法直接本地答，其余照旧问模型（默认）。
///
/// 为什么做成可关：前置是一条**省时间省钱、但可能答错**的捷径。
/// 一旦线上发现某一类问法答偏了，运维要能一行配置退回原路径，而不是等一次发版。
/// </summary>
public sealed class AiLocalFirstPolicy(IConfiguration config)
{
    public const string ModeOff = "off";
    public const string ModeSafe = "safe";

    /// <summary>读配置；空值/未知值一律当 safe —— 拼错配置等于悄悄关掉优化，那种沉默最难查</summary>
    public string Mode { get; } = Normalize(config["Ai:LocalFirst"]);

    public bool Enabled => Mode != ModeOff;

    public static string Normalize(string? raw)
        => string.Equals(raw?.Trim(), ModeOff, StringComparison.OrdinalIgnoreCase) ? ModeOff : ModeSafe;
}

/// <summary>
/// 本地意图路由的「高置信前置」。
///
/// ═══ 为什么要有它 ═══
/// 一次问答 2600ms / 4000 token，其中大半花在让模型确认一件本地规则本来就知道的事：
/// 「今天有几节课」这类短问法，本地 <see cref="AiIntentRouter"/> 早就能算对。
/// 前置之后同一个问题 ~40ms、零 token。
///
/// ═══ 为什么敢前置，以及不敢前置什么 ═══
/// 前置的代价是**答非所问**，而这类系统最难发现的错法恰恰是「数字真、对象/范围错」——
/// 用户看不出错，只会反复换问法，然后觉得它总是答偏。所以这里的取舍是：
/// <b>只在本地结论与模型结论必然相同时短路</b>，其余一律交给模型，慢一点但不会答错。
///
/// 六道闸，任何一道不过就原路返回：
///   ① 长度 ≤ 20 字      —— 长句必然带修饰、从句或第二件事，本地只认关键词
///   ② 无聚合词          —— 「平均/最多/一共/按课程」是 query 的领域，本地填的参数是猜的
///   ③ 范围词 + 计数词   —— 「这个月排了多少节」要的是合计，本地会答成课表清单
///   ④ 无否定词          —— 本地规则完全不处理否定，「除了张三还有谁」会被当成点名张三
///   ⑤ 无写动作动词      —— 写操作必须由模型出精确参数（且它压根不在白名单里）
///   ⑥ 单意图            —— <see cref="AiIntentSplitter"/> 切出两段的，交给模型整句规划
///
/// 再加两条按工具的闸：
///   · <c>range_schedule</c> 必须真的认出时间词 —— 本地的 <c>?? "this_week"</c> 是猜的；
///   · 教师按姓名查学生维度时，姓名不能为空 —— <c>ExtractName</c> 会给疑问词碎片，
///     「有哪些作业还没批」曾被剥出一个叫「还没批」的学员。
/// </summary>
public static class AiLocalFirst
{
    /// <summary>
    /// 超过这个长度就不信本地关键词了。
    ///
    /// 定 15 而不是 20：实测「今天我这边的课上完了吗，还有几节没上」（18 字）会被本地
    /// 凭一个「今天」路由成整体概览，而用户问的是「今天还剩几节没上」。
    /// 白名单里能稳定答对的问法最长 13 字。
    /// </summary>
    private const int MaxLength = 24;

    /// <summary>
    /// 白名单：只有这些只读工具允许前置。
    ///
    /// 收进来的是「问法 → 工具」确定、且工具输出**本身就是答案**的那批
    /// （课表、花名册、待批作业、我的学习首页……）。
    /// <c>query</c> 永远不收：它的 entity/metric/order 全是本地猜的，猜错就是另一种问法。
    /// 写动作永远不收：参数少一个就会拿别人的数据去改。
    /// <c>parent_children</c> 也不收，理由见下面的注释。
    /// </summary>
    private static readonly HashSet<string> SafeTools = new(StringComparer.Ordinal)
    {
        "teacher_overview",
        "today_schedule",
        "range_schedule",
        "student_hours",
        "student_attendance",
        "student_homework",
        "student_feedback",
        "homework_board",
        "leave_board",
        "student_list",
        "course_list",
        "my_dashboard"
    };

    // ⚠️ parent_children 刻意**不在**白名单里，虽然它看起来最适合。
    //
    // 实测「孩子还剩多少课时」：本地路由给 parent_children，模型给 student_hours，
    // 两次都稳定（不是偶发）。也就是说这个问法的归属**本来就有歧义** ——
    // 一个给的是「孩子的课时总览」，一个给的是「按课程的剩余明细」，用户看到的东西不一样。
    // 只要两个工具都可能对，前置就不能替模型选：选错的代价是答了半个问题，
    // 而省下的只是家长那一次 2 秒。等 parent_children 与 student_hours 的职责划清了再说。

    /// <summary>按姓名查的四个学生维度工具（教师视角必须给出姓名）</summary>
    private static readonly HashSet<string> StudentScoped = new(StringComparer.Ordinal)
    {
        "student_hours",
        "student_attendance",
        "student_homework",
        "student_feedback"
    };

    /// <summary>聚合/分组/排序词 —— 命中即说明用户要的是「算出来的一个数」，不是一张清单</summary>
    private static readonly string[] AggregateWords =
    [
        "分别", "各", "平均", "人均", "最多", "最少", "排序", "排名",
        "合计", "一共", "总共", "总计", "统计",
        "提交率", "完成率", "分布", "对比", "相比", "按课程", "按年级", "按天"
    ];

    /// <summary>计数词 —— 只在同时出现范围词时才当聚合信号（「还剩多少课时」不该被误伤）</summary>
    private static readonly string[] CountWords =
    [
        "多少", "几节", "几门", "几个", "几份", "几场"
    ];

    /// <summary>否定/排除 —— 本地关键词匹配会把「除了张三」的张三当成要查的对象</summary>
    private static readonly string[] NegationWords =
    [
        "除了", "除开", "不算", "不要", "别", "不再", "没有过", "没上过"
    ];

    /// <summary>
    /// 子句分隔符。
    ///
    /// 出现逗号/分号/顿号就意味着有从句，「今天我这边的课上完了吗，还有几节没上」
    /// 正是这样：本地只看见「今天」，于是答了一份整体概览，而用户问的是「还剩几节」。
    /// 问号和句号不算 —— 单问句带个问号太正常了。
    /// </summary>
    private static readonly string[] ClauseMarks = ["，", ",", "。", "；", ";", "、", "！"];

    /// <summary>
    /// 指代词。本地规则**做不到**指代消解，而做一半的后果很具体：
    /// 「那他这个月出勤怎么样」被 <c>ExtractName</c> 剥出一个叫「那他」的学员，
    /// 于是查无此人、返回空卡。本地只有一种正确处理方式 —— 承认不会，交给模型。
    /// </summary>
    private static readonly string[] PronounWords =
    [
        "他", "她", "它", "那", "这", "其", "该", "您"
    ];

    /// <summary>
    /// 整句级指代闸：出现人称代词就不前置。
    ///
    /// 上面那份 <see cref="PronounWords"/> 只检查**剥出来的名字**，挡不住「那他作业交了吗」——
    /// 实测 <c>ExtractName</c> 在这句上剩下的是「交了吗」，里面并没有代词，
    /// 于是闸门形同虚设，本地回了「没找到叫「交了吗」的学生」。
    /// 人称代词只有「他/她/它」三个音，本系统里的学员姓名不会出现这三个字，
    /// 而「这个月 / 那节课」这类范围词用的也不是它们 —— 所以整句匹配是安全的。
    /// </summary>
    private static readonly string[] PersonPronouns = ["他", "她", "它"];

    /// <summary>
    /// 本地时间词表**真的**表达不了的范围 —— 假期没有确定起止，模型也只能猜。
    ///
    /// 「下下周 / 上上周」曾经在这里：它含「下周」，实测被 <c>MatchRangeKey</c>
    /// 认成 next_week 并前置命中 —— 问再下一周、答下周，两句都是「没有排课」，看不出错。
    /// 但当时把它交给模型也没用（闭集里没有这个值，模型照样硬套 next_week），
    /// 所以真正的修法是把这两个值补进闭集（见 <see cref="AiIntentRouter.MatchRangeKey"/>
    /// 与 AiToolkit 的 ParseRange），本地和模型两条路都能算对。
    /// </summary>
    private static readonly string[] AmbiguousTimeWords =
    [
        "寒暑假", "暑假", "寒假",
        "春节", "国庆", "元旦", "长假", "黄金周", "小长假"
    ];

    /// <summary>写动作动词 —— 出现在只读问句里说明本地已经把「要办的事」看成了「要查的事」</summary>
    private static readonly string[] WriteVerbs =
    [
        "取消", "清空", "删", "改成", "改到", "停课", "撤",
        "布置", "发通知", "批一下", "开通", "关闭", "退课", "续费", "充值", "打卡", "签到"
    ];

    /// <summary>
    /// 尝试用本地规则直接给出计划。
    /// </summary>
    /// <param name="reason">没前置的原因（进日志，排查「为什么这条没快起来」时唯一线索）</param>
    /// <returns>true 表示可以短路；false 表示交给大模型</returns>
    public static bool TryRoute(string? message, string role, out AiPlan plan, out string reason)
    {
        plan = new AiPlan { Confidence = 0 };
        reason = string.Empty;

        var text = (message ?? string.Empty).Trim();

        if (text.Length == 0)
        {
            reason = "空句";
            return false;
        }

        if (text.Length > MaxLength)
        {
            reason = $"过长（{text.Length}>{MaxLength}）";
            return false;
        }

        if (FirstHit(text, ClauseMarks) is { } mark)
        {
            reason = $"含子句分隔「{mark}」，本地只能看见第一个从句";
            return false;
        }

        if (FirstHit(text, AggregateWords) is { } agg)
        {
            reason = $"含聚合词「{agg}」";
            return false;
        }

        if (FirstHit(text, PersonPronouns) is { } person)
        {
            reason = $"含人称代词「{person}」，指代只能交给模型";
            return false;
        }

        if (FirstHit(text, AmbiguousTimeWords) is { } vague)
        {
            reason = $"时间范围「{vague}」本地词表表达不了";
            return false;
        }

        // 「这个月排了多少节课」= 合计；「这个月出勤怎么样」= 单一指标。
        // 区别只在有没有计数词，所以这一条必须两个信号同时出现才成立。
        var rangeKey = AiIntentRouter.MatchRangeKey(text);
        if (rangeKey is not null && FirstHit(text, CountWords) is { } cnt)
        {
            reason = $"范围「{rangeKey}」+ 计数「{cnt}」= 聚合问法";
            return false;
        }

        if (FirstHit(text, NegationWords) is { } neg)
        {
            reason = $"含否定词「{neg}」";
            return false;
        }

        if (FirstHit(text, WriteVerbs) is { } verb)
        {
            reason = $"含写动作动词「{verb}」";
            return false;
        }

        if (AiIntentSplitter.Split(text).IsSplit)
        {
            reason = "多意图";
            return false;
        }

        var routed = AiIntentRouter.Route(text, role);

        if (routed.Todo is not null)
        {
            reason = $"写动作「{routed.Todo}」不前置";
            return false;
        }

        if (routed.Tool is null)
        {
            reason = "本地未命中";
            return false;
        }

        if (!SafeTools.Contains(routed.Tool))
        {
            reason = $"工具「{routed.Tool}」不在白名单";
            return false;
        }

        // 本地剥出来的「对象」如果带着指代词，那它不是人名，是没消解的指代。
        // 这条对**所有角色**都要判：家长/学生的 student 参数虽可空，
        // 但 ExtractArgs 照样会把「那他」填进去，于是查无此人、返回空卡。
        var objectName = AiIntentRouter.ExtractName(text);
        if (objectName.Length > 0 && FirstHit(objectName, PronounWords) is { } pronoun)
        {
            reason = $"剥出的对象「{objectName}」含指代词「{pronoun}」，指代只能交给模型";
            return false;
        }

        if (routed.Tool == "range_schedule" && rangeKey is null)
        {
            reason = "range_schedule 没认出时间词（本地会默认本周，是猜的）";
            return false;
        }

        var byName = role is not ("STUDENT" or "PARENT");
        if (byName
            && StudentScoped.Contains(routed.Tool)
            && !(routed.Args.TryGetValue("student", out var who) && !string.IsNullOrWhiteSpace(who)))
        {
            reason = "教师按姓名查学生维度，但没剥出姓名";
            return false;
        }

        plan = routed;
        return true;
    }

    private static string? FirstHit(string text, string[] words)
        => words.FirstOrDefault(w => text.Contains(w, StringComparison.Ordinal));
}
