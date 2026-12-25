using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SqlSugar;
using web_core_V2.Application.Messages.Dto;
using web_core_V2.Core.Common;
using web_core_V2.Core.Common.Exceptions;
using web_core_V2.Core.Common.Results;
using web_core_V2.Core.Domain.Constants;
using web_core_V2.Core.Domain.Entities;
using web_core_V2.Core.Domain.Enums;
using web_core_V2.Core.Infrastructure.Repositories;
using web_core_V2.Core.Infrastructure.WeChat;

namespace web_core_V2.Application.Messages;

/// <summary>消息中心与微信订阅服务（doc 23 / doc 31）</summary>
[ApiDescriptionSettings("Default")]
[Authorize]
public sealed class MessageAppService : IMessageAppService, IDynamicApiController, IScoped
{
    private readonly IRepository<Message> _messageRepo;
    private readonly IRepository<MessageRead> _messageReadRepo;
    private readonly IRepository<NotificationSubscription> _notificationSubscriptionRepo;
    private readonly IRepository<NotificationTask> _notificationTaskRepo;
    private readonly IRepository<SysUser> _sysUserRepo;
    private readonly IWeChatService _weChat;
    private readonly ILogger<MessageAppService> _logger;

    private static readonly SemaphoreSlim BroadcastLock = new(1, 1);

    public MessageAppService(
        IRepository<Message> messageRepo,
        IRepository<MessageRead> messageReadRepo,
        IRepository<NotificationSubscription> notificationSubscriptionRepo,
        IRepository<NotificationTask> notificationTaskRepo,
        IRepository<SysUser> sysUserRepo,
        IWeChatService weChat,
        ILogger<MessageAppService> logger)
    {
        _messageRepo = messageRepo;
        _messageReadRepo = messageReadRepo;
        _notificationSubscriptionRepo = notificationSubscriptionRepo;
        _notificationTaskRepo = notificationTaskRepo;
        _sysUserRepo = sysUserRepo;
        _weChat = weChat;
        _logger = logger;
    }

