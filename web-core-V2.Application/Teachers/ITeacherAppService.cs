using Microsoft.AspNetCore.Mvc;
using web_core_V2.Application.Statistics.Dto;
using web_core_V2.Application.Teachers.Dto;
using web_core_V2.Core.Common.Results;

namespace web_core_V2.Application.Teachers;

/// <summary>老师管理与老师首页聚合接口（doc 3）</summary>
public interface ITeacherAppService
{
    Task<PagedResult<TeacherListDto>> GetPagedAsync([FromQuery] TeacherQueryInput query);

    Task<List<TeacherListDto>> GetOptionsAsync();

    Task<long> CreateAsync([FromBody] TeacherInput input);

    Task<long> UpdateTeacherAsync(long id, [FromBody] TeacherInput input);

    Task<bool> DeleteTeacherAsync(long id);

    Task<TeacherDashboardDto> GetDashboardAsync();
}
