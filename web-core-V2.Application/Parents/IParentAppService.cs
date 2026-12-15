using Microsoft.AspNetCore.Mvc;
using web_core_V2.Application.Parents.Dto;
using web_core_V2.Core.Common.Results;

namespace web_core_V2.Application.Parents;

/// <summary>家长管理接口（doc 3）</summary>
public interface IParentAppService
{
    Task<PagedResult<ParentListDto>> GetPagedAsync([FromQuery] PagedRequest query);

    Task<List<MyChildDto>> GetMyChildrenAsync();

    Task<long> CreateAsync([FromBody] ParentInput input);

    Task<long> UpdateParentAsync(long id, [FromBody] ParentInput input);

    Task<bool> DeleteParentAsync(long id);

    Task<bool> BindStudentAsync(long id, [FromBody] BindStudentInput input);

    Task<bool> UnbindStudentAsync(long id, long studentId);
}
