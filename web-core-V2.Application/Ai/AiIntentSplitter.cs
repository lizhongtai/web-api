using System.Text.RegularExpressions;

namespace web_core_V2.Application.Ai;

/// <summary>
/// 一句话里的多意图切分。
///
/// ═══ 要解决的问题 ═══
/// <see cref="AiChatResult"/> 只有「一个 tool 位 + 一个 todo 位」时，
/// 「取消明天的课再帮我看看作业」的后半句会**无声蒸发**。
/// 答错还能被发现，少答一句用户往往察觉不到 —— 这比答非所问更危险。
///
/// ═══ 为什么不用模型来切 ═══
/// 当前模型（glm-4-flash）的指令遵循能力撑不住「输出多个意图」的 JSON：
/// 它会稳定地只回第一个，或者在数组里把参数糊成一份。
/// 而切分这件事本身是**确定性的**（连接词 + 标点），用规则做准确率更高、也更好验证。
///
/// ═══ 为什么不能见到逗号就切 ═══
/// 「今天有几节课，还有什么没处理」是一个复合问句，硬切会得到两段互相重叠的答案。
/// 所以只有两种情况才切：
///   ① 出现明确的**连接词**（然后/接着/顺便/另外/同时/并且/以及/再帮我…）；
///   ② 某一段是**变更类动作**，另一段还有内容（「取消明天的课，顺便看看作业」）。
/// 其余一律当成一句话处理。
/// </summary>
public static partial class AiIntentSplitter
{
    /// <summary>最多切 3 段：再多说明用户在一句话里塞了一整份待办，硬接只会全都做不好</summary>
    private const int MaxClauses = 3;

    /// <summary>切分理由为空表示没切（应当按单意图处理）</summary>
    public sealed record SplitResult(List<string> Clauses, string? Reason)
    {
        public bool IsSplit => Reason is not null && Clauses.Count > 1;
    }

    [GeneratedRegex(@"(?:然后|接着|顺便|另外|同时|并且|以及|再帮我|再给我|再给|再查|再看看|再看|再算|还要|并且要)")]
    private static partial Regex ConnectorRegex();

    [GeneratedRegex(@"[，,；;。\?？]")]
    private static partial Regex SeparatorRegex();

    [GeneratedRegex(@"[?？]|吗|呢|多少|几节|几个|几天|哪些|哪个|怎么|为什么|谁|是否|有没有|能不能|可不可以")]
    private static partial Regex QuestionRegex();

    /// <summary>
    /// 动作/诉求标记词。**只用来否定「这是补充说明」**，从不用来肯定 ——
    /// 宁可少并一段（代价是界面上多一句噪音提示），也不能多并一段
    /// （代价是那件事静默消失，而静默消失恰恰是这套切分要解决的问题）。
    /// </summary>
    private static readonly string[] ActionMarkers =
    [
        "取消", "新建", "创建", "安排", "排课", "发布", "发送", "发个", "发给", "批", "审", "拒绝",
        "撤", "改", "调整", "删", "布置", "指派", "记录", "写", "填", "提交", "申请", "请假",
        "签到", "报名", "导入", "导出", "生成", "同步", "统计", "算", "列", "查", "看", "找",
        "给", "发", "要", "提醒", "设置", "设", "开", "关", "添", "加", "移", "换", "通知"
    ];

    public static SplitResult Split(string message)
    {
        var text = (message ?? string.Empty).Trim();
        if (text.Length < 4)
        {
            return new SplitResult([text], null);
        }

        var hasConnector = ConnectorRegex().IsMatch(text);

        // 先按连接词粗切，再按标点细切
        var rough = ConnectorRegex().Split(text);
        var clauses = new List<string>();

        foreach (var part in rough)
        {
            foreach (var piece in SeparatorRegex().Split(part))
            {
                var clause = piece.Trim().TrimStart('，', ',', '、').Trim();
                if (clause.Length >= 2)
                {
                    clauses.Add(clause);
                }
            }
        }

        if (clauses.Count < 2)
        {
            return new SplitResult([text], null);
        }

        // 没有连接词、也不是「动作 + 另一件事」的组合 → 当一句话
        if (!hasConnector && !HasActionClause(clauses))
        {
            return new SplitResult([text], null);
        }

        // 并回补充说明：见 MergeSupplementary
        clauses = MergeSupplementary(clauses);
        if (clauses.Count < 2)
        {
            return new SplitResult([text], null);
        }

        if (clauses.Count > MaxClauses)
        {
            clauses = clauses.Take(MaxClauses).ToList();
        }

        return new SplitResult(clauses, hasConnector ? "连接词" : "动作 + 另一件事");
    }