    [Route("/api/messages")]
    [HttpGet]
    public async Task<PagedResult<MessageDto>> GetPagedAsync([FromQuery] MessageQueryInput query)
    {
        RefAsync<int> total = 0;

        var items = await _messageRepo.AsQueryable()
            .Where(x => x.UserId == CurrentUser.UserId && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .WhereIF(query.Type.HasValue, x => x.Type == query.Type!.Value)
            .WhereIF(query.IsRead.HasValue, x => x.IsRead == query.IsRead!.Value)
            .OrderByDescending(x => x.CreatedTime)
            .Select(x => new MessageDto
            {
                Id = x.Id,
                Type = x.Type,
                Title = x.Title,
                Content = x.Content,
                RelatedType = x.RelatedType,
                RelatedId = x.RelatedId,
                IsRead = x.IsRead,
                ReadTime = x.ReadTime,
                CreatedTime = x.CreatedTime
            })
            .ToPageListAsync(query.Page, query.Take, total);

        return new PagedResult<MessageDto>
        {
            Items = items,
            Page = query.Page,
            PageSize = query.Take,
            Total = total.Value
        };
    }

    [Route("/api/messages/unread-count")]
    [HttpGet]
    public async Task<int> UnreadCountAsync()
    {
        return await _messageRepo.AsQueryable()
            .Where(x => x.UserId == CurrentUser.UserId && x.TenantId == CurrentUser.TenantId && x.IsRead == false && x.IsDeleted == false)
            .CountAsync();
    }

    [Route("/api/messages/{id:long}/read")]
    [HttpPost]
    public async Task<bool> ReadAsync(long id)
    {
        var message = await _messageRepo.AsQueryable()
            .Where(x => x.Id == id && x.UserId == CurrentUser.UserId && x.TenantId == CurrentUser.TenantId && x.IsDeleted == false)
            .FirstAsync() ?? throw BusinessException.NotFound("消息不存在");

        if (message.IsRead)
        {
            return true;
        }

        var now = DateTime.UtcNow;
        message.IsRead = true;
        message.ReadTime = now;

        await _messageRepo.Updateable(message)
            .UpdateColumns(x => new { x.IsRead, x.ReadTime })
            .ExecuteCommandAsync();

        await _messageReadRepo.Insertable(new MessageRead
        {
            TenantId = CurrentUser.TenantId,
            MessageId = id,
            UserId = CurrentUser.UserId,
            ReadTime = now,
            CreatedTime = now
        }).ExecuteCommandAsync();

        return true;
    }

    [Route("/api/messages/read-all")]
    [HttpPost]
    public async Task<int> ReadAllAsync()
    {
        var now = DateTime.UtcNow;
        var unreadIds = await _messageRepo.AsQueryable()
            .Where(x => x.UserId == CurrentUser.UserId && x.TenantId == CurrentUser.TenantId && x.IsRead == false && x.IsDeleted == false)
            .Select(x => x.Id)
            .ToListAsync();

        if (unreadIds.Count == 0)
        {
            return 0;
        }

        var affected = await _messageRepo.Updateable()
            .SetColumns(x => x.IsRead == true)
            .SetColumns(x => x.ReadTime == now)
            .Where(x => unreadIds.Contains(x.Id) && x.UserId == CurrentUser.UserId && x.TenantId == CurrentUser.TenantId && x.IsRead == false && x.IsDeleted == false)
            .ExecuteCommandAsync();

        if (affected > 0)
        {
            var reads = unreadIds.Select(mid => new MessageRead
            {
                TenantId = CurrentUser.TenantId,
                MessageId = mid,
                UserId = CurrentUser.UserId,
                ReadTime = now,
                CreatedTime = now
            }).ToArray();
            await _messageReadRepo.Insertable(reads).ExecuteCommandAsync();
        }

        return affected;
    }

    /// <summary>订阅模板的中文名与说明（doc 31.1，供小程序直接展示）</summary>
    private static readonly Dictionary<string, (string Name, string Description)> TemplateLabels = new()
    {
        [AppConstants.TemplateCode.ScheduleReminder] = ("课前提醒", "上课前按 24 小时 / 1 小时 / 10 分钟分档提醒"),
        [AppConstants.TemplateCode.ScheduleChanged] = ("课程变更", "课程取消或调课时通知"),
        [AppConstants.TemplateCode.HomeworkAssigned] = ("作业布置", "老师布置新作业时通知"),
        [AppConstants.TemplateCode.HomeworkReviewed] = ("作业批改", "老师批改完成后通知"),
        [AppConstants.TemplateCode.AttendanceResult] = ("签到结果", "签到、请假结果通知"),
        [AppConstants.TemplateCode.AppUpdate] = ("功能更新通知", "小程序发布新功能或体验升级时通知")
    };

    /// <summary>订阅消息授权列表（doc 31.1）</summary>
    [NonAction]
    public async Task<SubscriptionDto> GetSubscriptionAsync(string templateCode)
    {
        var entity = await _notificationSubscriptionRepo.AsQueryable()
            .Where(x => x.UserId == CurrentUser.UserId && x.TemplateCode == templateCode && x.TenantId == CurrentUser.TenantId)
            .FirstAsync();

        var label = TemplateLabels.TryGetValue(templateCode, out var found)
            ? found
            : (Name: templateCode, Description: string.Empty);

        return new SubscriptionDto
        {
            TemplateCode = templateCode,
            WeChatTemplateId = _weChat.ResolveTemplateId(templateCode),
            Name = label.Name,
            Description = label.Description,
            Enabled = entity?.Status == (int)CommonStatus.Enabled,
            GrantedTime = entity?.GrantedTime,
            ExpireTime = entity?.ExpireTime
        };
    }

    [Route("/api/notification/subscriptions")]
    [HttpGet]
    public async Task<List<SubscriptionDto>> GetSubscriptionsAsync()
    {
        var all = new[]
        {
            AppConstants.TemplateCode.ScheduleReminder,
            AppConstants.TemplateCode.ScheduleChanged,
            AppConstants.TemplateCode.HomeworkAssigned,
            AppConstants.TemplateCode.HomeworkReviewed,
            AppConstants.TemplateCode.AttendanceResult,
            AppConstants.TemplateCode.AppUpdate
        };

        var result = new List<SubscriptionDto>();
        foreach (var code in all.Where(x => !string.IsNullOrWhiteSpace(x)))
        {
            result.Add(await GetSubscriptionAsync(code));
        }

        return result;
    }

    /// <summary>保存订阅授权（doc 23 / doc 31）</summary>
    [Route("/api/notification/subscriptions")]
    [HttpPost]
    public async Task<bool> SaveSubscriptionsApiAsync([FromBody] SubscriptionInput input)
    {
        var validCodes = (input.TemplateCodes ?? [])
            .Where(c => !string.IsNullOrWhiteSpace(c) && TemplateLabels.ContainsKey(c))
            .Distinct()
            .ToList();

        var existing = await _notificationSubscriptionRepo.AsQueryable()
            .Where(x => x.UserId == CurrentUser.UserId && x.TenantId == CurrentUser.TenantId)
            .ToListAsync();

        foreach (var item in existing)
        {
            var enabled = validCodes.Contains(item.TemplateCode);
            item.Status = enabled ? (int)CommonStatus.Enabled : (int)CommonStatus.Disabled;
            item.GrantedTime = enabled ? item.GrantedTime ?? DateTime.UtcNow : null;
            CurrentUser.FillUpdate(item, CurrentUser.UserId);

            await _notificationSubscriptionRepo.Updateable(item)
                .UpdateColumns(x => new { x.Status, x.GrantedTime, x.UpdatedTime, x.UpdatedUserId })
                .ExecuteCommandAsync();
        }

        foreach (var code in validCodes)
        {
            if (existing.Any(x => x.TemplateCode == code))
            {
                continue;
            }

            var entity = new NotificationSubscription
            {
                UserId = CurrentUser.UserId,
                TemplateCode = code,
                Status = (int)CommonStatus.Enabled,
                GrantedTime = DateTime.UtcNow
            };
            CurrentUser.FillCreate(entity, CurrentUser.TenantId, CurrentUser.UserId);

            await _notificationSubscriptionRepo.Insertable(entity).ExecuteCommandAsync();
        }
        if (!string.IsNullOrWhiteSpace(input.WxCode))
        {
            await TryBindCurrentUserOpenIdAsync(input.WxCode);
        }

        return true;
    }

    private async Task TryBindCurrentUserOpenIdAsync(string wxCode)
    {
        if (!_weChat.IsConfigured || string.IsNullOrWhiteSpace(wxCode))
        {
            return;
        }

        try
        {
            var session = await _weChat.Code2SessionAsync(wxCode.Trim());
            if (string.IsNullOrWhiteSpace(session.OpenId))
            {
                return;
            }

            var user = await _sysUserRepo.AsQueryable()
                .Where(x => x.Id == CurrentUser.UserId && x.IsDeleted == false)
                .FirstAsync();
            if (user is null || user.OpenId == session.OpenId)
            {
                return;
            }

            await _sysUserRepo.Updateable()
                .SetColumns(x => new SysUser { OpenId = null, UnionId = null, UpdatedTime = DateTime.UtcNow, UpdatedUserId = user.Id })
                .Where(x => x.TenantId == user.TenantId &&
                            x.OpenId == session.OpenId &&
                            x.Id != user.Id &&
                            x.IsDeleted == false)
                .ExecuteCommandAsync();

            user.OpenId = session.OpenId;
            if (!string.IsNullOrWhiteSpace(session.UnionId))
            {
                user.UnionId = session.UnionId;
            }
            CurrentUser.FillUpdate(user, user.Id);
            await _sysUserRepo.Updateable(user)
                .UpdateColumns(x => new { x.OpenId, x.UnionId, x.UpdatedTime, x.UpdatedUserId })
                .ExecuteCommandAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "补绑当前用户微信 OpenId 失败 userId={UserId}", CurrentUser.UserId);
        }
    }

