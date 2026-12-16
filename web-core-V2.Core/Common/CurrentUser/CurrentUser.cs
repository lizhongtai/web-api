using System.Security.Claims;
using Furion;
using web_core_V2.Core.Common.Exceptions;
using web_core_V2.Core.Domain.Constants;
using web_core_V2.Core.Domain.Entities;
using web_core_V2.Core.Domain.Enums;

namespace web_core_V2.Core.Common;

/// <summary>
/// 当前登录用户静态上下文（直接从 Furion App.HttpContext?.User 解析 JWT Claims）。
/// 无需继承基类或注入 ICurrentUser，任意位置可直接通过 CurrentUser.TenantId / CurrentUser.UserId 调用。
/// </summary>
public static class CurrentUser
{
    private static ClaimsPrincipal? Principal => App.HttpContext?.User;

    public static bool IsAuthenticated => Principal?.Identity?.IsAuthenticated == true;

    public static long TenantId
    {
        get
        {
            if (!IsAuthenticated)
            {
                return 0;
            }

            // 仅超级管理员允许通过请求头 X-Tenant-Id 切换当前操作的所属机构，其余角色强制锁定 JWT 中的 tenant_id
            if (IsSuperAdmin)
            {
                var headerTenant = App.HttpContext?.Request.Headers["X-Tenant-Id"].ToString();
                if (!string.IsNullOrWhiteSpace(headerTenant) &&
                    long.TryParse(headerTenant.Trim(), out var overrideTenantId) &&
                    overrideTenantId > 0)
                {
                    return overrideTenantId;
                }
            }

            return GetLong(AppConstants.ClaimTypes.TenantId) ?? 0;
        }
    }

    public static long UserId =>
        IsAuthenticated
            ? (GetLong(AppConstants.ClaimTypes.UserId)
               ?? GetLong(ClaimTypes.NameIdentifier)
               ?? 0)
            : 0;

    public static string? Nickname =>
        GetString(AppConstants.ClaimTypes.Nickname)
        ?? Principal?.Identity?.Name;

    public static UserType UserType =>
        Enum.TryParse<UserType>(GetString(AppConstants.ClaimTypes.UserType), true, out var type)
            ? type
            : UserType.Student;

    public static IReadOnlyList<string> Roles =>
        Principal?.FindAll(AppConstants.ClaimTypes.Role)
            .Concat(Principal.FindAll(ClaimTypes.Role))
            .Concat(Principal.FindAll("role"))
            .Select(x => x.Value)
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct()
            .ToArray()
        ?? [];

    public static long? TeacherId => GetNullableLong("teacher_id");

    public static long? StudentId => GetNullableLong("student_id");

    public static bool IsSuperAdmin => IsInRole(AppConstants.Role.SuperAdmin);

    public static bool IsAdmin =>
        IsSuperAdmin ||
        IsInRole(AppConstants.Role.TenantAdmin) ||
        IsInRole("ADMIN") ||
        UserType == UserType.SuperAdmin ||
        UserType == UserType.TenantAdmin;

    public static bool IsAdminOrTeacher =>
        IsAdmin ||
        IsInRole(AppConstants.Role.Teacher) ||
        UserType == UserType.Teacher;

    public static bool IsInRole(string roleCode) =>
        Roles.Any(x => string.Equals(x, roleCode, StringComparison.OrdinalIgnoreCase));

    public static void RequireSuperAdmin()
    {
        if (!IsSuperAdmin)
        {
            throw BusinessException.Forbidden("仅超级管理员可执行此操作");
        }
    }

    public static void RequireAdmin()
    {
        if (!IsAdmin)
        {
            throw BusinessException.Forbidden("仅管理员可执行此操作");
        }
    }

    public static void RequireAdminOrTeacher()
    {
        if (!IsAdminOrTeacher)
        {
            throw BusinessException.Forbidden("仅老师或管理员可执行此操作");
        }
    }

    /// <summary>当前账号的老师档案 Id</summary>
    public static long RequireTeacherId() => TeacherId ?? throw BusinessException.Forbidden("当前账号不是老师");

    /// <summary>当前账号的老师档案 Id（可空）</summary>
    public static long? GetTeacherId() => TeacherId;

    public static DateTime Now => DateTime.UtcNow;

    public static void FillCreate(EntityBase entity, long tenantId, long userId)
    {
        entity.TenantId = tenantId;
        entity.CreatedTime = Now;
        entity.CreatedUserId = userId;
    }

    public static void FillUpdate(EntityBase entity, long userId)
    {
        entity.UpdatedTime = Now;
        entity.UpdatedUserId = userId;
    }

    private static string? GetString(string claimType) => Principal?.FindFirst(claimType)?.Value;

    private static long? GetLong(string claimType)
    {
        var value = GetString(claimType);
        return long.TryParse(value, out var result) ? result : null;
    }

    private static long? GetNullableLong(string claimType)
    {
        var value = GetString(claimType);
        return long.TryParse(value, out var result) && result > 0 ? result : null;
    }
}
