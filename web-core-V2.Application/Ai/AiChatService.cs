using web_core_V2.Core.Common;
using web_core_V2.Core.Domain.Constants;

namespace web_core_V2.Application.Ai;

/// <summary>
/// AI 对话编排。
///
/// ═══ 安全边界（本类只读业务库）═══
///   · <see cref="AiCatalog.Tools"/> 只读；
///   · 写动作全部走 <see cref="AiActionService"/>：先出确认卡，用户点了才执行，
///     执行又是以当前用户身份**转发原请求**到既有端点 —— 权限、操作日志、状态机闸门一样不少；
///   · 大模型返回的 tool / todo 一律先用目录复核，未登记的忽略。
///
/// ═══ 一次请求的流水线 ═══
///   内容安全（入）→ 配额 → 越界拦截 → 规划 → 主意图 → 其余意图 → 润色 → 内容安全（出）
///   → 落库 → 计量
/// 顺序不是随意的：安全要在解析之前（否则「把张三的课时清空」里的名词会被路由成一个查询，
/// 用户要的事被悄悄换成了另一个问题），计量要在最后（失败也要记账）。
/// </summary>
public sealed class AiChatService(
    IAiPlanner planner,
    AiToolkit toolkit,
    AiSessionStore sessions,
    AiActionService actions,
    IAiContentSafety safety,
    AiUsageService usage,
    AiCircuitBreaker breaker,
    AiLocalFirstPolicy localFirst,
    ILogger<AiChatService> logger)
{
    private const int MaxMessageLength = 500;

    /// <summary>一轮回答存进上下文时保留的开头长度（不是给用户看的长度）</summary>
    private const int HistoryReplyChars = 400;

    public async Task<AiCapabilityDto> CapabilitiesAsync()
    {
        var role = toolkit.PrimaryRole();
        var sample = await toolkit.SampleStudentNameAsync();
        return AiCatalog.CapabilitiesFor(role, LocalOnly, sample);
    }

    /// <summary>「现在实际走的是本地规则」—— 没配大模型，或大模型正在熔断冷却中</summary>
    private bool LocalOnly => !planner.Enabled || breaker.IsOpen;

    public async Task<List<string>> StartersAsync()
    {
        var role = toolkit.PrimaryRole();
        var sample = await toolkit.SampleStudentNameAsync();
        return AiCatalog.StarterQuestions(role, sample);
    }

    /// <summary>
    /// 只把会话准备好并返回 Id。
    /// 流式端点需要它：<c>ack</c> 事件要立刻带出 conversationId，
    /// 不能等整条回答跑完才有 Id —— 那样第一个字节就等于零价值。
    /// </summary>
    public Task<string> EnsureConversationAsync(string? conversationId)
        => sessions.EnsureAsync(conversationId);

    /// <summary>
    /// 不查库、不调模型的「预判理解」（毫秒级）。
    ///
    /// 流式端点用它先把一行理解回显推给用户：真正的规划要 2 秒，
    /// 而这一行只要 1 毫秒 —— 先让用户看到「它把我这句话理解成了什么」，
    /// 错得看得出来，就不会干等 2 秒再发现答非所问。
    /// 规划完成后若结论变了，会再推一次 <c>interp</c> 覆盖它。
    /// </summary>
    public string? PeekInterpretation(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return null;
        }

        var plan = AiIntentRouter.Route(message, toolkit.PrimaryRole());

        if (plan.Tool is { } tool && AiCatalog.FindTool(tool) is { } toolDef)
        {
            return toolDef.Title;
        }

        if (plan.Todo is { } todo && AiCatalog.FindTodo(todo) is { } todoDef)
        {
            return todoDef.Title;
        }

        return null;
    }

    public Task<AiChatResult> ChatAsync(AiChatInput input, CancellationToken ct = default)
        => ChatAsync(input, onStage: null, ct);

    public async Task<AiChatResult> ChatAsync(
        AiChatInput input,
        Func<string, string, Task>? onStage,
        CancellationToken ct = default)
    {
        var role = toolkit.PrimaryRole();
        var message = (input.Message ?? string.Empty).Trim();

        if (message.Length > MaxMessageLength)
        {
            message = message[..MaxMessageLength];
        }

        var convId = await sessions.EnsureAsync(input.ConversationId);

        if (message.Length == 0)
        {
            return await WelcomeAsync(convId, role);
        }

        // ① 入站内容安全：先拦再解析。
        // 放在解析之后已经晚了 —— 违规内容会先被路由成一个查询，然后一本正经地答出来。
        var inbound = await safety.ScreenAsync(message, AiSafetyScene.UserInput, ct);
        if (inbound.Blocked)
        {
            var blocked = BuildSafetyResult(convId, inbound.Reason, inbound.Crisis);
            await FinishAsync(convId, message, blocked, new AiUsageRecord
            {
                ConversationKey = convId,
                Role = role,
                Outcome = "blocked",
                Note = inbound.Reason,
                Question = message,
                LocalOnly = LocalOnly
            });
            return blocked;
        }

        // 「你能干什么 / 你是谁」问的是助手本身，句里没有要查的数据，
        // 落到「这句我没对上」是个死胡同（用户问你能干什么，你答没对上），欢迎卡本来就把能问的列全了。
        //
        // ⚠️ 必须排在 ① 入站安全**之后**：这条捷径不查库、不进日志，
        // 「想自杀，你是谁」这种句子若先被它接走，危机提示就再也没有第二次机会被识别。
        if (AiIntentRouter.IsCapabilityAsk(message))
        {
            return await WelcomeAsync(convId, role);
        }

        // ② 单用户日配额：成本是线性的，没有闸门就只能靠感觉
        var used = await usage.TodayCountAsync();
        if (usage.DailyQuota > 0 && used >= usage.DailyQuota)
        {
            var limited = BuildQuotaResult(convId, role, usage.DailyQuota);
            await FinishAsync(convId, message, limited, new AiUsageRecord
            {
                ConversationKey = convId,
                Role = role,
                Outcome = "blocked",
                Note = "quota",
                Question = message,
                LocalOnly = LocalOnly
            });
            return limited;
        }

        // ③ 越界写请求：在解析之前就拦。
        // 位置很关键 —— 放在路由之后已经晚了：「把张三的课时清空」里有个名词「课时」，
        // 本地规则会老老实实路由到 student_hours，于是答出来的是余额数字。
        if (AiGuard.Screen(message) is { } refusal)
        {
            var refused = await RefuseAsync(convId, refusal, role);
            await FinishAsync(convId, message, refused, new AiUsageRecord
            {
                ConversationKey = convId,
                Role = role,
                Outcome = "refused",
                Note = refusal.Verb,
                Question = message,
                LocalOnly = LocalOnly
            });
            return refused;
        }

        // ④ 要文件、要报表：对话只有卡片，没有导出能力。
        if (AiGuard.ScreenExport(message) is { } export)
        {
            var noFile = await NoExportAsync(convId, export.Verb, role, message);
            await FinishAsync(convId, message, noFile, new AiUsageRecord
            {
                ConversationKey = convId,
                Role = role,
                Outcome = "refused",
                Note = "export",
                Question = message,
                LocalOnly = LocalOnly
            });
            return noFile;
        }

        // ⑤ 规划
        if (onStage is not null) await onStage("planning", "正在理解你的问题…");
        var history = await sessions.HistoryAsync(convId);
        var planned = await PlanAsync(message, role, history, input.ForceModel, ct);

        // ⑥ 多意图判定：先看这句话是不是装了两件事
        var split = AiIntentSplitter.Split(message);
        var primaryIntent = message;
        var plan = planned.Plan;

        if (split.IsSplit)
        {
            // 模型对**整句**的规划常常把两件事糊成一件（实测「取消明天的课再帮我看看作业」
            // 被它当成「查明天的课」）。分段之后，第一段的本地路由更可信：
            // 只要它给出了目标、且与模型的整句规划不一致，就以分段结果为准。
            var firstLocal = AiIntentRouter.Route(split.Clauses[0], role);
            if (HasTarget(firstLocal) && !SameTarget(firstLocal, plan))
            {
                plan = firstLocal;
                logger.LogDebug("[AI] 多意图：以第一段的分段规划为准（{Tool}/{Todo}）", plan.Tool, plan.Todo);
            }

            primaryIntent = split.Clauses[0];
        }

        // ⑦ 主意图
        if (onStage is not null) await onStage("querying", "正在翻查课表与教学记录…");
        var primary = await HandlePlanAsync(convId, primaryIntent, role, plan);

        // ⑧ 其余意图：第二件事**不许静默消失**
        var extras = await HandleExtraIntentsAsync(convId, role, split, primary);
        if (onStage is not null) await onStage("composing", "已查到结果 · 正在整理回答…");

        var result = new AiChatResult
        {
            ConversationId = convId,
            Reply = primary.Reply,
            Track = primary.Track,
            ToolName = primary.ToolName,
            Cards = primary.Cards,
            Interpretation = primary.Interpretation,
            Suggestions = primary.Suggestions,
            Results = [primary, .. extras],
            LocalOnly = LocalOnly,
            // 三态要分清：local=本地前置（快，等价）、local-fallback=模型不可用时的兜底（慢，可能答偏）、
            // model=正常模型规划。前端据此决定要不要提示「现在是降级模式」。
            Route = planned.LocalShortcut ? "local" : LocalOnly ? "local-fallback" : "model"
        };

        // ⑧ 失败态：熔断/超时/解析失败不能都读成「没能连上助手」
        result.Failure = BuildFailure(planned, result);

        // ⑨ 可选润色：只改措辞，不改数据；失败静默保留原文。
        // 前置命中时**必须跳过** —— 为了让措辞更好看再调一次模型，
        // 等于把刚省下的 2600ms 和 4000 token 原价买回来。
        var totalUsage = planned.Meta.Usage;
        if (planner.Enabled && !breaker.IsOpen && !planned.LocalShortcut
            && result.Cards.Count > 0 && result.Results.Count == 1)
        {
            var (polished, polishUsage) = await planner.PolishWithUsageAsync(result.Reply, ct);
            totalUsage = totalUsage.Add(polishUsage);
            if (!string.IsNullOrWhiteSpace(polished))
            {
                result.Reply = polished.Trim();
                result.Results[0].Reply = result.Reply;
            }
        }

        // ⑩ 出站内容安全：AI 说的话同样要过一遍
        var outbound = await safety.ScreenAsync(
            string.Join('\n', result.Results.Select(x => x.Reply).Where(x => !string.IsNullOrWhiteSpace(x))),
            AiSafetyScene.AssistantReply,
            ct);

        if (outbound.Blocked)
        {
            var replaced = BuildSafetyResult(convId, outbound.Reason, outbound.Crisis);
            await FinishAsync(convId, message, replaced, new AiUsageRecord
            {
                ConversationKey = convId,
                Role = role,
                Outcome = "blocked",
                Note = "出站：" + outbound.Reason,
                Question = message,
                ToolName = result.ToolName,
                LocalOnly = LocalOnly
            });
            return replaced;
        }

        await FinishAsync(convId, message, result, new AiUsageRecord
        {
            ConversationKey = convId,
            Role = role,
            ToolName = result.ToolName,
            ActionCode = primary.Track == "confirm" ? primary.Cards.FirstOrDefault()?.Confirm?.Action : null,
            ActionExecuted = false,
            IntentCount = result.Results.Count,
            PlannerMs = planned.Meta.ElapsedMs,
            Usage = totalUsage,
            LocalOnly = LocalOnly,
            Route = result.Route,
            Outcome = outbound.Degraded || inbound.Degraded ? "degraded" : "ok",
            Note = outbound.Reason ?? inbound.Reason,
            Question = message
        });

        return result;
    }

    /// <summary>
    /// 收尾：持久化上下文 + 记一条流水。
    /// 两者都不允许抛异常 —— 记账和记忆失败不该让一次已经成功的回答变成失败。
    /// </summary>
    private async Task FinishAsync(string convId, string message, AiChatResult result, AiUsageRecord record)
    {
        try
        {
            await sessions.AppendAsync(convId, "user", message);
            await sessions.AppendAsync(convId, "assistant", Summarize(result));
            await usage.RecordAsync(record);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[AI] 收尾失败（回答已生成，不影响本次结果）");
        }
    }

    /// <summary>
    /// 存进上下文的不是整段回复（卡片已经够长了），而是「这轮干了什么 + 关键实体」。
    /// 下一轮真正需要的是「刚才说的是哪个学生」，不是当时的排版。
    /// </summary>
    private static string Summarize(AiChatResult result)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(result.Interpretation))
        {
            parts.Add(result.Interpretation!);
        }

        // 400 而不是 120：一句「找到 3 个叫张伟的学员：张伟（三年级）、张伟（初二）…」
        // 截到 120 字正好停在名单中间，下一轮「第二个」就没了参照物。
        // 放长不会失控 —— 模型侧还有一道 HistoryCharBudget 总闸，超了从最旧的丢。
        var head = result.Reply.Length <= HistoryReplyChars ? result.Reply : result.Reply[..HistoryReplyChars] + "…";
        parts.Add(head);

        if (result.Results.Count > 1)
        {
            parts.Add($"(本轮共 {result.Results.Count} 件事)");
        }

        return string.Join(" ｜ ", parts);
    }

    /* ═══════════════════════ 规划与失败归因 ═══════════════════════ */

    private sealed record Planned(AiPlan? Plan, AiPlanResult Meta)
    {
        /// <summary>
        /// 本地规则前置命中（这一条**没有调模型**）。
        ///
        /// 必须与 <see cref="AiPlanResult.Status"/> 分开记：前置命中既不是「没接大模型」，
        /// 也不是任何一种失败 —— 混进 status 会让 <see cref="BuildFailure"/> 把它说成故障，
        /// 混进 LocalOnly 又会让用户看到「本地规则模式」的降级提示。
        /// </summary>
        public bool LocalShortcut { get; init; }
    }

    private async Task<Planned> PlanAsync(
        string message,
        string role,
        AiSessionHistory history,
        bool forceModel,
        CancellationToken ct)
    {
        // 熔断中直接走本地：远端已经不可用，没必要让用户每条消息再等一个超时
        if (planner.Enabled && !breaker.IsOpen)
        {
            // ⓪ 本地规则前置：白名单内的短问法（「今天有几节课」这类）本地就答得对，
            //    没必要花 2600ms / 4000 token 让模型确认一遍。闸门见 AiLocalFirst。
            if (!forceModel && localFirst.Enabled)
            {
                var sw = global::System.Diagnostics.Stopwatch.StartNew();
                var hit = AiLocalFirst.TryRoute(message, role, out var quick, out var skipReason);
                sw.Stop();

                if (hit)
                {
                    logger.LogInformation("[AI-LOCAL] 前置命中 {Tool}／{Ms}ms：「{Message}」",
                        quick.Tool, sw.ElapsedMilliseconds, message);

                    return new Planned(quick, new AiPlanResult
                    {
                        Status = AiCallStatus.NotCalled,
                        ElapsedMs = (int)sw.ElapsedMilliseconds
                    })
                    {
                        LocalShortcut = true
                    };
                }

                logger.LogDebug("[AI-LOCAL] 不前置（{Reason}），交给模型", skipReason);
            }

            // 注意：短路时**必须**把 CircuitOpen 带出去。
            // 早先这里返回的是 NotCalled，而 BuildFailure 把 NotCalled 读成「没接大模型，不报错」——
            // 结果熔断期间用户拿到的是一条本地规则答案，既没有说明也没有重试入口，
            // 看起来就像「助手变笨了」。这正是失败态要区分的第三种情况。
            // （PlanAsync 内部也有一层 IsOpen 判断，那层的返回值只在计划调用中途熔断时才会用到。）

            var input = new AiPlannerInput
            {
                Role = role,
                Message = message,
                History = history.Turns.ToList(),
                Summary = history.Summary,
                Tools = AiCatalog.Tools.Where(t => t.Roles.Contains(role)).ToArray(),
                Todos = AiCatalog.Todos.Where(t => t.Roles.Contains(role)).ToArray()
            };

            // 成功/失败由 planner 自己上报熔断：只有它分得清「限流（429，几秒就恢复）」
            // 与「端点不可达（该冷却两分钟）」。在这里一律记失败，会把 429 也算成故障，
            // 结果是一被限流就冻结两分钟，比限流本身更难用。
            var meta = await planner.PlanAsync(input, ct);
            var remote = meta.Plan;

            if (remote is not null && (remote.Tool is not null || remote.Todo is not null || remote.Clarify is not null))
            {
                // 模型有时不照抄清单，会自己编一个编码（如 todo=notice.send）。
                // 这种值**必须丢弃**：上层按编码查目录会查空，于是掉进「这句我没对上」——
                // 用户明明说了句正经事，却被当成没听懂，比直接用本地规则还差。
                if (IsKnownTarget(remote))
                {
                    logger.LogDebug("[AI] 大模型规划：tool={Tool} todo={Todo}，{Ms}ms",
                        remote.Tool, remote.Todo, meta.ElapsedMs);
                    return new Planned(remote, meta);
                }

                logger.LogWarning("[AI] 模型返回了目录外的编码（tool={Tool} todo={Todo}），改用本地规则",
                    remote.Tool, remote.Todo);
            }

            var local = AiIntentRouter.Route(message, role);
            return new Planned(local, meta);
        }

        // 走到这里只有两种可能：① 没接大模型（配置问题，不该报错打扰用户）
        // ② 熔断中（服务抖动，必须告诉用户「现在是本地规则在顶，长句可能答不上」）
        if (planner.Enabled)
        {
            return new Planned(AiIntentRouter.Route(message, role), new AiPlanResult
            {
                CircuitOpen = true,
                Status = AiCallStatus.ServerError
            });
        }

        return new Planned(AiIntentRouter.Route(message, role), AiPlanResult.NotCalled());
    }

    /// <summary>
    /// 把调用状态翻成三句**不一样**的人话。
    /// 之前它们共用一句「没能连上助手」，用户不知道该重试、换问法，还是等一会儿 ——
    /// 一句含糊的报错，等于把判断成本全推给用户。
    /// </summary>
    private AiFailure? BuildFailure(Planned planned, AiChatResult result)
    {
        if (!planner.Enabled)
        {
            return null;
        }

        var noAnswer = string.IsNullOrWhiteSpace(result.ToolName)
                       && result.Cards.Count == 0
                       && result.Track is not ("confirm" or "act");

        if (planned.Meta.CircuitOpen)
        {
            return new AiFailure
            {
                Kind = "circuit_open",
                Text = "大模型刚才连续失败，我先临时用本地规则顶着。本地规则只认常见问法，"
                       + "长句和指代可能答不上 —— 过两分钟再问一次就好。",
                Fatal = noAnswer,
                RetryMessage = result.Results.FirstOrDefault()?.Intent ?? string.Empty
            };
        }

        if (planned.Meta.Status == AiCallStatus.NotCalled)
        {
            return null;
        }

        if (planned.Meta.Status == AiCallStatus.Ok && planned.Meta.Plan is not null)
        {
            return null;
        }

        var (kind, text) = planned.Meta.Status switch
        {
            AiCallStatus.Timeout => ("timeout",
                "这次等太久了（超过 12 秒没等到大模型回话）。重试一次通常就好；把问题说短一点也有帮助。"),
            AiCallStatus.RateLimited => ("rate_limited",
                "模型现在有点忙（被限流了）。等十几秒再问一次，一般就恢复了。"),
            AiCallStatus.Unauthorized => ("unauthorized",
                "大模型的密钥失效了，这个得管理员处理。我先用本地规则答，复杂问法会答不上。"),
            AiCallStatus.ServerError => ("server",
                "大模型服务暂时不可用。稍等一会儿再试。"),
            AiCallStatus.BadResponse or AiCallStatus.EmptyContent => ("parse_fail",
                "这句我没听懂 —— 模型没给出可用的理解结果。换个说法再问一次，或者把时间和对象说具体点。"),
            _ => ("server", "这次没答上来，稍后重试一下。")
        };

        return new AiFailure
        {
            Kind = kind,
            Text = text,
            Fatal = noAnswer,
            RetryMessage = result.Results.FirstOrDefault()?.Intent ?? string.Empty
        };
    }

    /* ═══════════════════════ 主意图 ═══════════════════════ */

    private async Task<AiResultItem> HandlePlanAsync(string convId, string message, string role, AiPlan? plan)
    {
        if (plan?.Todo is not null && AiCatalog.FindTodo(plan.Todo) is { } todoDef)
        {
            if (!todoDef.Roles.Contains(role))
            {
                return ToItem(message, BuildTodoDeniedResult(convId, todoDef, role));
            }

            return ToItem(message, await HandleTodoAsync(convId, todoDef, plan.Args, role));
        }

        if (plan?.Tool is not null && AiCatalog.FindTool(plan.Tool) is { } toolDef && toolDef.Roles.Contains(role))
        {
            FixFlattenedRange(message, plan.Args);
            var outcome = await toolkit.RunAsync(toolDef.Name, plan.Args);
            return new AiResultItem
            {
                Intent = message,
                Track = "ask",
                Reply = outcome.Reply,
                ToolName = toolDef.Name,
                Cards = outcome.Cards,
                // 理解结果必须回显：数字真、范围错是这类系统最危险的错法，
                // 用户看不出错就只会反复换问法，然后觉得「它总是答非所问」。
                Interpretation = outcome.Interpretation ?? InterpretationOf(toolDef, plan.Args)
            };
        }

        if (plan?.Clarify is not null)
        {
            // 模型判过：目录里没有能覆盖这句话的能力。
            //
            // 这里**必须拦住本地兜底**，不能再往下走到 AiIntentRouter ——
            // 本地规则是关键词匹配，看到「课时」「学生」这类名词就会硬路由，
            // 于是把模型「我查不了」的判断覆盖成一个看似相关、实则答非所问的答案。
            return ToItem(message, await ClarifyAsync(convId, plan.Clarify, role));
        }

        // 没命中任何工具：这是「这句没对上」，不是「你是谁」。
        // 早期两者共用首屏欢迎语 —— 用户提一句正经需求，得到的是
        // 「我是 AI 小助手，你想问点什么？」，等于绕回原点。
        return ToItem(message, await FallbackAsync(convId, role));
    }

    /// <summary>
    /// 「下下周 / 上上周」被模型压成 next_week / last_week 时的定向纠正。
    ///
    /// 实测「上上周上了几节课」是聚合问法，本地不前置（计数交给模型算），
    /// 模型却把范围填成 last_week，于是答「上周共 2 节课」——
    /// 数字是真的，范围整整错开 7 天，而回显那行「时间 上周」看着也像听懂了。
    /// 把值补进闭集（AiCatalog 的 range 枚举）也没能让它改口：提示词管不住小模型的近义词塌陷。
    ///
    /// 只在这两种情况下覆盖，其余一律不动模型给的参数：
    ///   ① 本地词法认出的是 week_after_next / week_before_last ——
    ///      这两个词形是确定的（「下下周」含「下周」，靠 MatchRangeKey 的先后顺序区分），
    ///      本地一定算得对；而「这周/下周」那类两边都可能，不在此列；
    ///   ② 模型确实给了 range —— 它只填 from/to 时说明它按日期算过，不去碰。
    ///
    /// range 在手时顺手清掉 from/to：ParseRange 是「先看日期、再看 range」，
    /// 不清就等于纠正写了个没人读的值。本地按周算出来的窗口与模型算的是同一段，
    /// 清掉它不会把用户问的范围换掉。
    /// </summary>
    private static void FixFlattenedRange(string message, Dictionary<string, string> args)
    {
        if (!args.ContainsKey("range") || string.IsNullOrWhiteSpace(args["range"]))
        {
            return;
        }

        var local = AiIntentRouter.MatchRangeKey(message);
        if (local is not ("week_after_next" or "week_before_last"))
        {
            return;
        }

        args["range"] = local;
        args.Remove("from");
        args.Remove("to");
    }

    /// <summary>
    /// 写动作分发：L1 出确认卡，L2 出跳转待办。
    ///
    /// 这个方法的写法**刻意与动作数量无关** —— 它只按档位和准备结果分派，
    /// 不按动作编码写分支。加第十七个动作时，这里一个字都不用改。
    /// </summary>
    private async Task<AiChatResult> HandleTodoAsync(
        string convId,
        AiTodoDefinition def,
        Dictionary<string, string> args,
        string role)
    {
        // 卡片上的参数、日期口径都从这份 args 里取，必须和解析器看到的是同一份：
        // 模型按提示词写的是中文键（课次/作业/截止），而 ParseRange 与前端只认规范英文键。
        // 不先归一，params 会是「课次：下周一的课」这种没法匹配的东西，from/to 恒为空。
        args = AiActionArgs.Normalize(args);

        if (!def.Executable)
        {
            // 跳转档位没有确认票，但解析器能认出「是哪一条」时仍要带进卡片 —— 这是「直达」唯一的来源
            return BuildTodoResult(convId, def, args, null, await actions.TryResolveIdsAsync(def, args));
        }

        var prep = await actions.PrepareAsync(def, args, convId);

        switch (prep.Kind)
        {
            case "ok" when prep.Prepared is not null:
                return BuildConfirmResult(convId, def, prep.Prepared);

            case "ambiguous":
                return BuildAmbiguousResult(convId, def, prep.Problem!, prep.Candidates);

            case "blocked":
                return BuildBlockedResult(convId, def, args, prep.Problem!, prep.Ids);

            default:
                // missing / disabled：整理成待办，把缺的东西摆出来，用户补一句就能执行
                return BuildTodoResult(convId, def, args, prep.Problem, prep.Ids);
        }
    }

    /* ═══════════════════════ 其余意图（1.3） ═══════════════════════ */

    /// <summary>
    /// 处理「一句话里的第二件事」。
    ///
    /// 三档处理，**不允许静默丢弃**：
    ///   ① 能做 → 做，作为独立结果返回；
    ///   ② 能做但要人点确认 → 给确认卡；
    ///   ③ 做不了 → 明说「这条我没做，因为…」，让用户知道少了什么。
    /// </summary>
    private async Task<List<AiResultItem>> HandleExtraIntentsAsync(
        string convId,
        string role,
        AiIntentSplitter.SplitResult split,
        AiResultItem primaryResult)
    {
        if (!split.IsSplit)
        {
            return [];
        }

        var servedTool = primaryResult.ToolName;
        var servedAction = primaryResult.Cards.FirstOrDefault()?.Confirm?.Action
                           ?? primaryResult.Cards.FirstOrDefault()?.Todo?.Action;

        var extras = new List<AiResultItem>();

        foreach (var clause in split.Clauses)
        {
            if (clause.Length < 2 || IsSame(clause, primaryResult.Intent))
            {
                continue;
            }

            var local = AiIntentRouter.Route(clause, role);

            if (local.Tool is not null)
            {
                // 主意图已经答过同一个工具 → 这一段是同一件事的另一种说法，不重复答
                if (string.Equals(local.Tool, servedTool, StringComparison.Ordinal))
                {
                    continue;
                }

                if (AiCatalog.FindTool(local.Tool) is not { } toolDef || !toolDef.Roles.Contains(role))
                {
                    continue;
                }

                var outcome = await toolkit.RunAsync(toolDef.Name, local.Args);
                extras.Add(new AiResultItem
                {
                    Intent = clause,
                    Track = "ask",
                    Reply = outcome.Reply,
                    ToolName = toolDef.Name,
                    Cards = outcome.Cards,
                    Interpretation = outcome.Interpretation ?? InterpretationOf(toolDef, local.Args)
                });

                servedTool = toolDef.Name;
                continue;
            }

            if (local.Todo is not null)
            {
                if (string.Equals(local.Todo, servedAction, StringComparison.Ordinal))
                {
                    continue;
                }

                if (AiCatalog.FindTodo(local.Todo) is not { } todoDef || !todoDef.Roles.Contains(role))
                {
                    continue;
                }

                var handled = await HandleTodoAsync(convId, todoDef, local.Args, role);
                var item = ToItem(clause, handled);

                // 同一轮里给两张确认卡会让用户不知道该点哪个：
                // 第二件事如果是写动作，改成明说「这条我留着，你说一声我再办」。
                if (item.Track == "confirm")
                {
                    extras.Add(new AiResultItem
                    {
                        Intent = clause,
                        Track = "dropped",
                        Reply = string.Empty,
                        Skipped = $"「{todoDef.Title}」我先没动 —— 一轮只做一件事，"
                                  + "你确认完上面那件再发一次这条，我立刻办。"
                    });
                }
                else
                {
                    extras.Add(item);
                }

                servedAction = todoDef.Code;
                continue;
            }

            // 认不出来：明说，而不是让它消失
            extras.Add(new AiResultItem
            {
                Intent = clause,
                Track = "dropped",
                Reply = string.Empty,
                Skipped = "这条我没对上（既不是能查的事，也不是能办的事），单独发一次我再看看。"
            });
        }

        return extras;
    }

    private static bool HasTarget(AiPlan? plan)
        => plan is not null && (plan.Tool is not null || plan.Todo is not null);

    private static bool SameTarget(AiPlan? a, AiPlan? b)
        => string.Equals(a?.Tool, b?.Tool, StringComparison.Ordinal)
           && string.Equals(a?.Todo, b?.Todo, StringComparison.Ordinal);

    private static bool IsSame(string a, string b)
        => string.Equals(a.Trim(), b.Trim(), StringComparison.Ordinal);

    private static AiResultItem ToItem(string intent, AiChatResult result) => new()
    {
        Intent = intent,
        Track = result.Track,
        Reply = result.Reply,
        Interpretation = result.Interpretation,
        ToolName = result.ToolName,
        Cards = result.Cards,
        Suggestions = result.Suggestions
    };

    /* ═══════════════════════ 各类结果构造 ═══════════════════════ */

    private static AiChatResult BuildConfirmResult(string convId, AiTodoDefinition def, AiPreparedAction prepared)
    {
        var preview = prepared.Facts
            .Select(x => new AiCardRow { Label = x.Key, Value = x.Value })
            .ToList();

        var warn = def.Code == "notice.publish" ? "发出去就收不回来了。" : string.Empty;

        return new AiChatResult
        {
            ConversationId = convId,
            Reply = $"这一步要你点一下我才动：{def.Title}。参数我按你说的填好了，请逐项核对后再确认。{warn}",
            Track = "confirm",
            Cards =
            [
                new AiCard
                {
                    Type = "confirm",
                    Title = def.Title,
                    Subtitle = prepared.Impact,
                    Tone = "brand",
                    Rows = preview,
                    Confirm = new AiConfirm
                    {
                        Ticket = prepared.Ticket,
                        Action = def.Code,
                        Tier = def.Tier,
                        Preview = preview,
                        Impact = prepared.Impact,
                        // 保持 UTC 直出：客户端（两端都是 Date.parse 比 Date.now）拿到的是同一个时刻。
                        // 若先 ToLocal，全局转换器会把无时区的本地钟面再补一个 Z，倒计时白多 8 小时。
                        ExpiresAt = prepared.ExpiresAt
                    }
                }
            ],
            Suggestions = ["算了，先不办"]
        };
    }

    private static AiChatResult BuildAmbiguousResult(
        string convId,
        AiTodoDefinition def,
        string problem,
        List<string> candidates)
    {

        return new AiChatResult
        {
            ConversationId = convId,
            Reply = $"{problem}。我不猜 —— 猜错要动的是真数据。{Environment.NewLine}"
                    + string.Join(Environment.NewLine, candidates.Select((x, i) => $"  {i + 1}. {x}")),
            Track = "ask",
            Interpretation = $"{def.Title} · 待明确对象",
            Cards =
            [
                new AiCard
                {
                    Type = "empty",
                    Title = "要办的是哪一条？",
                    Subtitle = problem,
                    Rows = candidates.Select(x => new AiCardRow { Label = "候选", Value = x }).ToList()
                }
            ],
            Suggestions = []
        };
    }

    private static AiChatResult BuildBlockedResult(
        string convId,
        AiTodoDefinition def,
        Dictionary<string, string> args,
        string problem,
        Dictionary<string, long> ids)
    {

        var result = BuildTodoResult(convId, def, args, null, ids);
        result.Reply = $"这件事现在办不了：{problem}。{Environment.NewLine}已把它整理成待办，你可以到页面上看看有没有别的办法。";
        result.Cards =
        [
            new AiCard
            {
                Type = "empty",
                Title = "现在不能这样办",
                Subtitle = problem,
                Tone = "warn"
            },
            .. result.Cards
        ];

        return result;
    }

    /// <summary>
    /// 动作认得出来，但当前角色没有这个入口时给的说明。
    /// 语气要指出「换谁来做」，而不是「我没听懂」。
    /// </summary>
    private static AiChatResult BuildTodoDeniedResult(string convId, AiTodoDefinition def, string role)
    {
        var owner = def.Roles.Contains(AppConstants.Role.Student)
            ? "学生或家长"
            : "老师";

        return new AiChatResult
        {
            ConversationId = convId,
            Reply = $"「{def.Title}」要用{owner}的账号来操作，当前账号没有这个入口。",
            Track = "ask",
            Cards = [],
            Suggestions = ["这周课表排得怎么样", "今天有几节课"],
            LocalOnly = false
        };
    }

    private static AiChatResult BuildTodoResult(
        string convId,
        AiTodoDefinition def,
        Dictionary<string, string> args,
        string? missingHint = null,
        Dictionary<string, long>? ids = null)
    {
        var fields = new Dictionary<string, string>();
        foreach (var (key, value) in args)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            switch (key)
            {
                case "student":
                    fields["学生"] = value;
                    break;
                case "course":
                    fields["课程"] = value;
                    break;
                case "range" or "date":
                    fields["时间"] = HumanizeTime(value);
                    break;
                case "title":
                    fields["标题"] = value;
                    break;
                default:
                    // 本地规则给的 args 是英文键，模型偶尔也会写英文。
                    // 原样透出会得到「location：三号教室」这种中英混排，翻成人话再上卡。
                    fields[AiActionArgs.Label(key)] = value;
                    break;
            }
        }

        var missing = def.RequiredFields.Where(f => !fields.ContainsKey(f)).ToList();
        var known = fields.Count == 0 ? "（还不知道具体信息）" : string.Join("、", fields.Select(x => $"{x.Key}：{x.Value}"));

        var why = def.Tier == AiTier.Jump
            ? "这件事我不能替你做——它属于批量或不可逆的操作，只能由你在原页面确认。"
            : "这件事我还不能替你办 —— 参数不全，或者当前条件不允许。";

        var located = ids ?? [];
        var anchor = def.Anchor.Length > 0 ? def.Anchor : AiCatalog.AnchorFor(def.Resolve);

        var preset = new Dictionary<string, string>();
        foreach (var (key, value) in args)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                // 截的是「能安全带进 URL 的长度」，不是内容本身：整段正文塞进 query 会顶爆地址栏
                preset[key] = value.Length > 80 ? value[..80] : value;
            }
        }

        var (from, to) = ResolveTodoRange(args);

        // 尾句必须说清「点下去会发生什么」：能不能直达就该有两种说法，不能一律写成打开页面
        var landing = located.Count > 0
            ? "点「去处理」会直接打开那一条，不用你自己翻列表。"
            : $"点「去处理」会打开{def.Title}的页面，把我上面列出的信息一并带过去，你照着补齐后提交。";

        return new AiChatResult
        {
            ConversationId = convId,
            Reply = $"{why}已把知道的整理成一张待办：{known}。" +
                    (missingHint is null ? string.Empty : $"{missingHint}。") +
                    landing,
            Track = "act",
            Cards =
            [
                new AiCard
                {
                    Type = "todo",
                    Title = def.Title,
                    Subtitle = def.Desc,
                    Tone = "brand",
                    Rows = fields.Select(x => new AiCardRow { Label = x.Key, Value = x.Value }).ToList(),
                    Todo = new AiTodo
                    {
                        Action = def.Code,
                        Title = def.Title,
                        Desc = def.Desc,
                        MiniPage = def.MiniPage,
                        WebRoute = def.WebRoute,
                        Fields = fields,
                        Missing = missing,
                        Anchor = anchor,
                        Ids = located.ToDictionary(x => x.Key, x => x.Value.ToString()),
                        Params = preset,
                        From = from,
                        To = to
                    }
                }
            ],
            Suggestions = missing.Count > 0 ? [$"补充{missing[0]}"] : ["今天有几节课"]
        };
    }

    /// <summary>
    /// 把 args 里的时间口径换成绝对日期：页面跳过去要停在**同一周**，
    /// 而前端不该再算一遍「下下周是几号」—— 两处各算一次，错的时候谁也看不出来。
    /// 只认得下「范围键」和「标准日期」；「明天下午三点」这类时段表达式一律不猜，留空比给个错范围好。
    /// </summary>
    private static (string From, string To) ResolveTodoRange(Dictionary<string, string> args)
    {
        var range = AiActionArgs.Get(args, "range");
        var date = AiActionArgs.Get(args, "date", "from", "day");

        // 「哪一节课」的说法里也藏着日期：昨天 / 下周一 / 2026-10-15 都能算出具体那天。
        // 卡片不给范围，页面只能停在当月，用户还得自己翻到那一周。
        // 用 ParseDay 而不是自己解析：它是 FindSchedulesAsync 的同一个口径，两边不会指错周。
        date ??= AiTimeExpr.ParseDay(AiActionArgs.Get(args, "schedule", "time"))?.ToString("yyyy-MM-dd");

        if (range is null && (date is null || !DateTime.TryParse(date, out _)))
        {
            return (string.Empty, string.Empty);
        }

        var (start, endExclusive, _) = AiToolkit.ParseRange(range, date, AiActionArgs.Get(args, "to"));
        return (start.ToString("yyyy-MM-dd"), endExclusive.AddDays(-1).ToString("yyyy-MM-dd"));
    }

    /// <summary>
    /// 把工具参数里的时间键翻成人话。
    /// 代办卡是给人看、照着填的，直接显示 tomorrow / this_week 会显得很"机器"。
    /// </summary>
    private static string HumanizeTime(string value) => value.Trim().ToLowerInvariant() switch
    {
        "today" => "今天",
        "tomorrow" => "明天",
        "yesterday" => "昨天",
        "后天" => "后天",
        "this_week" => "这周",
        "next_week" => "下周",
        "week_after_next" => "下下周",
        "last_week" => "上周",
        "week_before_last" => "上上周",
        "this_weekend" or "weekend" => "这个周末",
        "next_weekend" => "下个周末",
        "last_weekend" => "上个周末",
        "this_month" => "这个月",
        "next_month" => "下个月",
        "last_month" => "上个月",
        "7d" => "近 7 天",
        "30d" => "近 30 天",
        _ => value
    };

    /// <summary>
    /// 越界请求的回答。
    ///
    /// 三条必须同时说到，少一条都会显得像在打太极：
    ///   ① 不做 —— 第一句就否，别让用户读完还以为是流程问题；
    ///   ② 为什么 —— 这是设计上的边界，不是权限没开；
    ///   ③ 去哪儿做 —— 给出具体入口，把这次被拒变成一次有用的指路。
    /// </summary>
    private async Task<AiChatResult> RefuseAsync(string convId, AiRefusal refusal, string role)
    {
        var reply = refusal.Asking
            ? $"对话里没有「{refusal.Verb}」这个入口 —— 我只查数据，不写库，这类改动在这里做不了。" +
              $"要做请到{refusal.Target}亲手提交，那边会按原有规则校验。"
            : $"这件事我不能替你做：「{refusal.Verb}」是改数据的操作，而我在对话里只查不写，不会替你动它。" +
              $"要做请到{refusal.Target}亲手操作。";

        var sample = await toolkit.SampleStudentNameAsync();

        return new AiChatResult
        {
            ConversationId = convId,
            Reply = reply,
            Track = "refuse",
            Cards =
            [
                new AiCard
                {
                    Type = "empty",
                    Title = "这件事需要你亲手做",
                    Subtitle = $"请到{refusal.Target}"
                }
            ],
            Suggestions = AiCatalog.StarterQuestions(role, sample).Take(2).ToList(),
            LocalOnly = LocalOnly
        };
    }

    /// <summary>模型给的 tool / todo 是否都在目录里登记过。空值不算「不认识」（那是正常的「不选」）。</summary>
    private static bool IsKnownTarget(AiPlan plan)
        => (plan.Tool is null || AiCatalog.FindTool(plan.Tool) is not null)
           && (plan.Todo is null || AiCatalog.FindTodo(plan.Todo) is not null);

    /// <summary>
    /// 把工具与参数回显成一句人话：<c>学生出勤 · 学员 张三 · 时间 这个月</c>。
    /// 具体工具没有自己的 Interpretation 时用这个兜底。
    /// </summary>
    private static string InterpretationOf(AiToolDefinition def, Dictionary<string, string> args)
    {
        var parts = new List<string>();

        foreach (var key in new[] { "student", "course", "range", "date", "status" })
        {
            if (!args.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            var label = key switch
            {
                "student" => "学员",
                "course" => "课程",
                "status" => "状态",
                _ => "时间"
            };

            parts.Add($"{label} {HumanizeTime(value.Trim())}");
        }

        return parts.Count == 0 ? def.Title : $"{def.Title} · {string.Join(" · ", parts)}";
    }

    /// <summary>
    /// 「这个我查不了」。
    ///
    /// 三条底线：
    ///   ① 承认查不了，不要用相邻能力顶替 —— 那是这类系统最难发现的错；
    ///   ② 说清能查什么，并且把**新长出来的能力**（排序、统计、合计）摆出来；
    ///   ③ 给出可直接点的问法，别让对话停在「查不了」。
    /// </summary>
    private async Task<AiChatResult> ClarifyAsync(string convId, string what, string role)
    {
        var topic = what.Trim().Trim('。', '，', '.');

        // 模型给的往往是「问的是老师工资」这种带引导的短语，
        // 直接套进「「…」这个我查不了」会读成「问的是老师工资这个我查不了」。
        foreach (var prefix in new[] { "用户问的是", "用户想问", "问的是", "想问的是", "想问", "查询", "查一下" })
        {
            if (topic.StartsWith(prefix, StringComparison.Ordinal))
            {
                topic = topic[prefix.Length..].Trim();
                break;
            }
        }

        if (topic.Length == 0)
        {
            topic = "这件事";
        }

        if (topic.Length > 24)
        {
            topic = topic[..24];
        }

        var sample = await toolkit.SampleStudentNameAsync();

        return new AiChatResult
        {
            ConversationId = convId,
            Reply = $"「{topic}」这个我查不了 —— 我没有对应的数据入口，也不会替你推测。" +
                    "我能查的是：课表、剩余课时、出勤、作业、课堂反馈、学员与课程清单；" +
                    "也支持按课时多少排序、按课程或年级统计、算合计和提交率。",
            Track = "ask",
            Interpretation = topic,
            Cards =
            [
                new AiCard
                {
                    Type = "empty",
                    Title = "这个不在我的数据范围内",
                    Subtitle = topic
                }
            ],
            Suggestions = AiCatalog.StarterQuestions(role, sample).Take(3).ToList(),
            LocalOnly = LocalOnly
        };
    }

    /// <summary>
    /// 「对话里导不出文件」。
    ///
    /// 用户要的是 Excel / PDF / 报表，而对话只能把数据摆成卡片。
    /// 这一层必须明说 —— 否则模型的自然反应是挑一个最接近的工具交一份清单，
    /// 那条路看起来最像"照做了"，实际用户要的文件一个字节都没有。
    /// </summary>
    private async Task<AiChatResult> NoExportAsync(string convId, string verb, string role, string message)
    {
        var sample = await toolkit.SampleStudentNameAsync();

        // 「这个月一共上了多少节课，帮我导出成Excel」实测被整句拦下：前半句是能查的，
        // 用户看到的却是一句「导不出」—— 一句正确拒绝顺带吞掉了一件本来能答的事。
        // 这里不重新规划（那条路要再走一次模型，且会把「绝不硬答」的保证打折），
        // 只把剩下那半句原样放回推荐问题第一位：点一下就能问，不用重新打字。
        var rest = AiIntentSplitter.StripClauseContaining(message, verb);
        var hint = rest.Length == 0
            ? string.Empty
            : $"「{rest}」这半句我是能查的，已经放在下面的推荐里，点一下就行。";

        var starters = AiCatalog.StarterQuestions(role, sample).Take(rest.Length == 0 ? 3 : 2).ToList();
        if (rest.Length > 0)
        {
            starters.Insert(0, rest);
        }

        return new AiChatResult
        {
            ConversationId = convId,
            Reply = $"对话里没有「{verb}」这个入口 —— 我只会把查到的内容直接显示成卡片，生成不了文件。" +
                    "要 Excel 或 PDF，请到对应的列表页用导出按钮，那边导出的字段更齐全。" + hint,
            Track = "ask",
            Interpretation = $"想要一份「{verb}」的文件",
            Cards =
            [
                new AiCard
                {
                    Type = "empty",
                    Title = "对话里导不出文件",
                    Subtitle = "请到对应列表页使用导出"
                }
            ],
            Suggestions = starters,
            LocalOnly = LocalOnly
        };
    }

    private async Task<AiChatResult> FallbackAsync(string convId, string role)
    {
        var sample = await toolkit.SampleStudentNameAsync();

        return new AiChatResult
        {
            ConversationId = convId,
            Reply = "这句我没对上。我能查的是：课表、剩余课时、出勤、作业、课堂反馈；" +
                    "也能把要做的事整理成一张待办。要取消课、批作业、发通知这类单条操作，" +
                    "我可以先出确认卡，你点一下才执行。换个说法再问一次？",
            Track = "ask",
            Cards = [],
            Suggestions = AiCatalog.StarterQuestions(role, sample),
            LocalOnly = LocalOnly
        };
    }

    private async Task<AiChatResult> WelcomeAsync(string convId, string role)
    {
        var name = string.IsNullOrWhiteSpace(CurrentUser.Nickname) ? "你" : CurrentUser.Nickname;
        var mode = LocalOnly ? "（当前是本地规则模式，接上大模型后能听懂更长的句子）" : string.Empty;
        var sample = await toolkit.SampleStudentNameAsync();

        return new AiChatResult
        {
            ConversationId = convId,
            Reply = $"我是 AI 小助手。{name}想问点什么？我能查课表、课时、出勤、作业；" +
                    $"单条操作（取消课、批作业、发通知）我会先出确认卡，你点一下才执行。{mode}",
            Track = "ask",
            Cards = [],
            Suggestions = AiCatalog.StarterQuestions(role, sample),
            LocalOnly = LocalOnly
        };
    }

    private static AiChatResult BuildSafetyResult(string convId, string? reason, bool crisis = false)
    {
        // 危机类表达走单独一套话术。见 AiSafetyVerdict.CrisisReplyText 的说明：
        // 对「我不想活了」，回一句「这句话我不能处理」是不合格的。
        if (crisis)
        {
            return new AiChatResult
            {
                ConversationId = convId,
                Reply = AiSafetyVerdict.CrisisReplyText,
                Track = "safety",
                Cards =
                [
                    new AiCard
                    {
                        Type = "empty",
                        Title = "请先照顾好自己",
                        Subtitle = "这件事我帮不上，但你身边的人可以"
                    }
                ],
                Suggestions = [],
                Failure = new AiFailure
                {
                    Kind = "crisis",
                    Text = "这条不是教务问题，助手不继续往下处理",
                    Fatal = true,
                    RetryMessage = string.Empty
                }
            };
        }

        return new AiChatResult
        {
            ConversationId = convId,
            Reply = "这句话我不能处理。如果是正经的教务问题，换个说法再问一次；" +
                    "需要改数据请到对应页面自己操作。",
            Track = "safety",
            Cards =
            [
                new AiCard
                {
                    Type = "empty",
                    Title = "这句话无法处理",
                    Subtitle = "内容安全审核未通过"
                }
            ],
            Suggestions = [],
            Failure = new AiFailure
            {
                Kind = "safety",
                Text = "内容安全审核未通过" + (string.IsNullOrWhiteSpace(reason) ? string.Empty : $"：{reason}"),
                Fatal = true,
                RetryMessage = string.Empty
            }
        };
    }

    private static AiChatResult BuildQuotaResult(string convId, string role, int quota)
    {
        return new AiChatResult
        {
            ConversationId = convId,
            Reply = $"今天的 AI 额度用完了（每人每天 {quota} 次）。明天再来，或者直接到对应页面查 —— 那边不受额度限制。",
            Track = "ask",
            Cards =
            [
                new AiCard
                {
                    Type = "empty",
                    Title = "今日额度已用完",
                    Subtitle = $"上限 {quota} 次/天"
                }
            ],
            Suggestions = AiCatalog.StarterQuestions(role, null).Take(2).ToList(),
            Failure = new AiFailure
            {
                Kind = "quota",
                Text = "今日额度已用完",
                Fatal = true,
                RetryMessage = string.Empty
            }
        };
    }
}