    /// <summary>
    /// 摘掉含指定词的那半句，把剩下的拼回来；没什么可留下的时返回空串。
    ///
    /// 「这个月一共上了多少节课，帮我导出成Excel」—— 拒绝只能拒绝「导出」这一件，
    /// 前半句不该跟着一起蒸发。
    ///
    /// ═══ 为什么不复用 <see cref="Split"/> ═══
    /// Split 要求「有连接词」或「某段是变更动作」才切，而导出类从句两个条件都不满足
    /// （Route 认不出「导出」这个待办，实测切不出来）。摘除只需要「按标点切开、
    /// 扔掉含词的那段」，判定更简单，也不需要 Split 那套防误切闸门 —— 因为这里
    /// 切错了最多是少一句提示，不会把一件事拆成两件做错。
    /// </summary>
    public static string StripClauseContaining(string? message, string word)
    {
        var text = (message ?? string.Empty).Trim();
        if (text.Length == 0 || word.Length == 0)
        {
            return string.Empty;
        }

        var clauses = SeparatorRegex().Split(text)
            .Select(p => p.Trim().TrimStart('，', ',', '、').Trim())
            .Where(p => p.Length >= 2)
            .ToList();

        // 整句切不开 → 导出就是这句话唯一的诉求，「还剩半句能查」是假的
        if (clauses.Count < 2)
        {
            return string.Empty;
        }

        var kept = clauses.Where(c => !c.Contains(word, StringComparison.OrdinalIgnoreCase)).ToList();

        // 一段都没扔掉 → 那个词跨在两段之间，摘不干净，别硬凑一句让人重问
        return kept.Count == clauses.Count ? string.Empty : string.Join('，', kept);
    }

    /// <summary>
    /// 把「补充说明」并回上一段。
    ///
    /// ═══ 为什么需要这一步 ═══
    /// 用户说「取消明天下午两点的课，家长临时有事」—— 后半句是**原因**，不是第二件事。
    /// 但切分器只认「有动作段 + 还有内容」，于是把它切成独立一段，
    /// 路由不到任何能力，最后渲染成一句「这条我没对上」。
    /// 更糟的是第一段丢了原因：模型只看到「取消明天下午两点的课」，
    /// 于是把 reason 填成「取消课程」这种废话，而不是用户真正说的那句话。
    ///
    /// ═══ 判据为什么是「能不能认出来」而不是「像不像原因」 ═══
    /// 维护一张原因词表（因为/由于/临时有事…）是问法驱动的，加一种说法就要改代码。
    /// 「这一段自己构不成一件事」是**结构判断**：既路由不到工具、也路由不到代办、
    /// 又不是提问，那它不管写的是什么，都只能是在给上一件事加条件。
    ///
    /// ═══ 三道闸都是「不并」的方向 ═══
    /// 短句（≤10 字）、无动作词、无疑问词，任一不满足就当作独立的一件事保留 ——
    /// 独立保留时若真没对上，用户会看到明确提示；被错误并回去才是彻底看不见。
    /// </summary>
    private static List<string> MergeSupplementary(List<string> clauses)
    {
        var merged = new List<string> { clauses[0] };

        for (var i = 1; i < clauses.Count; i++)
        {
            var clause = clauses[i];
            if (IsSupplementary(clause))
            {
                merged[^1] = merged[^1] + "，" + clause;
                continue;
            }

            merged.Add(clause);
        }

        return merged;
    }

    private static bool IsSupplementary(string clause)
    {
        if (clause.Length > 10)
        {
            return false;
        }

        if (QuestionRegex().IsMatch(clause))
        {
            return false;
        }

        if (ActionMarkers.Any(w => clause.Contains(w, StringComparison.Ordinal)))
        {
            return false;
        }

        var plan = AiIntentRouter.Route(clause, string.Empty);
        return plan.Tool is null && plan.Todo is null;
    }

    /// <summary>是否有一段是变更类动作（这类句子几乎必然是两件事）</summary>
    private static bool HasActionClause(List<string> clauses)
        => clauses.Any(c => AiIntentRouter.Route(c, string.Empty).Todo is not null);
}
