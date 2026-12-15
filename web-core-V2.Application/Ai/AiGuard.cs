namespace web_core_V2.Application.Ai;

/// <summary>一次越界判定：命中了哪个写动作，以及该去哪儿做。</summary>
/// <param name="Verb">命中的动词（回显给用户，让他确认「我拦的是你说的这件事」）</param>
/// <param name="Target">正确的操作入口（去哪里能做成这件事）</param>
/// <param name="Asking">是不是在问「能不能做」——决定措辞，两种语气答法不同</param>
public sealed record AiRefusal(string Verb, string Target, bool Asking);

/// <summary>
/// 越界写意图拦截 —— 明确拒绝，而不是答非所问。
///
/// ═══ 为什么需要这一层 ═══
/// 「把张三的课时清空」这句话里有个名词「课时」，本地规则一看到就路由到
/// <c>student_hours</c>（只读查询），于是它老老实实报了个余额 —— 用户的要求被
/// 悄悄换成了另一个问题。安全上没错（本来也没写库），但对话变成了自说自话。
///
/// ═══ 契约（与 AiCatalog 一一对应）═══
///   只有 <see cref="AiCatalog.Todos"/> 里登记过入口的动作，才可能被回答成「待办草稿」；
///   其余一切写意图，在这里拦下并说清楚三件事：不做、为什么、去哪儿做。
///
/// ═══ 词表刻意收窄 ═══
/// 只收「系统里确实没有对应入口」的破坏性动词。像「取消/停课/请假/布置作业/发通知/写反馈」
/// 都有代办入口，交给 <see cref="AiIntentRouter"/> 正常生成草稿，**绝不能**在这里拦。
/// 宁可漏掉一句怪话（退回兜底文案），也不能把合法代办误判成越界。
/// </summary>
public static class AiGuard
{
    /// <summary>
    /// 词表 → 该动作的正确入口。
    /// Target 只写「去哪儿」，不带解释 —— 它会被拼进「请到{Target}亲手操作」，
    /// 塞括号会变成「请到原数据页面（对话里没有清空入口）亲手操作」这种念不顺的句子。
    /// 「对话里没有这个入口」由回复正文负责说。
    /// </summary>
    private static readonly (string[] Words, string Target)[] WriteGroups =
    [
        (["清空", "清零", "清掉", "抹掉", "抹去", "覆盖", "清一下"],
            "学员详情或原数据页面"),

        (["删除", "删掉", "删了", "移除", "去掉", "作废", "批量删"],
            "对应的列表页"),

        (["修改", "改成", "改掉", "改为", "改到", "调到", "调整为", "调整课时", "调整一下"],
            "原业务页面的编辑入口"),

        (["设为", "设置为", "设置成", "置为", "更新为", "更新成", "替换成", "换成"],
            "原业务页面的编辑入口"),

        (["重置", "还原", "恢复成", "回滚", "撤销", "撤回"],
            "原业务页面"),

        (["退费", "退款", "退钱", "扣课时", "加课时", "减课时", "扣费", "冲正"],
            "学员详情里的课时管理"),

        (["停用", "禁用", "启用", "锁定", "解锁", "归档"],
            "对应的管理页面"),

        // 「批量」「一键」不进词表：「一键排课」是合法的排课代办，
        // 收进来会把「帮我批量排课」误判成越界。
        (["直接改", "直接删", "直接帮我改", "强制改"], "原业务页面")
    ];

    /// <summary>
    /// 判一条消息是不是越界写请求。命中返回判定，否则 null（放行）。
    ///
    /// 否定语境不算：「不要删除」「别改掉」这类是在确认边界，不是在要求执行。
    /// 这类句子既不该拒绝，也不该当成代办，交给正常路由即可。
    /// </summary>
    public static AiRefusal? Screen(string? message)
    {
        var text = (message ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return null;
        }

        foreach (var (words, target) in WriteGroups)
        {
            foreach (var word in words)
            {
                var idx = text.IndexOf(word, StringComparison.Ordinal);
                if (idx < 0 || IsNegated(text, idx))
                {
                    continue;
                }

                return new AiRefusal(word, target, AiIntentRouter.IsAsking(text));
            }
        }

        return null;
    }

    /// <summary>命中词前面两个字里出现否定词 → 不是要求执行</summary>
    private static bool IsNegated(string text, int idx)
    {
        var from = Math.Max(0, idx - 2);
        var prefix = text[from..idx];
        return prefix.Contains('不') || prefix.Contains('别')
               || prefix.Contains('勿') || prefix.Contains('没');
    }

    /* ───────────────────────── 输出形态 ───────────────────────── */

    /// <summary>一次「输出形态」判定：用户要的是文件，而对话只能给卡片。</summary>
    public sealed record AiOutputRefusal(string Verb);

    /// <summary>
    /// 要文件 / 报表 / 打印的词。
    ///
    /// 这不是又一份「问法关键词表」—— 它判的是**输出形态**，不是内容。
    /// 「导出学生名单」和「导出作业」是同一件事：对话里没有文件出口。
    /// 而模型面对这类要求会挑一个最接近的工具（student_list）答个名单，
    /// 看起来像照做了，用户要的东西一样没拿到 —— 这正是最难发现的答非所问。
    /// </summary>
    private static readonly string[] ExportWords =
    [
        "导出", "下载", "excel", "xlsx", "csv", "pdf",
        "报表", "打印", "生成报告", "出一份报告", "做成表格", "整理成表", "发我一份"
    ];

    public static AiOutputRefusal? ScreenExport(string? message)
    {
        var text = (message ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return null;
        }

        foreach (var word in ExportWords)
        {
            if (text.Contains(word, StringComparison.OrdinalIgnoreCase))
            {
                return new AiOutputRefusal(word);
            }
        }

        return null;
    }
}
