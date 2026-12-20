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
    private readonly IRepository<SysUser> _sysUserRepo;
    private readonly IWeChatService _weChat;
    private readonly ILogger<MessageAppService> _logger;

    public MessageAppService(
        IRepository<Message> messageRepo,
        IRepository<MessageRead> messageReadRepo,
        IRepository<NotificationSubscription> notificationSubscriptionRepo,
        IRepository<SysUser> sysUserRepo,
        IWeChatService weChat,
        ILogger<MessageAppService> logger)
    {
        _messageRepo = messageRepo;
        _messageReadRepo = messageReadRepo;
        _notificationSubscriptionRepo = notificationSubscriptionRepo;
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
        [AppConstants.TemplateCode.AttendanceResult] = ("签到结果", "签到、请假结果通知")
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
            AppConstants.TemplateCode.AttendanceResult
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

    /// <summary>向当前用户发送一条微信服务通知测试消息，并返回微信真实回执</summary>
    [Route("/api/notification/test-wechat")]
    [HttpPost]
    public async Task<WeChatTestPushResultDto> TestWeChatSubscribeAsync([FromBody] SubscriptionInput? input)
    {
        if (!string.IsNullOrWhiteSpace(input?.WxCode))
        {
            await TryBindCurrentUserOpenIdAsync(input.WxCode);
        }

        var user = await _sysUserRepo.AsQueryable()
            .Where(x => x.Id == CurrentUser.UserId && x.IsDeleted == false)
            .FirstAsync();

        if (user is null || string.IsNullOrWhiteSpace(user.OpenId))
        {
            return new WeChatTestPushResultDto
            {
                Success = false,
                HasOpenId = false,
                ErrorCode = -2,
                Message = "当前账号未绑定微信 OpenId，请先保存一次订阅设置或使用微信手机号快捷登录"
            };
        }

        var templateCode = input?.TemplateCodes?
            .FirstOrDefault(c => !string.IsNullOrWhiteSpace(c) && TemplateLabels.ContainsKey(c))
            ?? AppConstants.TemplateCode.ScheduleReminder;

        var nowCn = DateTime.UtcNow.AddHours(8);
        Dictionary<string, object> payload = templateCode switch
        {
            AppConstants.TemplateCode.HomeworkAssigned => new Dictionary<string, object>
            {
                ["thing1"] = WeChatTemplateValue.Thing("服务通知连通性测试"),
                ["time5"] = WeChatTemplateValue.Time(nowCn.AddHours(24)),
                ["thing18"] = WeChatTemplateValue.Thing("G课代表系统"),
                ["thing6"] = WeChatTemplateValue.Thing("收到此消息即代表订阅正常")
            },
            AppConstants.TemplateCode.HomeworkReviewed => new Dictionary<string, object>
            {
                ["thing1"] = WeChatTemplateValue.Thing("服务通知连通性测试"),
                ["thing6"] = WeChatTemplateValue.Thing(user.Nickname, "测试用户"),
                ["number4"] = WeChatTemplateValue.Number(100),
                ["thing7"] = WeChatTemplateValue.Thing("收到此消息即代表订阅正常")
            },
            AppConstants.TemplateCode.AttendanceResult => new Dictionary<string, object>
            {
                ["thing6"] = WeChatTemplateValue.Thing("服务通知连通性测试"),
                ["thing49"] = WeChatTemplateValue.Thing(user.Nickname, "测试用户"),
                ["phrase1"] = WeChatTemplateValue.Phrase("测试成功"),
                ["time52"] = WeChatTemplateValue.Time(nowCn),
                ["thing20"] = WeChatTemplateValue.Thing("收到此消息即代表订阅正常")
            },
            _ => new Dictionary<string, object>
            {
                ["thing12"] = WeChatTemplateValue.Thing("服务通知连通性测试"),
                ["thing3"] = WeChatTemplateValue.Thing("G课代表小程序"),
                ["time19"] = WeChatTemplateValue.Time(nowCn.AddMinutes(10)),
                ["time20"] = WeChatTemplateValue.Time(nowCn.AddMinutes(70)),
                ["thing4"] = WeChatTemplateValue.Thing("收到此消息即代表订阅正常")
            }
        };

        var res = await _weChat.SendSubscribeMessageDetailedAsync(
            user.OpenId,
            templateCode,
            payload,
            page: "pages/home/home");

        if (res.Success)
        {
            return new WeChatTestPushResultDto
            {
                Success = true,
                HasOpenId = true,
                ErrorCode = 0,
                Message = "测试通知已发送，请查看微信「服务通知」"
            };
        }

        var friendly = res.ErrorCode switch
        {
            43101 => "微信拒绝推送：当前未授权该模板，或一次性授权次数已用完，请重新点击保存订阅并勾选「总是保持以上选择」",
            40037 => "模板 ID 无效，请核对微信后台订阅模板 ID 是否一致",
            47003 => "模板字段参数校验失败，请核对微信后台模板字段名",
            40003 => "OpenId 无效或与当前小程序 AppId 不匹配",
            _ => $"发送失败（errcode={res.ErrorCode}）：{res.ErrorMessage}"
        };

        return new WeChatTestPushResultDto
        {
            Success = false,
            HasOpenId = true,
            ErrorCode = res.ErrorCode,
            Message = friendly
        };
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
}
