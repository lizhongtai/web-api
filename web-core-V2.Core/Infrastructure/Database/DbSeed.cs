using SqlSugar;
using web_core_V2.Core.Common.Security;
using web_core_V2.Core.Infrastructure.Support;
using web_core_V2.Core.Domain.Constants;
using web_core_V2.Core.Domain.Entities;
using web_core_V2.Core.Domain.Enums;

namespace web_core_V2.Core.Infrastructure.Database;

/// <summary>
/// 初始化种子数据：仅初始化默认租户、基础权限、角色、角色菜单以及内置管理员账号 admin（不含任何业务测试数据）
/// </summary>
public static class DbSeed
{
    public static async Task SeedAsync(ISqlSugarClient db, IConfiguration configuration)
    {
        var now = DateTime.UtcNow;

        // 1. 默认租户（兼容已存在的 DEMO 或 DEFAULT 租户）
        var tenant = await db.Queryable<SysTenant>()
            .Where(x => x.TenantCode == "DEFAULT" || x.TenantCode == "DEMO" || x.Id == AppConstants.DefaultTenantId)
            .OrderBy(x => x.Id)
            .FirstAsync();

        if (tenant is null)
        {
            tenant = new SysTenant
            {
                TenantId = AppConstants.DefaultTenantId,
                TenantCode = "DEFAULT",
                TenantName = "格物致新工作室",
                ContactName = AppConstants.AdminAccount,
                ContactPhone = string.Empty,
                Status = (int)CommonStatus.Enabled,
                ExpireTime = DateTime.UtcNow.AddYears(10),
                CreatedTime = now
            };
            tenant.Id = await db.Insertable(tenant).ExecuteReturnBigIdentityAsync();
        }

        // 2. 基础 API 权限
        var permissions = new Dictionary<string, string>
        {
            [AppConstants.Permission.ScheduleView] = "查看排课",
            [AppConstants.Permission.ScheduleCreate] = "创建排课",
            [AppConstants.Permission.ScheduleUpdate] = "修改排课",
            [AppConstants.Permission.ScheduleCancel] = "取消排课",
            [AppConstants.Permission.ScheduleReschedule] = "调课",
            [AppConstants.Permission.StudentView] = "查看学生",
            [AppConstants.Permission.StudentCreate] = "新增学生",
            [AppConstants.Permission.StudentUpdate] = "修改学生",
            [AppConstants.Permission.StudentDelete] = "删除学生",
            [AppConstants.Permission.AttendanceView] = "查看考勤",
            [AppConstants.Permission.AttendanceSign] = "签到",
            [AppConstants.Permission.AttendanceUpdate] = "修改考勤",
            [AppConstants.Permission.HomeworkView] = "查看作业",
            [AppConstants.Permission.HomeworkCreate] = "布置作业",
            [AppConstants.Permission.HomeworkSubmit] = "提交作业",
            [AppConstants.Permission.HomeworkReview] = "批改作业",
            [AppConstants.Permission.StudyView] = "查看学习记录",
            [AppConstants.Permission.StudyCreate] = "新增学习记录",
            [AppConstants.Permission.StudyUpdate] = "修改学习记录"
        };

        foreach (var item in permissions)
        {
            var exists = await db.Queryable<SysPermission>()
                .AnyAsync(x => x.PermissionCode == item.Key);

            if (!exists)
            {
                await db.Insertable(new SysPermission
                {
                    TenantId = tenant.Id,
                    PermissionCode = item.Key,
                    PermissionName = item.Value,
                    PermissionType = "API",
                    CreatedTime = now
                }).ExecuteCommandAsync();
            }
        }

        // 3. 基础角色
        var roleNames = new Dictionary<string, string>
        {
            [AppConstants.Role.SuperAdmin] = "系统管理员",
            [AppConstants.Role.TenantAdmin] = "工作室管理员",
            [AppConstants.Role.Teacher] = "老师",
            [AppConstants.Role.Student] = "学生",
            [AppConstants.Role.Parent] = "家长"
        };

        foreach (var item in roleNames)
        {
            var exists = await db.Queryable<SysRole>()
                .AnyAsync(x => x.TenantId == tenant.Id && x.RoleCode == item.Key);

            if (exists)
            {
                continue;
            }

            var role = new SysRole
            {
                TenantId = tenant.Id,
                RoleCode = item.Key,
                RoleName = item.Value,
                Status = (int)CommonStatus.Enabled,
                Description = item.Value,
                CreatedTime = now
            };
            role.Id = await db.Insertable(role).ExecuteReturnBigIdentityAsync();

            if (item.Key is AppConstants.Role.SuperAdmin or AppConstants.Role.TenantAdmin)
            {
                var allPermissions = await db.Queryable<SysPermission>().ToListAsync();
                foreach (var permission in allPermissions)
                {
                    await db.Insertable(new SysRolePermission
                    {
                        TenantId = tenant.Id,
                        RoleId = role.Id,
                        PermissionId = permission.Id,
                        CreatedTime = now
                    }).ExecuteCommandAsync();
                }
            }
            else if (item.Key == AppConstants.Role.Teacher)
            {
                var teacherPermissions = await db.Queryable<SysPermission>()
                    .Where(x => x.PermissionCode.StartsWith("schedule:") ||
                                x.PermissionCode.StartsWith("student:") ||
                                x.PermissionCode.StartsWith("attendance:") ||
                                x.PermissionCode.StartsWith("homework:") ||
                                x.PermissionCode.StartsWith("study:"))
                    .ToListAsync();

                foreach (var permission in teacherPermissions)
                {
                    await db.Insertable(new SysRolePermission
                    {
                        TenantId = tenant.Id,
                        RoleId = role.Id,
                        PermissionId = permission.Id,
                        CreatedTime = now
                    }).ExecuteCommandAsync();
                }
            }
        }

        // 4. 角色-菜单初始分配（幂等）
        foreach (var roleCode in roleNames.Keys)
        {
            var role = await db.Queryable<SysRole>()
                .Where(x => x.TenantId == tenant.Id && x.RoleCode == roleCode)
                .FirstAsync();

            if (role is null)
            {
                continue;
            }

            var configured = await db.Queryable<SysRoleMenu>()
                .AnyAsync(x => x.TenantId == tenant.Id && x.RoleId == role.Id);

            if (configured)
            {
                continue;
            }

            foreach (var menuCode in MenuCatalog.DefaultsFor(roleCode))
            {
                await db.Insertable(new SysRoleMenu
                {
                    TenantId = tenant.Id,
                    RoleId = role.Id,
                    MenuCode = menuCode,
                    CreatedTime = now
                }).ExecuteCommandAsync();
            }
        }

        // 4.5 新增菜单幂等补齐
        foreach (var roleCode in roleNames.Keys)
        {
            var role = await db.Queryable<SysRole>()
                .Where(x => x.TenantId == tenant.Id && x.RoleCode == roleCode)
                .FirstAsync();

            if (role is null)
            {
                continue;
            }

            var existing = await db.Queryable<SysRoleMenu>()
                .Where(x => x.TenantId == tenant.Id && x.RoleId == role.Id && x.IsDeleted == false)
                .Select(x => x.MenuCode)
                .ToListAsync();

            var owned = existing.ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var menuCode in MenuCatalog.DefaultsFor(roleCode))
            {
                if (owned.Contains(menuCode))
                {
                    continue;
                }

                await db.Insertable(new SysRoleMenu
                {
                    TenantId = tenant.Id,
                    RoleId = role.Id,
                    MenuCode = menuCode,
                    CreatedTime = now
                }).ExecuteCommandAsync();
            }
        }

