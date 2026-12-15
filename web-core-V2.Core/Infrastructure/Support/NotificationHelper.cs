using web_core_V2.Core.Domain.Constants;
using web_core_V2.Core.Domain.Entities;
using web_core_V2.Core.Domain.Enums;
using web_core_V2.Core.Infrastructure.Repositories;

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
}

/// <summary>
/// 站内信写入工具（显式注入 Student / ParentStudent / Message 仓储）
/// </summary>
public sealed class MessageWriter : IMessageWriter
{
    private readonly IRepository<Student> _students;
    private readonly IRepository<ParentStudent> _parentStudents;
    private readonly IRepository<Message> _messages;

    public MessageWriter(
        IRepository<Student> students,
        IRepository<ParentStudent> parentStudents,
        IRepository<Message> messages)
    {
        _students = students;
        _parentStudents = parentStudents;
        _messages = messages;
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
