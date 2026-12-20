using web_core_V2.Core.Domain.Constants;
using web_core_V2.Core.Domain.Entities;
using web_core_V2.Core.Domain.Enums;
using web_core_V2.Core.Infrastructure.Repositories;
using web_core_V2.Core.Infrastructure.WeChat;

namespace web_core_V2.Core.Infrastructure.Support;

public interface IMessageWriter
{
    Task<long> SendAsync(
        long tenantId,
        long userId,
        MessageType type,
        string title,
        string? content = null,
        RelatedType relatedType = RelatedType.None,
        long? relatedId = null);

    Task SendToManyAsync(
        long tenantId,
        IEnumerable<long> userIds,
        MessageType type,
        string title,
        string? content = null,
        RelatedType relatedType = RelatedType.None,
        long? relatedId = null);

    /// <summary>按学生档案 Id 发送站内信</summary>
    Task<long> SendToStudentAsync(
        long tenantId,
        long studentId,
        MessageType type,
        string title,
        string? content = null,
        RelatedType relatedType = RelatedType.None,
        long? relatedId = null);

    /// <summary>按学生档案批量发送站内信给有登录账号的学生（去重后合并推送）</summary>
    Task SendToStudentsAsync(
        long tenantId,
        IEnumerable<long> studentIds,
        MessageType type,
        string title,
        string? content = null,
        RelatedType relatedType = RelatedType.None,
        long? relatedId = null);

    /// <summary>按学生档案批量推给这些学生的所有家长（去重后合并推送）</summary>
    Task SendToParentsOfStudentsAsync(
        long tenantId,
        IEnumerable<long> studentIds,
        MessageType type,
        string title,
        string? content = null,
        RelatedType relatedType = RelatedType.None,
        long? relatedId = null);

    /// <summary>
    /// 按用户 Id 批量发送微信订阅消息（仅发送给已开启该模板订阅且绑定 OpenId 的用户，失败自动吞掉不阻断主业务）
    /// </summary>
    Task SendWeChatSubscribeAsync(
        long tenantId,
        IEnumerable<long> userIds,
        string templateCode,
        IDictionary<string, object> data,
        string? page = null);

    /// <summary>按学生档案批量发送微信订阅消息给对应家长</summary>
    Task SendWeChatSubscribeToParentsAsync(
        long tenantId,
        IEnumerable<long> studentIds,
        string templateCode,
        IDictionary<string, object> data,
        string? page = null);
}

/// <summary>
/// 站内信与微信订阅消息写入工具
/// </summary>
public sealed class MessageWriter : IMessageWriter
{
    private readonly IRepository<Student> _students;
    private readonly IRepository<ParentStudent> _parentStudents;
    private readonly IRepository<Message> _messages;
    private readonly IRepository<NotificationSubscription> _subscriptions;
    private readonly IRepository<SysUser> _sysUsers;
    private readonly IWeChatService _weChat;
    private readonly ILogger<MessageWriter> _logger;

    public MessageWriter(
        IRepository<Student> students,
        IRepository<ParentStudent> parentStudents,
        IRepository<Message> messages,
        IRepository<NotificationSubscription> subscriptions,
        IRepository<SysUser> sysUsers,
        IWeChatService weChat,
        ILogger<MessageWriter> logger)
    {
        _students = students;
        _parentStudents = parentStudents;
        _messages = messages;
        _subscriptions = subscriptions;
        _sysUsers = sysUsers;
        _weChat = weChat;
        _logger = logger;
    }

    public async Task<long> SendToStudentAsync(
        long tenantId,
        long studentId,
        MessageType type,
        string title,
        string? content = null,
        RelatedType relatedType = RelatedType.None,
        long? relatedId = null)
    {
        var userId = await _students.AsQueryable()
            .Where(x => x.Id == studentId && x.TenantId == tenantId && x.IsDeleted == false)
            .Select(x => x.UserId)
            .FirstAsync();

        if (!userId.HasValue)
        {
            return 0;
        }

        return await SendAsync(tenantId, userId.Value, type, title, content, relatedType, relatedId);
    }