    private void EnsureBroadcastAdmin()
    {
        if (!CurrentUser.IsSuperAdmin && !CurrentUser.IsInRole(AppConstants.Role.TenantAdmin))
        {
            throw BusinessException.Forbidden("仅管理员可操作版本更新通知推送");
        }
    }

    private async Task<List<string>> QueryAllAppUpdateOpenIdsAsync()
    {
        var openIds = await _notificationSubscriptionRepo.AsQueryable()
            .InnerJoin<SysUser>((s, u) => s.UserId == u.Id)
            .Where((s, u) =>
                s.TemplateCode == AppConstants.TemplateCode.AppUpdate &&
                s.Status == (int)CommonStatus.Enabled &&
                s.IsDeleted == false &&
                u.IsDeleted == false &&
                u.OpenId != null &&
                u.OpenId != "")
            .Select((s, u) => u.OpenId!)
            .ToListAsync();

        return openIds
            .Select(x => x.Trim())
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static AppUpdateAuditPayload? TryParseAudit(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }
        try
        {
            return JsonSerializer.Deserialize<AppUpdateAuditPayload>(json);
        }
        catch
        {
            return null;
        }
    }

    private static readonly DateTime PendingPlanSentinelUtc = new(2099, 12, 31, 0, 0, 0, DateTimeKind.Utc);

