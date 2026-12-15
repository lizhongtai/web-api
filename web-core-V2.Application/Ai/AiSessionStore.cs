using SqlSugar;
using web_core_V2.Core.Common;
using web_core_V2.Core.Domain.Entities;

namespace web_core_V2.Application.Ai;

/// <summary>给规划器看的历史：近几轮原文 + 更早内容的滚动摘要</summary>
public sealed record AiSessionHistory(IReadOnlyList<(string Role, string Text)> Turns, string? Summary)
{
    public static readonly AiSessionHistory Empty = new([], null);
}

/// <summary>
/// 会话存储（落库版）。
///
/// ═══ 为什么从内存搬到表 ═══
/// 旧实现是进程内的 ConcurrentDictionary：200 会话 × 12 轮，重启即失忆。
/// 对话本身不是业务事实，但「上一句说的是哪个学生」一旦丢了，
/// 下一句「那他这个月出勤怎么样」就必然答非所问 —— 这不是体验问题，是正确性问题。
///
/// ═══ 为什么要压缩 ═══
/// 无脑塞满全文有两个后果：长会话一路变贵；更近的意图被更早的噪声稀释。
/// 做法是「最近 N 轮原文 + 更早内容折叠成一段滚动摘要」，
/// 摘要**不调用大模型**（那会再加一次往返和一份成本），而是从用户问句里提炼短语拼成，
/// 它只需要承担「让模型知道刚才聊过什么」这一件事。
///
/// ═══ 安全 ═══
/// conversationId 由前端持有，必须校验归属：拿别人的 Id 过来不能续上别人的上下文。
/// 归属不符时**当作新会话**处理，不报错、不泄露「这个 Id 存在」。
/// </summary>
public sealed class AiSessionStore(
    IConfiguration config,
    ILogger<AiSessionStore> logger,
    IRepository<AiConversation> aiConversationRepo,
    IRepository<AiMessage> aiMessageRepo)
{
    private readonly IRepository<AiConversation> _aiConversationRepo = aiConversationRepo;
    private readonly IRepository<AiMessage> _aiMessageRepo = aiMessageRepo;

    private static readonly TimeSpan Ttl = TimeSpan.FromHours(5);

    private static int _cleanupTick;

    private long TenantId => CurrentUser.TenantId;

    private int KeepTurns => Math.Clamp(config.GetValue("Ai:MaxHistoryTurns", 6), 2, 20);

    /// <summary>确保会话存在，返回可用的会话 Id（归属不符或已过期时新建）</summary>
    public async Task<string> EnsureAsync(string? conversationId)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(conversationId))
            {
                var key = conversationId.Trim();
                var existing = await _aiConversationRepo.AsQueryable()
                    .Where(x => x.TenantId == TenantId && x.ConversationKey == key)
                    .FirstAsync();

                // 归属校验：不是本人的会话 => 当作新会话（不提示、不合并）
                if (existing is not null && existing.UserId == CurrentUser.UserId && existing.ExpireTime > DateTime.UtcNow)
                {
                    existing.TouchedTime = DateTime.UtcNow;
                    existing.ExpireTime = DateTime.UtcNow.Add(Ttl);
                    await _aiConversationRepo.Updateable(existing).UpdateColumns(x => new { x.TouchedTime, x.ExpireTime })
                        .ExecuteCommandAsync();
                    return existing.ConversationKey;
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[AI] 读取会话失败，按新会话处理");
        }

        return await CreateAsync();
    }

    private async Task<string> CreateAsync()
    {
        var key = Guid.NewGuid().ToString("N");
        var now = DateTime.UtcNow;

        var entity = new AiConversation
        {
            TenantId = TenantId,
            ConversationKey = key,
            UserId = CurrentUser.UserId,
            Role = CurrentUser.Roles.FirstOrDefault(),
            MessageCount = 0,
            SummarizedCount = 0,
            TouchedTime = now,
            ExpireTime = now.Add(Ttl),
            CreatedTime = now,
            CreatedUserId = CurrentUser.UserId
        };

        try
        {
            await _aiConversationRepo.Insertable(entity).ExecuteCommandAsync();
            await CleanupOccasionallyAsync();
        }
        catch (Exception ex)
        {
            // 落库失败不能挡住对话本身：这一轮退化成「无上下文」，而不是「不能用」
            logger.LogWarning(ex, "[AI] 创建会话失败，本轮将不带上下文");
        }

        return key;
    }

    /// <summary>取历史：近 N 轮原文（正序）+ 滚动摘要</summary>
    public async Task<AiSessionHistory> HistoryAsync(string conversationId)
    {
        try
        {
            var conversation = await _aiConversationRepo.AsQueryable()
                .Where(x => x.TenantId == TenantId && x.ConversationKey == conversationId)
                .FirstAsync();

            if (conversation is null)
            {
                return AiSessionHistory.Empty;
            }

            var take = KeepTurns * 2;
            var messages = await _aiMessageRepo.AsQueryable()
                .Where(x => x.TenantId == TenantId && x.ConversationKey == conversationId)
                .OrderBy(x => x.Seq, OrderByType.Desc)
                .Take(take)
                .ToListAsync();

            messages.Reverse();

            var turns = messages
                .Select(x => (x.Role, x.Text))
                .ToList();

            return new AiSessionHistory(turns, conversation.Summary);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[AI] 读取会话历史失败，本轮将不带上下文");
            return AiSessionHistory.Empty;
        }
    }

    /// <summary>追加一条消息，必要时滚动压缩</summary>
    public async Task AppendAsync(string conversationId, string role, string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            // 空回复不入库：否则压缩时会把「助手：」这种空行当成一轮对话
            return;
        }

        try
        {
            var conversation = await _aiConversationRepo.AsQueryable()
                .Where(x => x.TenantId == TenantId && x.ConversationKey == conversationId)
                .FirstAsync();

            if (conversation is null)
            {
                return;
            }

            var now = DateTime.UtcNow;
            var seq = conversation.MessageCount + 1;

            for (var attempt = 0; attempt < 3; attempt++)
            {
                var maxSeq = await _aiMessageRepo.AsQueryable()
                    .Where(x => x.TenantId == TenantId && x.ConversationKey == conversationId)
                    .MaxAsync(x => (int?)x.Seq) ?? 0;
                seq = Math.Max(maxSeq, conversation.MessageCount) + 1;

                try
                {
                    await _aiMessageRepo.Insertable(new AiMessage
                    {
                        TenantId = TenantId,
                        ConversationKey = conversationId,
                        Seq = seq,
                        Role = role,
                        Text = Truncate(text, 2000),
                        CreatedTime = now,
                        CreatedUserId = CurrentUser.UserId
                    }).ExecuteCommandAsync();
                    break;
                }
                catch when (attempt < 2)
                {
                    // 并发写入发生 Seq 冲突时重读最大 Seq 重试
                }
            }

            conversation.MessageCount = seq;
            conversation.TouchedTime = now;
            conversation.ExpireTime = now.Add(Ttl);

            await CompactAsync(conversation);

            await _aiConversationRepo.Updateable(conversation)
                .UpdateColumns(x => new { x.MessageCount, x.TouchedTime, x.ExpireTime, x.Summary, x.SummarizedCount })
                .ExecuteCommandAsync();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[AI] 写入会话消息失败（不影响本轮回答）");
        }
    }

    /// <summary>
    /// 把超出保留窗口的旧消息折叠进摘要。
    /// 只在消息数超过「保留轮数 × 2 + 4」时才动，避免每条消息都触发一次查询与更新。
    /// </summary>
    private async Task CompactAsync(AiConversation conversation)
    {
        var keep = KeepTurns * 2;
        var foldBefore = conversation.MessageCount - keep;

        // 攒够一批再折，避免每轮都重写摘要
        if (foldBefore - conversation.SummarizedCount < 4)
        {
            return;
        }

        var pending = await _aiMessageRepo.AsQueryable()
            .Where(x => x.TenantId == TenantId
                        && x.ConversationKey == conversation.ConversationKey
                        && x.Seq > conversation.SummarizedCount
                        && x.Seq <= foldBefore
                        && x.Role == "user")
            .OrderBy(x => x.Seq)
            .Take(12)
            .ToListAsync();

        if (pending.Count == 0)
        {
            conversation.SummarizedCount = foldBefore;
            return;
        }

        var added = string.Join("、", pending.Select(x => Truncate(x.Text, 18)));
        var summary = string.IsNullOrWhiteSpace(conversation.Summary)
            ? $"先前问过：{added}"
            : $"{conversation.Summary}；{added}";

        // 摘要自身也要有上限，否则它会长成第二个全文
        conversation.Summary = Truncate(summary, 600);
        conversation.SummarizedCount = foldBefore;
    }

    /// <summary>低频清理过期会话（每 50 次建会话顺带跑一次，避免定时任务依赖）</summary>
    private async Task CleanupOccasionallyAsync()
    {
        if (Interlocked.Increment(ref _cleanupTick) % 50 != 0)
        {
            return;
        }

        try
        {
            var deadline = DateTime.UtcNow;
            await _aiMessageRepo.Deleteable()
                .Where(x => x.TenantId == TenantId
                            && SqlFunc.Subqueryable<AiConversation>()
                                .Where(c => c.ConversationKey == x.ConversationKey && c.ExpireTime < deadline)
                                .Any())
                .ExecuteCommandAsync();

            await _aiConversationRepo.Deleteable()
                .Where(x => x.TenantId == TenantId && x.ExpireTime < deadline)
                .ExecuteCommandAsync();
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "[AI] 清理过期会话失败（下次再试）");
        }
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
