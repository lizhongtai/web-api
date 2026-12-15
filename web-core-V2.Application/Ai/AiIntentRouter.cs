using System.Text.RegularExpressions;

namespace web_core_V2.Application.Ai;

/// <summary>
/// 本地意图路由（零依赖兜底）。
///
/// 定位：未接大模型、或大模型超时/返回非法 JSON 时，保证对话**仍然可用**。
/// 能力边界：只认模板化问法，长句与指代解析不了 —— 这是刻意的取舍，
/// 宁可说「没听懂」，也不猜一个工具去执行。
/// </summary>
public static partial class AiIntentRouter
{
    /// <summary>把一句话翻译成 plan；识别不出返回 tool/todo 均空的 plan</summary>
    public static AiPlan Route(string message, string role)
    {
        var text = (message ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return new AiPlan { Confidence = 0 };
        }

        // ① 代办优先：出现「动作性」表达时，无论后面跟什么数据词，都只生成草稿
        var todo = MatchTodo(text);
        if (todo is not null)
        {
            return new AiPlan
            {
                Todo = todo,
                Args = ExtractTodoArgs(text),
                Confidence = 0.5
            };
        }

        // ② 只读工具
        var tool = MatchTool(text, role);
        if (tool is null)
        {
            return new AiPlan { Confidence = 0 };
        }

        return new AiPlan
        {
            Tool = tool,
            Args = ExtractArgs(tool, text),
            Confidence = 0.55
        };
    }

    /* ───────────────────────── 代办识别 ───────────────────────── */

    /// <summary>
    /// 代办识别：先判「这是不是在问」，再看「有没有动作词」。
    ///
    /// 两道关缺一不可：
    ///   · 只看动作词 → 「林小满的课后反馈怎么样」被当成「写反馈」；
    ///   · 只看疑问词 → 「帮我看看作业还没批的有几份」被漏掉。
    /// </summary>
    private static string? MatchTodo(string text)
    {
        var asking = IsAsking(text);

        // 通知与取消可能同时出现，靠**出现位置**判断哪句是主句：
        // 「发个通知说明天停课」主句是发通知；「取消明天的课再发通知」主句是取消。
        var noticeAt = IndexOfAny(text, "通知", "公告", "群发");
        var cancelAt = IndexOfAny(text, "取消", "停课", "不上了", "撤掉");
        var hasNoticeVerb = Has(text, "发", "群发", "推送", "告知", "通知家长", "通知学生");

        if (!asking && noticeAt >= 0 && hasNoticeVerb && (cancelAt < 0 || noticeAt < cancelAt))
        {
            return "notice.publish";
        }

        if (!asking && cancelAt >= 0)
        {
            return "schedule.cancel";
        }

        if (!asking && Has(text, "请假", "请个假"))
        {
            return "schedule.leave";
        }

        if (!asking && Has(text, "布置", "留作业", "发作业", "出题"))
        {
            return "homework.publish";
        }

        // 「写/填/补/记/录」+「反馈/评价」成对出现才算代办 ——
        // 单看「反馈」会把「课后反馈怎么样」这种纯查询抢走。
        if (!asking && Has(text, "反馈", "评价") && Has(text, "写", "填", "补", "记", "录"))
        {
            return "feedback.write";
        }

        if (!asking && Has(text, "排课", "安排一节", "加一节", "调课", "约课", "排一节"))
        {
            return "schedule.create";
        }

        return null;
    }

    /// <summary>
    /// 询问语气：出现这些词就优先当查询，不当事办。
    /// 也被 <see cref="AiGuard"/> 复用来区分「要我做」与「问能不能做」——
    /// 前者答「我不做」，后者答「没有这个入口」，语气错了同样算答非所问。
    /// </summary>
    public static bool IsAsking(string text)
        => Has(text, "怎么样", "如何", "多少", "几节", "几门", "几个", "几份", "哪些",
                  "有没有", "是不是", "情况", "吗", "？", "?");

