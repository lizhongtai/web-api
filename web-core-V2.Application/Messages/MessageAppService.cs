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

    /// <summary>查询全平台「功能更新通知」可触达订阅人数与最近一次推送记录</summary>
    [Route("/api/notification/app-update/status")]
    [HttpGet]
    public async Task<AppUpdateBroadcastStatusDto> GetAppUpdateBroadcastStatusAsync()
    {
        EnsureBroadcastAdmin();

        var openIds = await QueryAllAppUpdateOpenIdsAsync();
        var latestTask = await _notificationTaskRepo.AsQueryable()
            .Where(x => x.TemplateCode == AppConstants.TemplateCode.AppUpdate && x.IsDeleted == false)
            .OrderByDescending(x => x.CreatedTime)
            .FirstAsync();

        var audit = TryParseAudit(latestTask?.ErrorMessage);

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
            LastSentAt = latestTask?.SentAt ?? latestTask?.CreatedTime
        };
    }

    /// <summary>向全平台（跨机构按 OpenId 去重）已订阅用户发送「功能更新通知」</summary>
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
                    .Where(x => x.TemplateCode == AppConstants.TemplateCode.AppUpdate && x.IsDeleted == false)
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
                AutoTrigger = input?.AutoTrigger == true
            };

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
                ErrorMessage = JsonSerializer.Serialize(auditPayload),
                CreatedTime = nowUtc,
                CreatedUserId = CurrentUser.UserId
            };
            await _notificationTaskRepo.Insertable(auditTask).ExecuteCommandAsync();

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