    public async Task SendToStudentsAsync(
        long tenantId,
        IEnumerable<long> studentIds,
        MessageType type,
        string title,
        string? content = null,
        RelatedType relatedType = RelatedType.None,
        long? relatedId = null)
    {
        var ids = studentIds.Where(x => x > 0).Distinct().ToList();
        if (ids.Count == 0)
        {
            return;
        }

        var studentUserIds = await _students.AsQueryable()
            .Where(x => ids.Contains(x.Id) && x.TenantId == tenantId && x.IsDeleted == false && x.UserId != null && x.UserId > 0)
            .Select(x => x.UserId!.Value)
            .Distinct()
            .ToListAsync();

        if (studentUserIds.Count == 0)
        {
            return;
        }

        await SendToManyAsync(tenantId, studentUserIds, type, title, content, relatedType, relatedId);
    }

    public Task<long> SendAsync(
        long tenantId,
        long userId,
        MessageType type,
        string title,
        string? content = null,
        RelatedType relatedType = RelatedType.None,
        long? relatedId = null)
        => InsertAsync(tenantId, [userId], type, title, content, relatedType, relatedId);

    public async Task SendToParentsOfStudentsAsync(
        long tenantId,
        IEnumerable<long> studentIds,
        MessageType type,
        string title,
        string? content = null,
        RelatedType relatedType = RelatedType.None,
        long? relatedId = null)
    {
        var ids = studentIds.Where(x => x > 0).Distinct().ToList();
        if (ids.Count == 0)
        {
            return;
        }

        var parentUserIds = await _parentStudents.AsQueryable()
            .InnerJoin<Parent>((ps, p) => ps.ParentId == p.Id)
            .Where((ps, p) =>
                ids.Contains(ps.StudentId) &&
                ps.TenantId == tenantId &&
                ps.IsDeleted == false &&
                ps.Status == (int)CommonStatus.Enabled &&
                p.TenantId == tenantId &&
                p.IsDeleted == false &&
                p.UserId > 0)
            .Select((ps, p) => p.UserId)
            .Distinct()
            .ToListAsync();

        if (parentUserIds.Count == 0)
        {
            return;
        }

        await SendToManyAsync(tenantId, parentUserIds, type, title, content, relatedType, relatedId);
    }

    public Task SendToManyAsync(
        long tenantId,
        IEnumerable<long> userIds,
        MessageType type,
        string title,
        string? content = null,
        RelatedType relatedType = RelatedType.None,
        long? relatedId = null)
        => InsertAsync(tenantId, userIds.Distinct().ToList(), type, title, content, relatedType, relatedId);

    private async Task<long> InsertAsync(
        long tenantId,
        List<long> userIds,
        MessageType type,
        string title,
        string? content,
        RelatedType relatedType,
        long? relatedId)
    {
        if (userIds.Count == 0)
        {
            return 0;
        }

        var now = DateTime.UtcNow;
        var messages = userIds.Select(userId => new Message
        {
            TenantId = tenantId,
            UserId = userId,
            Type = (int)type,
            Title = title,
            Content = content,
            RelatedType = (int)relatedType,
            RelatedId = relatedId,
            IsRead = false,
            CreatedTime = now
        }).ToList();

        await _messages.InsertRangeAsync(messages);
        return messages.Count;
    }