    /// <summary>
    /// 问的是助手本身（「你能干什么 / 你是谁 / 怎么用」），不是任何一份数据。
    ///
    /// 判得刻意窄：整句要短，且不能带业务名词 ——
    /// 「你好，帮我把张三的课时清空」也是寒暄开头，那句是要办事的，必须走正常链路。
    /// 命中之所以值得单独一条路：这类句子中「查不了」的兜底文案是个死胡同，
    /// 而欢迎卡本来就把能问的都列出来了；顺带还省下一次 4 秒的模型往返。
    /// </summary>
    public static bool IsCapabilityAsk(string? message)
    {
        var text = (message ?? string.Empty).Trim();
        if (text.Length is 0 or > MaxCapabilityLength)
        {
            return false;
        }

        return Has(text, CapabilityWords) && !Has(text, BusinessWords);
    }

    /// <summary>单独成句时才当成「在问我能做什么」的上限</summary>
    private const int MaxCapabilityLength = 12;

    private static readonly string[] CapabilityWords =
    [
        "你是谁", "你能干", "你能做", "你会什", "你能帮", "能干什么", "有什么用", "有什么功能",
        "怎么用", "怎么问", "使用说明", "帮助", "菜单", "你能查", "你可以查", "功能",
        "你好", "您好", "哈喽", "嗨", "在吗", "在不在", "早上好", "下午好", "晚上好", "hello", "hi "
    ];

    /// <summary>出现任何一个业务名词，就说明这句话里有真要查的东西</summary>
    private static readonly string[] BusinessWords =
    [
        "课", "作业", "学员", "学生", "孩子", "出勤", "考勤", "反馈", "通知", "请假",
        "课时", "成绩", "统计", "报名", "班", "月", "周", "今", "明", "昨", "张", "李", "王"
    ];

    private static int IndexOfAny(string text, params string[] words)
    {
        var best = -1;
        foreach (var w in words)
        {
            var i = text.IndexOf(w, StringComparison.Ordinal);
            if (i >= 0 && (best < 0 || i < best))
            {
                best = i;
            }
        }

        return best;
    }

    private static Dictionary<string, string> ExtractTodoArgs(string text)
    {
        var args = new Dictionary<string, string>();

        var range = MatchRangeKey(text);
        if (range is not null)
        {
            args["range"] = range;
        }

        return args;
    }

    /* ───────────────────────── 工具识别 ───────────────────────── */

