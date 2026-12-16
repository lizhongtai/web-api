using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Caching.Memory;
using web_core_V2.Core.Common;
using web_core_V2.Core.Common.Exceptions;
using web_core_V2.Core.Domain.Entities;
using web_core_V2.Core.Domain.Enums;
using web_core_V2.Core.Infrastructure.Repositories;

namespace web_core_V2.Web.Core.Filters;

/// <summary>
/// 机构状态实时拦截过滤器：
/// 当某机构被停用或已过有效期时，实时阻断该机构下所有已登录非超管用户的一切业务请求（含未过期的旧 JWT）。
/// 超管（SUPER_ADMIN）以及登出/切机构接口放行，确保管理员可重新启用机构、多机构用户可切往其他启用机构。
/// </summary>
public sealed class TenantStatusFilter(
    IRepository<SysTenant> tenantRepo,
    IMemoryCache memoryCache) : IAsyncActionFilter
{
    public static string CacheKey(long tenantId) => $"tenant:status:{tenantId}";

    private static readonly string[] BypassPaths =
    [
        "/api/auth/logout",
        "/api/auth/my-tenants",
        "/api/auth/switch-tenant"
    ];

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (!CurrentUser.IsAuthenticated || CurrentUser.IsSuperAdmin)
        {
            await next();
            return;
        }

        if (context.ActionDescriptor.EndpointMetadata.OfType<IAllowAnonymous>().Any())
        {
            await next();
            return;
        }

        var path = context.HttpContext.Request.Path.Value ?? string.Empty;
        if (BypassPaths.Any(p => path.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
        {
            await next();
            return;
        }

        var tenantId = CurrentUser.TenantId;
        if (tenantId <= 0)
        {
            await next();
            return;
        }

        var cacheKey = CacheKey(tenantId);
        if (!memoryCache.TryGetValue(cacheKey, out TenantAvailability? availability) || availability is null)
        {
            var tenant = await tenantRepo.AsQueryable()
                .Where(x => x.Id == tenantId && x.IsDeleted == false)
                .Select(x => new { x.Status, x.ExpireTime })
                .FirstAsync();

            if (tenant is null)
            {
                availability = new TenantAvailability(false, "当前所属机构不存在或已被删除");
            }
            else if (tenant.Status != (int)CommonStatus.Enabled)
            {
                availability = new TenantAvailability(false, "当前所属机构已停用，所属数据暂不可使用，请联系管理员");
            }
            else if (tenant.ExpireTime.HasValue && tenant.ExpireTime.Value < DateTime.UtcNow)
            {
                availability = new TenantAvailability(false, "当前所属机构服务已到期，请联系管理员续期");
            }
            else
            {
                availability = new TenantAvailability(true, string.Empty);
            }

            memoryCache.Set(cacheKey, availability, TimeSpan.FromSeconds(30));
        }

        if (!availability.IsAvailable)
        {
            throw BusinessException.Forbidden(availability.Reason);
        }

        await next();
    }

    private sealed record TenantAvailability(bool IsAvailable, string Reason);
}
