using Microsoft.AspNetCore.Mvc;
using web_core_V2.Application.Parents.Dto;
using web_core_V2.Core.Common.Results;

namespace web_core_V2.Application.Parents;

/// <summary>父母确认中心接口（2026-09 需求三）</summary>
public interface IParentConfirmationAppService
{
    Task<PagedResult<ParentConfirmListDto>> GetPagedAsync([FromQuery] ParentConfirmQueryInput query);

    Task<bool> HandleConfirmationAsync(long id, [FromBody] ParentConfirmHandleInput input);
}