    private static string? MatchTool(string text, string role)
    {
        var name = ExtractName(text);
        var named = LooksLikeName(name);
        var hasGradeWord = Has(text, "批改", "没批", "未批", "待批", "批一下", "批作业", "没交", "未交");

        if (Has(text, "出勤", "考勤", "到课", "缺勤", "迟到"))
        {
            return "student_attendance";
        }

        if (Has(text, "反馈", "表现", "评价", "学得怎么样"))
        {
            return "student_feedback";
        }

        if (Has(text, "下一节", "下次课", "下一次课", "下一个课", "接下来上什么"))
        {
            return role switch
            {
                "STUDENT" => "my_dashboard",
                "PARENT" => "parent_children",
                _ => "teacher_overview"
            };
        }

        if (Has(text, "作业"))
        {
            // 学生问「我的作业」= 本人作业清单；老师未点名 = 作业看板
            if (role == "STUDENT")
            {
                return hasGradeWord ? "homework_board" : "student_homework";
            }

            // 「批改 / 没批 / 待批」是老师侧的**待办视角**，一定不是具体某个学生的作业。
            // 早期没有这一档，「有哪些作业还没批」被当成「还没批」这个学生的作业。
            if (hasGradeWord)
            {
                return "homework_board";
            }

            return role == "PARENT" || named ? "student_homework" : "homework_board";
        }

        // ── 组合查询的本地兜底 ──
        // 这几类问法具体工具答不了（都要排序 / 分组 / 合计 / 比例）。
        // 大模型在线时直接返回 query；这里保证**降级之后答案还是同一个形状**，
        // 而不是掉进下面的「课时」规则去答一个余额数字 —— 那正是最典型的答非所问。
        if (role != "STUDENT" && Has(text, "提交率", "完成率"))
        {
            return "query";
        }

        if (role != "STUDENT" && Has(text, "最少", "最多", "排序", "排名", "从少到多", "从多到少"))
        {
            return "query";
        }

        if (role != "STUDENT" && Has(text, "每门课", "各几节", "每科", "按课程分"))
        {
            return "query";
        }

        if (role != "STUDENT" && Has(text, "一共", "合计", "总共", "总计") && Has(text, "课时"))
        {
            return "query";
        }

        if (Has(text, "还剩", "剩余", "剩多少", "剩下多少", "还有多少课", "课时"))
        {
            // 家长未点名 → 先给「我的孩子」总览；点名了才查具体课时
            if (role == "PARENT" && !named)
            {
                return "parent_children";
            }

            return "student_hours";
        }

        // 「几个学生 / 我的学员 / 花名册」问的是**人数**，不是课程数。
        // 必须排在「课时」之后：否则「我的学生还剩多少课时」会被当成问名册。
        if (role != "STUDENT"
            && Has(text, "几个学生", "几个学员", "几个娃", "多少学生", "多少学员",
                        "我的学生", "我的学员", "花名册", "学生名单", "学员名单"))
        {
            return role == "PARENT" ? "parent_children" : "student_list";
        }

        if (Has(text, "请假", "审批") && role != "STUDENT")
        {
            return "leave_board";
        }

        if (Has(text, "我的课程", "带了哪些", "课程清单", "教哪些", "开了哪些课"))
        {
            return "course_list";
        }

        if (Has(text, "孩子", "我的娃", "小孩"))
        {
            return "parent_children";
        }

        if (Has(text, "课表", "课程表", "有什么课", "几节课", "排了", "上课安排", "档期"))
        {
            if (Has(text, "待办", "待处理", "要处理", "忙不忙", "概览"))
            {
                return "teacher_overview";
            }

            return MatchRangeKey(text) is null && Has(text, "今天", "明天", "昨天", "后天")
                ? "today_schedule"
                : "range_schedule";
        }

        if (Has(text, "概览", "待办", "待处理", "要处理", "忙不忙", "今天"))
        {
            return "teacher_overview";
        }

        return role == "STUDENT" ? "my_dashboard" : null;
    }

    /// <summary>2~4 个汉字且不含业务词 → 当成点了名</summary>
    private static bool LooksLikeName(string token)
    {
        if (token.Length is < 2 or > 4)
        {
            return false;
        }

        if (StopWords.Contains(token))
        {
            return false;
        }

        return token.All(c => c >= 0x4E00 && c <= 0x9FFF);
    }

    private static Dictionary<string, string> ExtractArgs(string tool, string text)
    {
        var args = new Dictionary<string, string>();
        var range = MatchRangeKey(text);

        switch (tool)
        {
            case "today_schedule":
                args["date"] = Has(text, "明天") ? "tomorrow"
                    : Has(text, "昨天") ? "yesterday"
                    : Has(text, "后天") ? "后天"
                    : "today";
                break;

            case "range_schedule":
                args["range"] = range ?? "this_week";
                break;

            case "student_attendance":
                args["range"] = range ?? "this_month";
                args["student"] = ExtractName(text);
                break;

            case "query":
                // 只在降级路径用，判据宁可粗一点：本地没有模型可问，
                // 答错一个「形状」比答成另一件事要好。
                if (Has(text, "提交率", "完成率"))
                {
                    args["entity"] = "homework";
                    args["metric"] = "rate";
                    break;
                }

                if (Has(text, "每门课", "各几节", "每科", "按课程分"))
                {
                    args["entity"] = "schedule";
                    args["metric"] = "count";
                    args["group"] = "course";
                    args["range"] = range ?? "this_week";
                    break;
                }

                if (Has(text, "一共", "合计", "总共", "总计"))
                {
                    args["entity"] = "student";
                    args["metric"] = "sum";
                    break;
                }

                args["entity"] = "student";
                args["metric"] = "list";
                args["order"] = Has(text, "最多", "从多到少") ? "hours_desc" : "hours_asc";
                break;

            case "student_hours":
            case "student_homework":
            case "student_feedback":
                args["student"] = ExtractName(text);
                break;
        }

        return args.Where(kv => !string.IsNullOrWhiteSpace(kv.Value))
            .ToDictionary(kv => kv.Key, kv => kv.Value);
    }

