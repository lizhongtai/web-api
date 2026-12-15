using Hangfire.Dashboard;
using web_core_V2.Core.Domain.Constants;

namespace web_core_V2.Web.Core.Filters;

/// <summary>
/// Hangfire 仪表盘访问鉴权过滤器：
/// - 开发环境放行；
/// - 生产/测试环境仅允许已认证的 SuperAdmin 或 TenantAdmin 访问。
/// </summary>
public sealed class HangfireDashboardAuthorizationFilter(bool isDevelopment) : IDashboardAuthorizationFilter
{
    public bool Authorize(DashboardContext context)
    {
        if (isDevelopment)
        {
            return true;
        }

        var httpContext = context.GetHttpContext();
        var user = httpContext.User;
        if (user?.Identity?.IsAuthenticated != true)
        {
            return false;
        }

        return user.IsInRole(AppConstants.Role.SuperAdmin);
    }
}
