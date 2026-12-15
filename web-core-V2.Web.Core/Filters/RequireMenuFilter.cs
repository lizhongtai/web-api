using Microsoft.AspNetCore.Mvc.Filters;
using web_core_V2.Core.Common;
using web_core_V2.Core.Common.Attributes;
using web_core_V2.Core.Common.Exceptions;
using web_core_V2.Core.Domain.Entities;
using web_core_V2.Core.Infrastructure.Repositories;
using web_core_V2.Core.Infrastructure.Support;

namespace web_core_V2.Web.Core.Filters;

/// <summary>
/// 菜单权限过滤器：按当前用户角色在 SYS_ROLE_MENU 中的实时配置校验 [RequireMenu] 声明的菜单权限。
/// 与前端 menuCodes 同源，避免前后端权限规则割裂；管理员（SuperAdmin / TenantAdmin）直接放行。
/// </summary>
public sealed class RequireMenuFilter(
    IRepository<SysRole> roleRepo,
    IRepository<SysRoleMenu> roleMenuRepo) : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var attribute = context.Filters.OfType<RequireMenuAttribute>().LastOrDefault();
        if (attribute is null || attribute.MenuCodes.Length == 0)
        {
            await next();
            return;
        }

        if (CurrentUser.IsAdmin)
        {
            await next();
            return;
        }

        if (CurrentUser.UserId <= 0 || CurrentUser.Roles.Count == 0)
        {
            throw BusinessException.Forbidden("当前账号无权访问该功能");
        }

        var allowedMenus = await MenuResolver.ResolveAsync(
            roleRepo,
            roleMenuRepo,
            CurrentUser.TenantId,
            CurrentUser.Roles,
            isAdmin: false);

        var hasPermission = attribute.MenuCodes.Any(code =>
            allowedMenus.Contains(code, StringComparer.OrdinalIgnoreCase));

        if (!hasPermission)
        {
            throw BusinessException.Forbidden("当前账号未分配该菜单权限");
        }

        await next();
    }
}