    /* ───────────────────────── 词法辅助 ───────────────────────── */

    /// <summary>时间范围关键词 → ParseRange 的 range 键</summary>
    public static string? MatchRangeKey(string text)
    {
        // 「周末」必须排在「下周 / 上周 / 这周」**之前**：
        // 「下周末」里含有「下周」，先匹配周就会把周末两天放大成整整一周。
        if (Has(text, "下周末", "下个周末")) return "next_weekend";
        if (Has(text, "上周末", "上个周末")) return "last_weekend";
        if (Has(text, "这周末", "这个周末", "本周末", "周末")) return "this_weekend";
        // 「下下周」同样必须排在「下周」之前：「下下周」里含有「下周」，
        // 先匹配下周就把再下一周读成了下周 —— 和上面那个坑是同一个。
        if (Has(text, "下下周", "下下个星期", "大下周")) return "week_after_next";
        if (Has(text, "上上周", "上上个星期", "大上周")) return "week_before_last";
        if (Has(text, "下周")) return "next_week";
        if (Has(text, "上周")) return "last_week";
        if (Has(text, "这周", "本周", "这个星期")) return "this_week";
        if (Has(text, "下个月", "下月")) return "next_month";
        if (Has(text, "上个月", "上月")) return "last_month";
        if (Has(text, "这个月", "本月")) return "this_month";
        if (Has(text, "近一周", "近7天", "近七天", "最近一周", "一周内")) return "7d";
        if (Has(text, "近一个月", "近30天", "近三十天", "最近一个月", "一个月内")) return "30d";
        return null;
    }

    /// <summary>
    /// 从问句里剥出学生姓名。
    /// 做法是「删掉所有已知的疑问/业务词，剩下的那段就是名字」——
    /// 比正向提取更耐改：新增问法只要往 Noise 里加词，不用重写规则。
    /// </summary>
    public static string ExtractName(string text)
    {
        var s = text;
        foreach (var pattern in NoisePatterns())
        {
            s = pattern.Replace(s, " ");
        }

        s = Punctuation().Replace(s, " ");
        var tokens = s.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(t => t.Length >= 2 && !StopWords.Contains(t) && !LooksLikeNoise(t))
            .ToArray();

        // 取最靠后的一个（中文问句通常「帮我查一下 + 姓名 + 的数据」）
        return tokens.Length == 0 ? string.Empty : tokens[^1];
    }

    /// <summary>
    /// 残片过滤：噪声词删完之后常留下「还没批」「有哪些」「怎么样」这类碎片，
    /// 只靠 <see cref="StopWords"/> 的整词相等挡不住它们，
    /// 于是「有哪些作业还没批」会被判成「点了名叫<还没批>的学员」。
    /// 姓名是 2~4 个汉字，几乎不可能包含疑问词或业务动词，所以用子串判定是安全的。
    /// </summary>
    private static bool LooksLikeNoise(string token)
        => NameNoiseWords.Any(w => token.Contains(w, StringComparison.Ordinal));

    private static bool Has(string text, params string[] words)
        => words.Any(w => text.Contains(w, StringComparison.Ordinal));

