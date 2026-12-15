using Microsoft.AspNetCore.Mvc;
using web_core_V2.Application.System.Dto;
using web_core_V2.Core.Common.Results;

namespace web_core_V2.Application.System;

/// <summary>系统管理接口（doc 3）</summary>
public interface ISystemAppService
{
    Task<PagedResult<UserListDto>> GetUsersAsync([FromQuery] UserQueryInput query);

    Task<long> CreateUserAsync([FromBody] SysUserInput input);

    Task<long> UpdateUserApiAsync(long id, [FromBody] SysUserInput input);

    Task<List<RoleDto>> GetRolesAsync();

    Task<long> CreateRoleAsync([FromBody] RoleInput input);

    Task<List<MenuNodeDto>> GetMenusAsync();

    Task<List<RoleMenuDto>> GetRoleMenusAsync();

    Task<bool> AssignRoleMenusAsync(long roleId, [FromBody] AssignRoleMenuInput input);

    Task<bool> AssignRolesAsync(long userId, [FromBody] AssignRoleInput input);

    Task<PagedResult<OperationLogDto>> GetLogsAsync([FromQuery] OperationLogQueryInput query);
}
