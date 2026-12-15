using web_core_V2.Core.Domain.Constants;
using web_core_V2.Core.Domain.Entities;
using web_core_V2.Core.Infrastructure.Repositories;

namespace web_core_V2.Core.Infrastructure.Support;

/// <summary>
/// 菜单解析：通过显式传入的角色与角色菜单仓储解析最终可见菜单编码集合。
/// </summary>
public static class MenuResolver
{
    public static async Task<List<string>> ResolveAsync(
        IRepository<SysRole> rolesRepo,
        IRepository<SysRoleMenu> roleMenusRepo,
        long tenantId,
        IReadOnlyList<string> roleCodes,
        bool isAdmin)
    {
        if (isAdmin)
        {
            return MenuCatalog.AllCodes();
        }

        if (roleCodes.Count == 0)
        {
            return [];
        }

        var codes = roleCodes
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (codes.Count == 0)
        {
            return [];
        }

        var roles = await rolesRepo.AsQueryable()
            .Where(x => x.TenantId == tenantId && x.IsDeleted == false && codes.Contains(x.RoleCode))
            .Select(x => new { x.Id, x.RoleCode })
            .ToListAsync();

        if (roles.Count == 0)
        {
            return [];
        }

        var roleIds = roles.Select(x => x.Id).ToList();
        var assignments = await roleMenusRepo.AsQueryable()
            .Where(x => x.TenantId == tenantId && x.IsDeleted == false && roleIds.Contains(x.RoleId))
            .Select(x => new { x.RoleId, x.MenuCode })
            .ToListAsync();

        var configuredRoleIds = assignments.Select(x => x.RoleId).ToHashSet();
        var resolved = new List<string>();

        foreach (var role in roles)
        {
            if (configuredRoleIds.Contains(role.Id))
            {
                resolved.AddRange(assignments
                    .Where(x => x.RoleId == role.Id)
                    .Select(x => x.MenuCode));
            }
            else
            {
                resolved.AddRange(MenuCatalog.DefaultsFor(role.RoleCode));
            }
        }

        return MenuCatalog.Normalize(resolved);
    }

    public static bool IsMenuAdmin(bool isSuperAdmin, IReadOnlyList<string> roleCodes)
        => isSuperAdmin || roleCodes.Contains(AppConstants.Role.TenantAdmin);
}
