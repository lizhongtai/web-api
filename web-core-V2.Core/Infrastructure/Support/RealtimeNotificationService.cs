using Microsoft.AspNetCore.SignalR;
using web_core_V2.Core.Infrastructure.SignalR;

namespace web_core_V2.Core.Infrastructure.Support;

/// <summary>
/// 实时通知统一封装：业务服务只依赖本接口，不直接依赖 IHubContext（doc 9.5）
/// </summary>
public interface IRealtimeNotificationService
{
    Task UserAsync(long userId, RealtimeEvent evt);

    Task TeacherAsync(long teacherId, RealtimeEvent evt);

    Task StudentAsync(long studentId, RealtimeEvent evt);

    Task ParentAsync(long parentId, RealtimeEvent evt);

    Task ScheduleAsync(long scheduleId, RealtimeEvent evt);

    Task TenantAsync(long tenantId, RealtimeEvent evt);

    /// <summary>按事件内的 Routing 一次性分发</summary>
    Task PublishAsync(RealtimeEvent evt);
}

public sealed class RealtimeNotificationService(IHubContext<NotificationHub> hub) : IRealtimeNotificationService
{
    public Task UserAsync(long userId, RealtimeEvent evt)
        => hub.Clients.Group(HubGroups.User(userId)).SendAsync("ReceiveEvent", evt);

    public Task TeacherAsync(long teacherId, RealtimeEvent evt)
        => hub.Clients.Group(HubGroups.Teacher(teacherId)).SendAsync("ReceiveEvent", evt);

    public Task StudentAsync(long studentId, RealtimeEvent evt)
        => hub.Clients.Group(HubGroups.Student(studentId)).SendAsync("ReceiveEvent", evt);

    public Task ParentAsync(long parentId, RealtimeEvent evt)
        => hub.Clients.Group(HubGroups.Parent(parentId)).SendAsync("ReceiveEvent", evt);

    public Task ScheduleAsync(long scheduleId, RealtimeEvent evt)
        => hub.Clients.Group(HubGroups.Schedule(scheduleId)).SendAsync("ReceiveEvent", evt);

    public Task TenantAsync(long tenantId, RealtimeEvent evt)
        => hub.Clients.Group(HubGroups.Tenant(tenantId)).SendAsync("ReceiveEvent", evt);

    public async Task PublishAsync(RealtimeEvent evt)
    {
        var routing = evt.Routing;

        foreach (var userId in routing.UserIds.Distinct())
        {
            await UserAsync(userId, evt);
        }

        foreach (var teacherId in routing.TeacherIds.Distinct())
        {
            await TeacherAsync(teacherId, evt);
        }

        foreach (var studentId in routing.StudentIds.Distinct())
        {
            await StudentAsync(studentId, evt);
        }

        foreach (var parentId in routing.ParentIds.Distinct())
        {
            await ParentAsync(parentId, evt);
        }

        if (routing.ScheduleId.HasValue)
        {
            await ScheduleAsync(routing.ScheduleId.Value, evt);
        }

        if (routing.Tenant)
        {
            await TenantAsync(evt.TenantId, evt);
        }
    }
}

/// <summary>
/// 未启用实时通道时的空实现：业务代码无需判空（doc 14：连接异常不得阻塞业务）
/// </summary>
public sealed class NullRealtimeNotificationService : IRealtimeNotificationService
{
    public Task UserAsync(long userId, RealtimeEvent evt) => Task.CompletedTask;

    public Task TeacherAsync(long teacherId, RealtimeEvent evt) => Task.CompletedTask;

    public Task StudentAsync(long studentId, RealtimeEvent evt) => Task.CompletedTask;

    public Task ParentAsync(long parentId, RealtimeEvent evt) => Task.CompletedTask;

    public Task ScheduleAsync(long scheduleId, RealtimeEvent evt) => Task.CompletedTask;

    public Task TenantAsync(long tenantId, RealtimeEvent evt) => Task.CompletedTask;

    public Task PublishAsync(RealtimeEvent evt) => Task.CompletedTask;
}