    private static string NormalizeReleaseVersion(string? raw)
    {
        var s = (raw ?? string.Empty).Trim();
        while (s.StartsWith("v", StringComparison.OrdinalIgnoreCase))
        {
            s = s[1..].Trim();
        }
        return s;
    }

    private static bool IsVersionMatch(string clientVersion, string plannedKey)
    {
        var normClient = NormalizeReleaseVersion(clientVersion);
        var normPlan = NormalizeReleaseVersion(plannedKey);
        if (string.IsNullOrWhiteSpace(normClient) || string.IsNullOrWhiteSpace(normPlan))
        {
            return false;
        }
        if (string.Equals(normClient, normPlan, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return normPlan.EndsWith($"-v{normClient}", StringComparison.OrdinalIgnoreCase)
               || normPlan.EndsWith($"-{normClient}", StringComparison.OrdinalIgnoreCase);
    }

    private static AppUpdatePendingPlanDto? ToPendingPlanDto(NotificationTask? task)
    {
        if (task is null) return null;
        var audit = TryParseAudit(task.ErrorMessage);
        if (audit is null || string.IsNullOrWhiteSpace(audit.ReleaseKey) || string.IsNullOrWhiteSpace(audit.Content))
        {
            return null;
        }
        return new AppUpdatePendingPlanDto
        {
            TaskId = task.Id,
            ReleaseKey = audit.ReleaseKey,
            Content = audit.Content,
            Tip = string.IsNullOrWhiteSpace(audit.Tip) ? "点击进入体验最新功能" : audit.Tip,
            CreatedAt = task.CreatedTime
        };
    }

    private async Task<bool> HasSentReleaseKeyAsync(string releaseKey)
    {
        if (string.IsNullOrWhiteSpace(releaseKey)) return false;
        var recentSent = await _notificationTaskRepo.AsQueryable()
            .Where(x => x.TemplateCode == AppConstants.TemplateCode.AppUpdate &&
                        x.Status == (int)NotificationStatus.Sent &&
                        x.IsDeleted == false)
            .OrderByDescending(x => x.CreatedTime)
            .Take(50)
            .ToListAsync();

        return recentSent.Any(t =>
        {
            var prev = TryParseAudit(t.ErrorMessage);
            return prev != null && (
                string.Equals(prev.ReleaseKey, releaseKey, StringComparison.OrdinalIgnoreCase) ||
                IsVersionMatch(releaseKey, prev.ReleaseKey) ||
                IsVersionMatch(prev.ReleaseKey, releaseKey));
        });
    }

    private async Task<AppUpdateBroadcastResultDto> ExecuteAppUpdateBroadcastAsync(
        string effectiveKey,
        string content,
        string tip,
        bool autoTrigger,
        NotificationTask? existingPendingTask)
    {
        var openIds = await QueryAllAppUpdateOpenIdsAsync();
        var nowUtc = DateTime.UtcNow;
        var cnNow = nowUtc.AddHours(8);

        var data = new Dictionary<string, object>
        {
            ["thing1"] = WeChatTemplateValue.Thing(content, "小程序功能已升级"),
            ["time2"] = WeChatTemplateValue.Time(cnNow),
            ["thing3"] = WeChatTemplateValue.Thing(tip, "点击进入体验最新功能")
        };

        var sentCount = 0;
        var failedCount = 0;

        foreach (var openId in openIds)
        {
            try
            {
                var res = await _weChat.SendSubscribeMessageDetailedAsync(
                    openId,
                    AppConstants.TemplateCode.AppUpdate,
                    data,
                    "pages/home/home");
                if (res.Success) sentCount++;
                else failedCount++;
            }
            catch (Exception ex)
            {
                failedCount++;
                _logger.LogWarning(ex, "发送功能更新通知异常 openId={OpenId}", openId);
            }
        }

        var auditPayload = new AppUpdateAuditPayload
        {
            ReleaseKey = effectiveKey,
            Content = content,
            Tip = tip,
            TargetCount = openIds.Count,
            SentCount = sentCount,
            FailedCount = failedCount,
            AutoTrigger = autoTrigger
        };

        var serialized = JsonSerializer.Serialize(auditPayload);

        if (existingPendingTask != null)
        {
            existingPendingTask.SendAt = nowUtc;
            existingPendingTask.SentAt = nowUtc;
            existingPendingTask.Status = (int)NotificationStatus.Sent;
            existingPendingTask.ErrorMessage = serialized;
            existingPendingTask.UpdatedTime = nowUtc;
            existingPendingTask.UpdatedUserId = CurrentUser.UserId;
            await _notificationTaskRepo.Updateable(existingPendingTask)
                .UpdateColumns(x => new
                {
                    x.SendAt,
                    x.SentAt,
                    x.Status,
                    x.ErrorMessage,
                    x.UpdatedTime,
                    x.UpdatedUserId
                })
                .ExecuteCommandAsync();
        }
        else
        {
            var auditTask = new NotificationTask
            {
                TenantId = CurrentUser.TenantId,
                UserId = CurrentUser.UserId,
                ScheduleId = null,
                TemplateCode = AppConstants.TemplateCode.AppUpdate,
                SendAt = nowUtc,
                SentAt = nowUtc,
                Status = (int)NotificationStatus.Sent,
                RetryCount = 0,
                ErrorMessage = serialized,
                CreatedTime = nowUtc,
                CreatedUserId = CurrentUser.UserId
            };
            await _notificationTaskRepo.Insertable(auditTask).ExecuteCommandAsync();

            // 手动发送了同版本号时，自动取消对应的待发自动推送计划，杜绝重复推送
            var pendings = await _notificationTaskRepo.AsQueryable()
                .Where(x => x.TemplateCode == AppConstants.TemplateCode.AppUpdate &&
                            x.Status == (int)NotificationStatus.Pending &&
                            x.IsDeleted == false)
                .ToListAsync();

            foreach (var p in pendings)
            {
                var pAudit = TryParseAudit(p.ErrorMessage);
                if (pAudit != null && (
                        string.Equals(pAudit.ReleaseKey, effectiveKey, StringComparison.OrdinalIgnoreCase) ||
                        IsVersionMatch(effectiveKey, pAudit.ReleaseKey) ||
                        IsVersionMatch(pAudit.ReleaseKey, effectiveKey)))
                {
                    p.Status = (int)NotificationStatus.Cancelled;
                    p.UpdatedTime = nowUtc;
                    p.UpdatedUserId = CurrentUser.UserId;
                    await _notificationTaskRepo.Updateable(p)
                        .UpdateColumns(x => new { x.Status, x.UpdatedTime, x.UpdatedUserId })
                        .ExecuteCommandAsync();
                }
            }
        }

        return new AppUpdateBroadcastResultDto
        {
            AlreadySent = false,
            ReleaseKey = effectiveKey,
            Content = content,
            Tip = tip,
            TargetCount = openIds.Count,
            SentCount = sentCount,
            FailedCount = failedCount,
            SentAt = nowUtc,
            Message = openIds.Count == 0
                ? "当前暂无已订阅「功能更新通知」的绑定用户"
                : $"已推送完成：成功 {sentCount} 人，未授权/失败 {failedCount} 人"
        };
    }

    /// <summary>查询全平台「功能更新通知」可触达订阅人数、待发计划与最近一次推送记录</summary>
    [Route("/api/notification/app-update/status")]
    [HttpGet]
    public async Task<AppUpdateBroadcastStatusDto> GetAppUpdateBroadcastStatusAsync()
    {
        EnsureBroadcastAdmin();

        var openIds = await QueryAllAppUpdateOpenIdsAsync();
        var latestSentTask = await _notificationTaskRepo.AsQueryable()
            .Where(x => x.TemplateCode == AppConstants.TemplateCode.AppUpdate &&
                        x.Status == (int)NotificationStatus.Sent &&
                        x.IsDeleted == false)
            .OrderByDescending(x => x.CreatedTime)
            .FirstAsync();

        var pendingTask = await _notificationTaskRepo.AsQueryable()
            .Where(x => x.TemplateCode == AppConstants.TemplateCode.AppUpdate &&
                        x.Status == (int)NotificationStatus.Pending &&
                        x.IsDeleted == false)
            .OrderByDescending(x => x.CreatedTime)
            .FirstAsync();

        var audit = TryParseAudit(latestSentTask?.ErrorMessage);

        return new AppUpdateBroadcastStatusDto
        {
            SubscriberCount = openIds.Count,
            TemplateId = _weChat.ResolveTemplateId(AppConstants.TemplateCode.AppUpdate),
            LastReleaseKey = audit?.ReleaseKey,
            LastContent = audit?.Content,
            LastTip = audit?.Tip,
            LastTargetCount = audit?.TargetCount ?? 0,
            LastSentCount = audit?.SentCount ?? 0,
            LastFailedCount = audit?.FailedCount ?? 0,
            LastSentAt = latestSentTask?.SentAt ?? latestSentTask?.CreatedTime,
            LastAutoTrigger = audit?.AutoTrigger ?? false,
            PendingRelease = ToPendingPlanDto(pendingTask)
        };
    }

    /// <summary>向全平台（跨机构按 OpenId 去重）已订阅用户立即发送「功能更新通知」</summary>
    [Route("/api/notification/app-update/broadcast")]
    [HttpPost]
    public async Task<AppUpdateBroadcastResultDto> BroadcastAppUpdateAsync([FromBody] AppUpdateBroadcastInput input)
    {
        EnsureBroadcastAdmin();

        var content = (input?.Content ?? string.Empty).Trim();
        var tip = (input?.Tip ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(tip))
        {
            tip = "点击进入体验最新功能";
        }
        var releaseKey = (input?.ReleaseKey ?? string.Empty).Trim();

        if (string.IsNullOrWhiteSpace(content))
        {
            if (input?.AutoTrigger == true)
            {
                return new AppUpdateBroadcastResultDto
                {
                    AlreadySent = false,
                    SentCount = 0,
                    Message = "未填写更新内容，已跳过推送"
                };
            }
            throw BusinessException.Param("请填写更新内容");
        }

        await BroadcastLock.WaitAsync();
        try
        {
            if (!string.IsNullOrWhiteSpace(releaseKey))
            {
                var recentTasks = await _notificationTaskRepo.AsQueryable()
                    .Where(x => x.TemplateCode == AppConstants.TemplateCode.AppUpdate &&
                                x.Status == (int)NotificationStatus.Sent &&
                                x.IsDeleted == false)
                    .OrderByDescending(x => x.CreatedTime)
                    .Take(50)
                    .ToListAsync();

                foreach (var t in recentTasks)
                {
                    var prev = TryParseAudit(t.ErrorMessage);
                    if (prev != null && string.Equals(prev.ReleaseKey, releaseKey, StringComparison.OrdinalIgnoreCase))
                    {
                        return new AppUpdateBroadcastResultDto
                        {
                            AlreadySent = true,
                            ReleaseKey = prev.ReleaseKey,
                            Content = prev.Content,
                            Tip = prev.Tip,
                            TargetCount = prev.TargetCount,
                            SentCount = prev.SentCount,
                            FailedCount = prev.FailedCount,
                            SentAt = t.SentAt ?? t.CreatedTime,
                            Message = "该版本已推送过，已自动去重跳过"
                        };
                    }
                }
            }

            var effectiveKey = string.IsNullOrWhiteSpace(releaseKey)
                ? $"manual-{DateTime.UtcNow.AddHours(8):yyyyMMddHHmmss}"
                : releaseKey;

            return await ExecuteAppUpdateBroadcastAsync(effectiveKey, content, tip, autoTrigger: false, existingPendingTask: null);
        }
        finally
        {
            BroadcastLock.Release();
        }
    }

    /// <summary>登记或更新「待发自动推送计划」：新版过审上线后，任意首位用户打开小程序即会自动触发全员推送</summary>
    [Route("/api/notification/app-update/plan")]
    [HttpPost]
    public async Task<AppUpdatePendingPlanDto> SaveAppUpdatePlanAsync([FromBody] AppUpdatePendingPlanInput input)
    {
        EnsureBroadcastAdmin();

        var releaseKey = (input?.ReleaseKey ?? string.Empty).Trim();
        var content = (input?.Content ?? string.Empty).Trim();
        var tip = (input?.Tip ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(tip))
        {
            tip = "点击进入体验最新功能";
        }
        if (string.IsNullOrWhiteSpace(releaseKey))
        {
            throw BusinessException.Param("请填写目标版本号（与微信公众平台发版版本号一致，如 1.0.8）");
        }
        if (string.IsNullOrWhiteSpace(content))
        {
            throw BusinessException.Param("请填写更新内容");
        }

        await BroadcastLock.WaitAsync();
        try
        {
            if (await HasSentReleaseKeyAsync(releaseKey))
            {
                throw BusinessException.Param("该版本号已推送过更新通知，请填写新的版本号");
            }

            var nowUtc = DateTime.UtcNow;
            await _notificationTaskRepo.Updateable()
                .SetColumns(x => new NotificationTask
                {
                    Status = (int)NotificationStatus.Cancelled,
                    UpdatedTime = nowUtc,
                    UpdatedUserId = CurrentUser.UserId
                })
                .Where(x => x.TemplateCode == AppConstants.TemplateCode.AppUpdate &&
                            x.Status == (int)NotificationStatus.Pending &&
                            x.IsDeleted == false)
                .ExecuteCommandAsync();

            var payload = new AppUpdateAuditPayload
            {
                ReleaseKey = releaseKey,
                Content = content,
                Tip = tip,
                AutoTrigger = true
            };

            var planTask = new NotificationTask
            {
                TenantId = CurrentUser.TenantId,
                UserId = CurrentUser.UserId,
                ScheduleId = null,
                TemplateCode = AppConstants.TemplateCode.AppUpdate,
                SendAt = PendingPlanSentinelUtc,
                SentAt = null,
                Status = (int)NotificationStatus.Pending,
                RetryCount = 0,
                ErrorMessage = JsonSerializer.Serialize(payload),
                CreatedTime = nowUtc,
                CreatedUserId = CurrentUser.UserId
            };
            planTask.Id = await _notificationTaskRepo.Insertable(planTask).ExecuteReturnSnowflakeIdAsync();

            return new AppUpdatePendingPlanDto
            {
                TaskId = planTask.Id,
                ReleaseKey = releaseKey,
                Content = content,
                Tip = tip,
                CreatedAt = nowUtc
            };
        }
        finally
        {
            BroadcastLock.Release();
        }
    }

    /// <summary>取消当前待发的自动推送计划</summary>
    [Route("/api/notification/app-update/plan")]
    [HttpDelete]
    public async Task<bool> CancelAppUpdatePlanAsync()
    {
        EnsureBroadcastAdmin();

        var nowUtc = DateTime.UtcNow;
        await _notificationTaskRepo.Updateable()
            .SetColumns(x => new NotificationTask
            {
                Status = (int)NotificationStatus.Cancelled,
                UpdatedTime = nowUtc,
                UpdatedUserId = CurrentUser.UserId
            })
            .Where(x => x.TemplateCode == AppConstants.TemplateCode.AppUpdate &&
                        x.Status == (int)NotificationStatus.Pending &&
                        x.IsDeleted == false)
            .ExecuteCommandAsync();

        return true;
    }

    /// <summary>全平台任意已登录用户在正式版小程序打开时静默上报版本号；若命中管理员预登记的待发计划，立即触发一次全员更新通知</summary>
    [Route("/api/notification/app-update/check-release")]
    [HttpPost]
    public async Task<AppUpdateCheckReleaseResultDto> CheckAppUpdateReleaseAsync([FromBody] AppUpdateCheckReleaseInput input)
    {
        var envVersion = (input?.EnvVersion ?? string.Empty).Trim();
        var clientVersion = (input?.ClientVersion ?? string.Empty).Trim();

        if (!string.Equals(envVersion, "release", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(clientVersion))
        {
            return new AppUpdateCheckReleaseResultDto { Triggered = false, Message = "非正式版已跳过" };
        }

        // 无锁快查：平时没有待发计划或版本不匹配时零锁开销直接返回
        var pendingFast = await _notificationTaskRepo.AsQueryable()
            .Where(x => x.TemplateCode == AppConstants.TemplateCode.AppUpdate &&
                        x.Status == (int)NotificationStatus.Pending &&
                        x.IsDeleted == false)
            .OrderByDescending(x => x.CreatedTime)
            .FirstAsync();

        var fastAudit = TryParseAudit(pendingFast?.ErrorMessage);
        if (pendingFast is null || fastAudit is null || !IsVersionMatch(clientVersion, fastAudit.ReleaseKey))
        {
            return new AppUpdateCheckReleaseResultDto { Triggered = false };
        }

        await BroadcastLock.WaitAsync();
        try
        {
            // 双重核验：防止并发多位用户同时触发
            var pendingTask = await _notificationTaskRepo.AsQueryable()
                .Where(x => x.Id == pendingFast.Id &&
                            x.TemplateCode == AppConstants.TemplateCode.AppUpdate &&
                            x.Status == (int)NotificationStatus.Pending &&
                            x.IsDeleted == false)
                .FirstAsync();

            var audit = TryParseAudit(pendingTask?.ErrorMessage);
            if (pendingTask is null || audit is null || string.IsNullOrWhiteSpace(audit.Content) || !IsVersionMatch(clientVersion, audit.ReleaseKey))
            {
                return new AppUpdateCheckReleaseResultDto { Triggered = false };
            }

            if (await HasSentReleaseKeyAsync(audit.ReleaseKey))
            {
                pendingTask.Status = (int)NotificationStatus.Cancelled;
                pendingTask.UpdatedTime = DateTime.UtcNow;
                pendingTask.UpdatedUserId = CurrentUser.UserId;
                await _notificationTaskRepo.Updateable(pendingTask)
                    .UpdateColumns(x => new { x.Status, x.UpdatedTime, x.UpdatedUserId })
                    .ExecuteCommandAsync();
                return new AppUpdateCheckReleaseResultDto { Triggered = false, ReleaseKey = audit.ReleaseKey, Message = "该版本已发送" };
            }

            var tip = string.IsNullOrWhiteSpace(audit.Tip) ? "点击进入体验最新功能" : audit.Tip;
            var res = await ExecuteAppUpdateBroadcastAsync(audit.ReleaseKey, audit.Content, tip, autoTrigger: true, existingPendingTask: pendingTask);
            return new AppUpdateCheckReleaseResultDto
            {
                Triggered = true,
                ReleaseKey = res.ReleaseKey,
                SentCount = res.SentCount,
                Message = res.Message
            };
        }
        finally
        {
            BroadcastLock.Release();
        }
    }

    private sealed class AppUpdateAuditPayload
    {
        public string ReleaseKey { get; set; } = string.Empty;
        public string Content { get; set; } = string.Empty;
        public string Tip { get; set; } = string.Empty;
        public int TargetCount { get; set; }
        public int SentCount { get; set; }
        public int FailedCount { get; set; }
        public bool AutoTrigger { get; set; }
    }
}
