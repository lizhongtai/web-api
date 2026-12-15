using Microsoft.AspNetCore.Mvc;
using web_core_V2.Application.Notices.Dto;
using web_core_V2.Core.Common.Results;

namespace web_core_V2.Application.Notices;

/// <summary>通知公告接口</summary>
public interface INoticeAppService
{
    Task<List<NoticeAudienceOptionDto>> GetAudienceOptionsAsync();

    Task<PagedResult<NoticeDto>> GetMyPagedAsync([FromQuery] NoticeQueryInput query);

    Task<PagedResult<NoticeDto>> GetManagePagedAsync([FromQuery] NoticeQueryInput query);

    Task<NoticeDto> GetAsync(long id);

    Task<long> PublishAsync([FromBody] PublishNoticeInput input);

    Task<bool> RevokeAsync(long id);

    Task<bool> SetTopNoticeAsync(long id, [FromBody] SetNoticeTopInput input);
}