    private static readonly HashSet<string> StopWords =
    [
        "帮我", "我想", "可以", "一下", "看看", "查查", "查询", "统计", "数据", "情况", "怎么样",
        "多少", "什么", "这个", "那个", "还有", "目前", "现在", "最近", "今天", "明天", "昨天",
        "孩子", "学生", "同学", "他们", "我们", "老师", "课时", "作业", "出勤", "考勤", "反馈"
    ];

    /// <summary>姓名残片黑名单：命中任意一条即判定「这不是人名」（子串匹配）</summary>
    private static readonly string[] NameNoiseWords =
    [
        "哪些", "哪个", "什么", "怎么", "如何", "多少", "几节", "几门", "几个", "几份",
        "有没有", "是不是", "还没", "没有", "没批", "未批", "待批", "批改", "批一下", "批作业",
        "没交", "未交", "没做", "没写", "提交", "完成", "情况", "记录", "时候", "时间",
        "所有", "全部", "帮我", "我想", "这个", "那个", "还有", "目前", "现在",
        "安排", "布置", "一下", "看看", "查查", "查询", "统计",
        // 亲属称谓与时间词：家长说「孩子最近的作业完成情况」时，
        // 噪声正则剥完会剩下「孩子最近」，必须整体判掉，否则被当成一个叫「孩子最近」的学员。
        "孩子", "我的", "我家", "他的", "她的", "最近", "近期", "今天", "明天", "昨天",
        "这个月", "本月", "上个月", "这周", "本周", "下周", "上周",
        // 语气助词与疑问/最高级单字（子串匹配）。实测两句都是被漏掉才答成荒谬结果的：
        //   「那他作业交了吗」剩下「交了吗」→ 回「没找到叫「交了吗」的学生」
        //   「谁这周出勤最差」剩下「最差」  → 回「没找到叫「最差」的学生」
        // 人名里不会出现这几个字，误伤的最大代价只是「不前置、改问模型」，慢一点但不会答错。
        "吗", "嘛", "呢", "吧", "谁", "最", "咋", "怎", "哪", "几"
    ];

    private static IEnumerable<Regex> NoisePatterns() =>
    [
        Leading(), HoursAsk(), AttendanceAsk(), HomeworkAsk(), FeedbackAsk(), GradeAsk(), TrailingMark()
    ];

    [GeneratedRegex(@"^(帮我|我想|我要|请|麻烦|能不能|可以|查一下|看一下|看看|查|看|告诉我|问一下|请问)+")]
    private static partial Regex Leading();

    [GeneratedRegex(@"(还剩|剩余|剩下|还有|还差|还有多少|剩多少)(多少|几)?(个)?(课时|小时|节课)?")]
    private static partial Regex HoursAsk();

    [GeneratedRegex(@"(这个月|本月|上个月|上月|这周|本周|上周|下周|近\d+天|最近)?(的)?(出勤|考勤|到课|缺勤|迟到)(率|情况|记录)?(怎么样|如何|是多少|多少)?")]
    private static partial Regex AttendanceAsk();

    [GeneratedRegex(@"(的)?(作业)(完成情况|提交情况|情况|怎么样|做了没|交了没)?")]
    private static partial Regex HomeworkAsk();

    // 「课堂」「课后」「课上」都要吃掉 —— 只写「课堂」时，
    // 「给林小满写课后反馈」会剥出「给林小满写课后」这么个假姓名。
    [GeneratedRegex(@"(最近|上次|近期)?(的)?(课堂|课后|课上)?(的)?(反馈|表现|评价|学习情况)(怎么样|如何|记录)?")]
    private static partial Regex FeedbackAsk();

    // 待批改视角的残片，同样要先删掉，否则会被当成姓名
    [GeneratedRegex(@"(批改|没批|未批|待批|批一下|批作业|没交|未交|没做完|还没做完)")]
    private static partial Regex GradeAsk();

    [GeneratedRegex(@"(的)?(数据|信息|资料|记录)$")]
    private static partial Regex TrailingMark();

    [GeneratedRegex(@"[，。！？、；：""''（）()\s]+")]
    private static partial Regex Punctuation();
}
