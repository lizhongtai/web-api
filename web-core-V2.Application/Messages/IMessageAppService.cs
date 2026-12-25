using Microsoft.AspNetCore.Mvc;
using web_core_V2.Application.Messages.Dto;
using web_core_V2.Core.Common.Results;

namespace web_core_V2.Application.Messages;

/// <summary>消息中心与微信订阅接口（doc 23 / doc 31）</summary>
public interface IMessageAppService
{
    Task<PagedResult<MessageDto>> GetPagedAsync([FromQuery] MessageQueryInput query);

    Task<int> UnreadCountAsync();

    Task<bool> ReadAsync(long id);

    Task<int> ReadAllAsync();

    Task<List<SubscriptionDto>> GetSubscriptionsAsync();

    Task<bool> SaveSubscriptionsApiAsync([FromBody] SubscriptionInput input);

    Task<AppUpdateBroadcastStatusDto> GetAppUpdateBroadcastStatusAsync();

    Task<AppUpdateBroadcastResultDto> BroadcastAppUpdateAsync([FromBody] AppUpdateBroadcastInput input);

    Task<AppUpdatePendingPlanDto> SaveAppUpdatePlanAsync([FromBody] AppUpdatePendingPlanInput input);

    Task<bool> CancelAppUpdatePlanAsync();

    Task<AppUpdateCheckReleaseResultDto> CheckAppUpdateReleaseAsync([FromBody] AppUpdateCheckReleaseInput input);
}