    public async Task SendWeChatSubscribeAsync(
        long tenantId,
        IEnumerable<long> userIds,
        string templateCode,
        IDictionary<string, object> data,
        string? page = null)
    {
        var ids = userIds.Where(x => x > 0).Distinct().ToList();
        if (ids.Count == 0 || string.IsNullOrWhiteSpace(templateCode))
        {
            return;
        }

        try
        {
            // 仅推送给已开启该模板订阅的用户
            var enabledUserIds = await _subscriptions.AsQueryable()
                .Where(x => ids.Contains(x.UserId) &&
                            x.TemplateCode == templateCode &&
                            x.Status == (int)CommonStatus.Enabled &&
                            x.IsDeleted == false)
                .Select(x => x.UserId)
                .Distinct()
                .ToListAsync();

            if (enabledUserIds.Count == 0)
            {
                _logger.LogInformation("[微信推送-跳过] template={Template} 原因=目标用户未开启订阅 userIds={UserIds}",
                    templateCode, string.Join(",", ids));
                return;
            }

            var users = await _sysUsers.AsQueryable()
                .Where(x => enabledUserIds.Contains(x.Id) && x.IsDeleted == false)
                .Select(x => new { x.Id, x.OpenId })
                .ToListAsync();

            var unboundUserIds = users.Where(u => string.IsNullOrWhiteSpace(u.OpenId)).Select(u => u.Id).ToList();
            if (unboundUserIds.Count > 0)
            {
                _logger.LogInformation("[微信推送-跳过] template={Template} 原因=用户已订阅但未绑定OpenId userIds={UserIds}",
                    templateCode, string.Join(",", unboundUserIds));
            }

            foreach (var u in users)
            {
                if (string.IsNullOrWhiteSpace(u.OpenId))
                {
                    continue;
                }

                try
                {
                    await _weChat.SendSubscribeMessageAsync(u.OpenId, templateCode, data, page);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "发送微信订阅消息失败 userId={UserId} template={Template}", u.Id, templateCode);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "批量发送微信订阅消息异常 template={Template}", templateCode);
        }
    }

    public async Task SendWeChatSubscribeToParentsAsync(
        long tenantId,
        IEnumerable<long> studentIds,
        string templateCode,
        IDictionary<string, object> data,
        string? page = null)
    {
        var ids = studentIds.Where(x => x > 0).Distinct().ToList();
        if (ids.Count == 0)
        {
            return;
        }

        var parentUserIds = await _parentStudents.AsQueryable()
            .InnerJoin<Parent>((ps, p) => ps.ParentId == p.Id)
            .Where((ps, p) =>
                ids.Contains(ps.StudentId) &&
                ps.TenantId == tenantId &&
                ps.IsDeleted == false &&
                ps.Status == (int)CommonStatus.Enabled &&
                p.TenantId == tenantId &&
                p.IsDeleted == false &&
                p.UserId > 0)
            .Select((ps, p) => p.UserId)
            .Distinct()
            .ToListAsync();

        if (parentUserIds.Count > 0)
        {
            await SendWeChatSubscribeAsync(tenantId, parentUserIds, templateCode, data, page);
        }
    }
}

/// <summary>
/// 提醒任务工具（创建课程时生成 T-24h / T-1h / T-10m 三个任务）
/// </summary>
public static class NotificationTaskHelper
{
    public static List<NotificationTask> BuildScheduleTasks(
        Schedule schedule,
        IEnumerable<long> userIds,
        DateTime now)
    {
        var tasks = new List<NotificationTask>();

        foreach (var userId in userIds.Distinct())
        {
            foreach (var lead in AppConstants.ReminderLeadMinutes)
            {
                var sendAt = schedule.StartTime.AddMinutes(-lead);
                if (sendAt <= now)
                {
                    continue;
                }

                tasks.Add(new NotificationTask
                {
                    TenantId = schedule.TenantId,
                    UserId = userId,
                    ScheduleId = schedule.Id,
                    TemplateCode = AppConstants.TemplateCode.ScheduleReminder,
                    SendAt = sendAt,
                    Status = (int)NotificationStatus.Pending,
                    CreatedTime = now
                });
            }
        }

        return tasks;
    }

    public static NotificationTask Build(
        long tenantId,
        long userId,
        string templateCode,
        DateTime sendAt,
        long? scheduleId = null)
        => new()
        {
            TenantId = tenantId,
            UserId = userId,
            ScheduleId = scheduleId,
            TemplateCode = templateCode,
            SendAt = sendAt,
            Status = (int)NotificationStatus.Pending,
            CreatedTime = DateTime.UtcNow
        };
}