        // 5. 唯一内置超级管理员账号：admin（默认密码 admin@123qwe，不允许改密码、不允许删除）
        var adminPassword = configuration.GetValue<string>("Seed:SuperAdminPassword");
        if (string.IsNullOrWhiteSpace(adminPassword))
        {
            adminPassword = AppConstants.AdminDefaultPassword;
        }

        await EnsureAdminUserAsync(db, tenant.Id, adminPassword);
    }

    private static async Task<SysUser> EnsureAdminUserAsync(
        ISqlSugarClient db,
        long tenantId,
        string password)
    {
        var now = DateTime.UtcNow;
        var user = await db.Queryable<SysUser>()
            .Where(x => x.TenantId == tenantId &&
                        (x.Mobile == AppConstants.AdminAccount || x.Nickname == AppConstants.AdminAccount) &&
                        x.IsDeleted == false)
            .OrderBy(x => x.Id)
            .FirstAsync();

        if (user is null)
        {
            user = new SysUser
            {
                TenantId = tenantId,
                Nickname = AppConstants.AdminAccount,
                Mobile = AppConstants.AdminAccount,
                UserType = (int)UserType.SuperAdmin,
                Status = (int)CommonStatus.Enabled,
                PasswordHash = PasswordHasher.Hash(password),
                CreatedTime = now
            };
            user.Id = await db.Insertable(user).ExecuteReturnBigIdentityAsync();
        }

        var role = await db.Queryable<SysRole>()
            .Where(x => x.TenantId == tenantId && x.RoleCode == AppConstants.Role.SuperAdmin)
            .FirstAsync();

        if (role is not null)
        {
            var bound = await db.Queryable<SysUserRole>()
                .AnyAsync(x => x.UserId == user.Id && x.RoleId == role.Id);

            if (!bound)
            {
                await db.Insertable(new SysUserRole
                {
                    TenantId = tenantId,
                    UserId = user.Id,
                    RoleId = role.Id,
                    CreatedTime = now
                }).ExecuteCommandAsync();
            }
        }

        return user;
    }
}
