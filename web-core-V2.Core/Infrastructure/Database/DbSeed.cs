using SqlSugar;
using web_core_V2.Core.Common.Security;
using web_core_V2.Core.Infrastructure.Support;
using web_core_V2.Core.Domain.Constants;
using web_core_V2.Core.Domain.Entities;
using web_core_V2.Core.Domain.Enums;

namespace web_core_V2.Core.Infrastructure.Database;

/// <summary>
/// 初始化种子数据：租户、角色、权限、超级管理员与演示老师/学生/课程
/// </summary>
public static class DbSeed
{
    public static async Task SeedAsync(ISqlSugarClient db, IConfiguration configuration)
    {
        var now = DateTime.UtcNow;

        // 1. 租户
        var tenant = await db.Queryable<SysTenant>()
            .Where(x => x.TenantCode == "DEMO")
            .FirstAsync();

        if (tenant is null)
        {
            tenant = new SysTenant
            {
                TenantId = AppConstants.DefaultTenantId,
                TenantCode = "DEMO",
                TenantName = "李老师工作室",
                ContactName = "李老师",
                ContactPhone = "13800000000",
                Status = (int)CommonStatus.Enabled,
                ExpireTime = DateTime.UtcNow.AddYears(5),
                CreatedTime = now
            };
            tenant.Id = await db.Insertable(tenant).ExecuteReturnBigIdentityAsync();
        }

        // 2. 权限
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

        // 3. 角色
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

            // 超级管理员拥有全部权限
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

        // 3.5 角色-菜单（「菜单分配给角色」的初始值）
        //     给每个角色写入 MenuCatalog 的默认可见菜单，使角色管理页有初始勾选值；
        //     幂等：该角色已有任何分配记录（含哨兵）就不再写入，避免覆盖管理员的调整。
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

        // 3.6 新增菜单补齐（按单个菜单码幂等）
        //     3.5 的粒度是「整个角色」：只要管理员动过一次菜单，该角色就再也不会被写。
        //     但 MenuCatalog 会随版本新增菜单码（例如 AI 对话 ai.chat），不补的后果是：
        //     老师的 SYS_ROLE_MENU 里没有新码 → 前端路由守卫直接把他挡回首页 → 菜单项永远不出现，
        //     而且日志里没有任何报错，排查成本极高。
        //     取舍：管理员手工取消勾选的菜单，会在下次启动时被补回。
        //     这比「升级后功能静默消失」更可接受 —— 真要关掉，应该从 MenuCatalog 的 DefaultRoles 里删。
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

        // 4. 超级管理员（优先读取环境变量/配置 Seed:SuperAdminPassword；非开发环境未配置则跳过创建，防止弱口令上线）
        var superAdminPassword = configuration.GetValue<string>("Seed:SuperAdminPassword");
        var isDevelopment = string.Equals(
            Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT"),
            "Development",
            StringComparison.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(superAdminPassword) && isDevelopment)
        {
            superAdminPassword = AppConstants.DefaultPassword;
        }

        if (!string.IsNullOrWhiteSpace(superAdminPassword))
        {
            await EnsureUserAsync(
                db,
                tenant.Id,
                "超级管理员",
                "13800000000",
                UserType.SuperAdmin,
                [AppConstants.Role.SuperAdmin],
                superAdminPassword);
        }

        // 5. 演示数据
        if (configuration.GetValue<bool>("Database:SeedDemoData"))
        {
            await SeedDemoAsync(db, tenant.Id, now);
        }
    }

    private static async Task<SysUser> EnsureUserAsync(
        ISqlSugarClient db,
        long tenantId,
        string nickname,
        string mobile,
        UserType userType,
        string[] roleCodes,
        string password)
    {
        var now = DateTime.UtcNow;
        var user = await db.Queryable<SysUser>()
            .Where(x => x.TenantId == tenantId && x.Mobile == mobile)
            .FirstAsync();

        if (user is null)
        {
            user = new SysUser
            {
                TenantId = tenantId,
                Nickname = nickname,
                Mobile = mobile,
                UserType = (int)userType,
                Status = (int)CommonStatus.Enabled,
                PasswordHash = PasswordHasher.Hash(password),
                CreatedTime = now
            };
            user.Id = await db.Insertable(user).ExecuteReturnBigIdentityAsync();
        }

        foreach (var roleCode in roleCodes)
        {
            var role = await db.Queryable<SysRole>()
                .Where(x => x.TenantId == tenantId && x.RoleCode == roleCode)
                .FirstAsync();

            if (role is null)
            {
                continue;
            }

            var bound = await db.Queryable<SysUserRole>()
                .AnyAsync(x => x.UserId == user.Id && x.RoleId == role.Id);

            if (bound)
            {
                continue;
            }

            await db.Insertable(new SysUserRole
            {
                TenantId = tenantId,
                UserId = user.Id,
                RoleId = role.Id,
                CreatedTime = now
            }).ExecuteCommandAsync();
        }

        return user;
    }

    private static async Task SeedDemoAsync(ISqlSugarClient db, long tenantId, DateTime now)
    {
        var teacherRoleExists = await db.Queryable<SysRole>()
            .AnyAsync(x => x.TenantId == tenantId && x.RoleCode == AppConstants.Role.Teacher);

        if (!teacherRoleExists)
        {
            return;
        }

        var teacherUser = await EnsureUserAsync(
            db, tenantId, "李老师", "13900000000", UserType.Teacher, [AppConstants.Role.Teacher],
            AppConstants.DefaultPassword);

        var teacher = await db.Queryable<Teacher>()
            .Where(x => x.TenantId == tenantId && x.UserId == teacherUser.Id)
            .FirstAsync();

        if (teacher is null)
        {
            teacher = new Teacher
            {
                TenantId = tenantId,
                UserId = teacherUser.Id,
                TeacherNo = "T000001",
                RealName = "李老师",
                Gender = 1,
                Mobile = teacherUser.Mobile,
                Introduction = "数学 / 英语课外辅导老师",
                DefaultDuration = 60,
                Status = (int)CommonStatus.Enabled,
                CreatedTime = now
            };
            teacher.Id = await db.Insertable(teacher).ExecuteReturnBigIdentityAsync();
        }

        var studentUser = await EnsureUserAsync(
            db, tenantId, "张三", "13700000000", UserType.Student, [AppConstants.Role.Student],
            AppConstants.DefaultPassword);

        var student = await db.Queryable<Student>()
            .Where(x => x.TenantId == tenantId && x.StudentNo == "S000001")
            .FirstAsync();

        if (student is null)
        {
            student = new Student
            {
                TenantId = tenantId,
                UserId = studentUser.Id,
                StudentNo = "S000001",
                RealName = "张三",
                Gender = 1,
                SchoolName = "实验小学",
                Grade = "六年级",
                LearningGoal = "期末数学提升 15 分",
                Status = (int)CommonStatus.Enabled,
                CreatedTime = now
            };
            student.Id = await db.Insertable(student).ExecuteReturnBigIdentityAsync();
        }

        // 演示家长：家长端是「独立登录体系」——用家长自己的账号登录，与学生的账号互不相通。
        // 家长在小程序里只读旁观（可看课程/作业/讲解/反馈），但不能代替学生签到。
        var parentUser = await EnsureUserAsync(
            db, tenantId, "王女士", "13600000000", UserType.Parent, [AppConstants.Role.Parent],
            AppConstants.DefaultPassword);

        var parent = await db.Queryable<Parent>()
            .Where(x => x.TenantId == tenantId && x.UserId == parentUser.Id)
            .FirstAsync();

        if (parent is null)
        {
            parent = new Parent
            {
                TenantId = tenantId,
                UserId = parentUser.Id,
                RealName = "王女士",
                Mobile = parentUser.Mobile,
                RelationDefault = "母亲",
                Remark = "演示家长账号",
                CreatedTime = now
            };
            parent.Id = await db.Insertable(parent).ExecuteReturnBigIdentityAsync();
        }

        var parentBound = await db.Queryable<ParentStudent>()
            .AnyAsync(x => x.ParentId == parent.Id && x.StudentId == student.Id);

        if (!parentBound)
        {
            await db.Insertable(new ParentStudent
            {
                TenantId = tenantId,
                ParentId = parent.Id,
                StudentId = student.Id,
                Relation = "母亲",
                IsDefault = true,
                Status = (int)CommonStatus.Enabled,
                CreatedTime = now
            }).ExecuteCommandAsync();
        }

        var course = await db.Queryable<Course>()
            .Where(x => x.TenantId == tenantId && x.CourseNo == "C000001")
            .FirstAsync();

        if (course is null)
        {
            course = new Course
            {
                TenantId = tenantId,
                TeacherId = teacher.Id,
                CourseNo = "C000001",
                CourseName = "初一数学同步提高",
                Subject = "数学",
                CourseType = 1,
                DurationMinutes = 60,
                Price = 200,
                Location = "教室A",
                Description = "同步学校进度 + 错题强化",
                Status = (int)CommonStatus.Enabled,
                CreatedTime = now
            };
            course.Id = await db.Insertable(course).ExecuteReturnBigIdentityAsync();
        }

        var relationExists = await db.Queryable<CourseStudent>()
            .AnyAsync(x => x.CourseId == course.Id && x.StudentId == student.Id);

        if (!relationExists)
        {
            await db.Insertable(new CourseStudent
            {
                TenantId = tenantId,
                CourseId = course.Id,
                StudentId = student.Id,
                StartDate = now.Date,
                Status = (int)CommonStatus.Enabled,
                CreatedTime = now
            }).ExecuteCommandAsync();
        }

        var accountExists = await db.Queryable<StudentCourseAccount>()
            .AnyAsync(x => x.CourseId == course.Id && x.StudentId == student.Id);

        if (!accountExists)
        {
            await db.Insertable(new StudentCourseAccount
            {
                TenantId = tenantId,
                StudentId = student.Id,
                CourseId = course.Id,
                TotalHours = 40,
                UsedHours = 0,
                FrozenHours = 0,
                RemainingHours = 40,
                Status = (int)CommonStatus.Enabled,
                CreatedTime = now
            }).ExecuteCommandAsync();
        }

        foreach (var name in new[] { "认真听讲", "计算失误多", "需要复习方程" })
        {
            var tagExists = await db.Queryable<StudyTag>()
                .AnyAsync(x => x.TenantId == tenantId && x.Name == name);

            if (tagExists)
            {
                continue;
            }

            await db.Insertable(new StudyTag
            {
                TenantId = tenantId,
                Name = name,
                Type = (int)StudyTagType.Performance,
                Status = (int)CommonStatus.Enabled,
                CreatedTime = now
            }).ExecuteCommandAsync();
        }

        // 6. 家长 / 学生端演示数据：课次名单、考勤、作业、消息、公告、家长确认单、请假、学习记录、排课规则。
        //    幂等：每类数据先按唯一键 / 计数判断，存在即跳过；只增不改，不触碰既有种子逻辑。
        await SeedDemoPresentationAsync(
            db, tenantId, now, teacher, student, parent, course, teacherUser, studentUser, parentUser);
    }

    /// <summary>演示数据标记：用于整批课次是否已生成的幂等判断</summary>
    private const string DemoScheduleRemark = "DEMO_PRESENTATION";

    /// <summary>
    /// 扩充演示数据（家长 / 学生端验收用）。全部基于既有实体类写入，时间统一 UTC。
    /// </summary>
    private static async Task SeedDemoPresentationAsync(
        ISqlSugarClient db,
        long tenantId,
        DateTime now,
        Teacher teacher,
        Student student,
        Parent parent,
        Course course,
        SysUser teacherUser,
        SysUser studentUser,
        SysUser parentUser)
    {
        // 「今天」以 UTC 计算，避免硬编码日期过期。
        var today = DateTime.UtcNow.Date;

        // ---- 6.1 课次（上周已完成 2 + 本周含今天 3 + 下周 1），每条都带张三名单 ----
        var schedulesSeeded = await db.Queryable<Schedule>()
            .AnyAsync(x => x.TenantId == tenantId && x.Remark == DemoScheduleRemark);

        if (!schedulesSeeded)
        {
            var plan = new (int OffsetDays, ScheduleStatus Status)[]
            {
                (-7, ScheduleStatus.Completed),
                (-5, ScheduleStatus.Completed),
                (0, ScheduleStatus.Scheduled),
                (1, ScheduleStatus.Scheduled),
                (2, ScheduleStatus.Scheduled),
                (7, ScheduleStatus.Scheduled)
            };

            var index = 1;
            foreach (var item in plan)
            {
                var start = today.AddDays(item.OffsetDays).AddHours(18);
                var schedule = new Schedule
                {
                    TenantId = tenantId,
                    TeacherId = teacher.Id,
                    CourseId = course.Id,
                    ScheduleNo = $"SCH-DEMO-{index:000}",
                    StartTime = start,
                    EndTime = start.AddMinutes(course.DurationMinutes),
                    Location = course.Location,
                    Status = (int)item.Status,
                    SourceType = (int)ScheduleSourceType.Manual,
                    Remark = DemoScheduleRemark,
                    CreatedTime = now
                };
                schedule.Id = await db.Insertable(schedule).ExecuteReturnBigIdentityAsync();

                await db.Insertable(new ScheduleStudent
                {
                    TenantId = tenantId,
                    ScheduleId = schedule.Id,
                    StudentId = student.Id,
                    Status = (int)ScheduleStudentStatus.Normal,
                    CreatedTime = now
                }).ExecuteCommandAsync();

                index++;
            }
        }

        // 今日课次考勤（Present）：按开始时间定位，天然幂等，重复启动不会重复插入。
        var todayStart = today.AddHours(18);
        var todaySchedule = await db.Queryable<Schedule>()
            .Where(x => x.TenantId == tenantId && x.TeacherId == teacher.Id &&
                        x.CourseId == course.Id && x.StartTime == todayStart && x.IsDeleted == false)
            .FirstAsync();

        if (todaySchedule is not null)
        {
            var attendanceExists = await db.Queryable<Attendance>()
                .AnyAsync(x => x.TenantId == tenantId &&
                               x.ScheduleId == todaySchedule.Id && x.StudentId == student.Id);

            if (!attendanceExists)
            {
                await db.Insertable(new Attendance
                {
                    TenantId = tenantId,
                    ScheduleId = todaySchedule.Id,
                    StudentId = student.Id,
                    Status = (int)AttendanceStatus.Present,
                    SignInTime = todayStart.AddMinutes(-5),
                    SignOutTime = todayStart.AddMinutes(55),
                    SignInType = (int)SignInType.Manual,
                    OperatorId = teacherUser.Id,
                    CreatedTime = now
                }).ExecuteCommandAsync();
            }
        }

        // ---- 6.2 作业 3 条：待完成 / 已提交 / 已批改 ----
        var homeworkPendingId = await EnsureHomeworkAsync(
            db, tenantId, now, teacher.Id, course.Id, student.Id,
            "一元二次方程练习", "完成课本 P45 第 1-6 题，写出完整解题过程。",
            HomeworkStudentStatus.Pending, score: null, comment: null);

        await EnsureHomeworkAsync(
            db, tenantId, now, teacher.Id, course.Id, student.Id,
            "分数应用题专项", "完成练习册第 12 页全部应用题。",
            HomeworkStudentStatus.Submitted, score: null, comment: null);

        await EnsureHomeworkAsync(
            db, tenantId, now, teacher.Id, course.Id, student.Id,
            "几何证明作业", "完成三角形全等证明 5 题。",
            HomeworkStudentStatus.Reviewed, score: 92m, comment: "思路清晰，证明过程规范，继续保持！");

        // ---- 6.3 消息：覆盖 系统 / 调课 / 作业 / 学习 / 公告 五类（张三为主，含未读） ----
        var demoMessages = new (MessageType Type, string Title, string Content, bool IsRead)[]
        {
            (MessageType.System, "欢迎使用教师教学管理系统", "演示账号已就绪，可体验排课、作业与学习记录。", false),
            (MessageType.ScheduleChange, "课程时间调整通知", "本周的一节数学课时间有调整，请注意查收课程表。", false),
            (MessageType.Homework, "新作业提醒", "老师布置了新作业《一元二次方程练习》，请及时完成。", true),
            (MessageType.Study, "学习记录已更新", "老师更新了你的课堂表现与学习计划，点击查看。", true),
            (MessageType.Notice, "本月家长会通知", "本周六 10:00 召开线上家长会，请准时参加。", false)
        };

        foreach (var m in demoMessages)
        {
            await EnsureMessageAsync(db, tenantId, now, studentUser.Id, m.Type, m.Title, m.Content, m.IsRead);
        }

        // 老师 / 家长各补几条，保证两端消息中心与未读数非空。
        await EnsureMessageAsync(db, tenantId, now, teacherUser.Id,
            MessageType.Homework, "学生提交了作业", "张三提交了《分数应用题专项》，待批改。", false);
        await EnsureMessageAsync(db, tenantId, now, teacherUser.Id,
            MessageType.System, "今日课程提醒", "今天有 1 节课，记得提前准备教学材料。", false);

        await EnsureMessageAsync(db, tenantId, now, parentUser.Id,
            MessageType.Homework, "孩子有新作业", "张三有一项新作业待完成，请督促完成。", false);
        await EnsureMessageAsync(db, tenantId, now, parentUser.Id,
            MessageType.Notice, "本月家长会通知", "本周六 10:00 召开线上家长会，请准时参加。", false);

        // ---- 6.4 公告 2 条（均已发布，1 条置顶，投放学生 + 家长） ----
        var topNoticeId = await EnsureNoticeAsync(
            db, tenantId, now, teacherUser.Id, teacher.RealName,
            "本月家长会通知",
            "<p>各位家长好：</p><p>本周六 <strong>10:00</strong> 召开线上家长会，届时将通报近期学习情况与期末复习安排。</p>",
            "本周六 10:00 召开线上家长会，通报近期学习情况与期末复习安排。",
            isTop: true);

        var normalNoticeId = await EnsureNoticeAsync(
            db, tenantId, now, teacherUser.Id, teacher.RealName,
            "期末复习计划已发布",
            "<p>期末复习计划已发布，请同学们按计划完成每日练习，家长可协助监督。</p>",
            "期末复习计划已发布，请按计划完成每日练习。",
            isTop: false);

        // 老师端公告（不带这条的话，老师登录后「通知公告」页是空的）
        await EnsureNoticeAsync(
            db, tenantId, now, teacherUser.Id, teacher.RealName,
            "本周教研与排课提醒",
            "<p>本周教研会定于周三 <strong>15:00</strong>，请各位老师提前提交本周课次备注与学员反馈。</p>",
            "本周教研会周三 15:00，请提前提交课次备注与学员反馈。",
            isTop: false,
            targetRoles: $"{AppConstants.Role.Teacher},{AppConstants.Role.TenantAdmin}");

        // 公告扇出站内信（幂等：按用户 + 标题去重）
        await EnsureMessageAsync(db, tenantId, now, studentUser.Id, MessageType.Notice,
            "本月家长会通知", "本周六 10:00 召开线上家长会，请准时参加。", false, RelatedType.Notice, topNoticeId);
        await EnsureMessageAsync(db, tenantId, now, parentUser.Id, MessageType.Notice,
            "本月家长会通知", "本周六 10:00 召开线上家长会，请准时参加。", false, RelatedType.Notice, topNoticeId);
        await EnsureMessageAsync(db, tenantId, now, studentUser.Id, MessageType.Notice,
            "期末复习计划已发布", "期末复习计划已发布，请按计划完成每日练习。", true, RelatedType.Notice, normalNoticeId);
        await EnsureMessageAsync(db, tenantId, now, parentUser.Id, MessageType.Notice,
            "期末复习计划已发布", "期末复习计划已发布，请按计划完成每日练习。", true, RelatedType.Notice, normalNoticeId);

        // ---- 6.5 家长确认单 1 条（待父母确认的作业完成申请） ----
        var confirmExists = await db.Queryable<ParentConfirmation>()
            .AnyAsync(x => x.TenantId == tenantId && x.StudentId == student.Id &&
                           x.BizType == (int)ParentConfirmBizType.HomeworkComplete &&
                           x.BizId == homeworkPendingId &&
                           x.Status == (int)ParentConfirmStatus.Pending && x.IsDeleted == false);

        if (!confirmExists)
        {
            await db.Insertable(new ParentConfirmation
            {
                TenantId = tenantId,
                StudentId = student.Id,
                ApplicantId = studentUser.Id,
                BizType = (int)ParentConfirmBizType.HomeworkComplete,
                BizId = homeworkPendingId,
                Summary = $"{student.RealName} 申请确认完成《一元二次方程练习》",
                Payload = "作业已线下完成，请家长确认。",
                Status = (int)ParentConfirmStatus.Pending,
                CreatedTime = now
            }).ExecuteCommandAsync();
        }

        // ---- 6.6 请假记录 1 条（家长为王三代提，关联明天课次，待审批） ----
        var tomorrowStart = today.AddDays(1).AddHours(18);
        var tomorrowSchedule = await db.Queryable<Schedule>()
            .Where(x => x.TenantId == tenantId && x.TeacherId == teacher.Id &&
                        x.CourseId == course.Id && x.StartTime == tomorrowStart && x.IsDeleted == false)
            .FirstAsync();

        if (tomorrowSchedule is not null)
        {
            var leaveExists = await db.Queryable<LeaveRequest>()
                .AnyAsync(x => x.TenantId == tenantId && x.ScheduleId == tomorrowSchedule.Id &&
                               x.StudentId == student.Id &&
                               x.Status == (int)LeaveRequestStatus.Pending && x.IsDeleted == false);

            if (!leaveExists)
            {
                await db.Insertable(new LeaveRequest
                {
                    TenantId = tenantId,
                    ScheduleId = tomorrowSchedule.Id,
                    StudentId = student.Id,
                    ApplicantId = parentUser.Id,
                    Reason = "孩子身体不适，申请请假一次。",
                    Status = (int)LeaveRequestStatus.Pending,
                    CreatedTime = now
                }).ExecuteCommandAsync();
            }
        }

        // ---- 6.7 学习记录标签 + 学习记录 2 条 ----
        var tagPerformanceId = await EnsureStudyTagAsync(db, tenantId, now, "课堂表现积极", StudyTagType.Performance);
        var tagWeaknessId = await EnsureStudyTagAsync(db, tenantId, now, "计算易错", StudyTagType.Weakness);
        var tagPlanId = await EnsureStudyTagAsync(db, tenantId, now, "加强专项练习", StudyTagType.Plan);

        var completedScheduleId = await db.Queryable<Schedule>()
            .Where(x => x.TenantId == tenantId && x.TeacherId == teacher.Id &&
                        x.CourseId == course.Id && x.Status == (int)ScheduleStatus.Completed &&
                        x.Remark == DemoScheduleRemark && x.IsDeleted == false)
            .OrderBy(x => x.StartTime)
            .Select(x => x.Id)
            .FirstAsync();

        var recordSeeded = await db.Queryable<StudyRecord>()
            .AnyAsync(x => x.TenantId == tenantId && x.StudentId == student.Id && x.IsDeleted == false);

        if (!recordSeeded)
        {
            var record1 = new StudyRecord
            {
                TenantId = tenantId,
                StudentId = student.Id,
                TeacherId = teacher.Id,
                ScheduleId = completedScheduleId > 0 ? completedScheduleId : null,
                Summary = "本节课讲解一元二次方程的解法，重点训练配方法与因式分解。",
                Performance = "课堂专注，能独立完成基础题。",
                Weakness = "因式分解速度偏慢，容易在系数拆分上出错。",
                NextPlan = "针对因式分解做 10 道专项练习，巩固拆分技巧。",
                Rating = 5,
                CreatedTime = now
            };
            record1.Id = await db.Insertable(record1).ExecuteReturnBigIdentityAsync();

            var record2 = new StudyRecord
            {
                TenantId = tenantId,
                StudentId = student.Id,
                TeacherId = teacher.Id,
                ScheduleId = completedScheduleId > 0 ? completedScheduleId : null,
                Summary = "复习分数应用题，梳理「单位 1」的判定思路。",
                Performance = "计算准确率明显提升。",
                Weakness = "审题容易漏掉隐藏条件。",
                NextPlan = "练习带多余条件的应用题，训练筛选关键信息。",
                Rating = 4,
                CreatedTime = now.AddMinutes(-1)
            };
            record2.Id = await db.Insertable(record2).ExecuteReturnBigIdentityAsync();

            await db.Insertable(new[]
            {
                new StudyRecordTag { TenantId = tenantId, StudyRecordId = record1.Id, TagId = tagPerformanceId, CreatedTime = now },
                new StudyRecordTag { TenantId = tenantId, StudyRecordId = record1.Id, TagId = tagWeaknessId, CreatedTime = now },
                new StudyRecordTag { TenantId = tenantId, StudyRecordId = record1.Id, TagId = tagPlanId, CreatedTime = now },
                new StudyRecordTag { TenantId = tenantId, StudyRecordId = record2.Id, TagId = tagWeaknessId, CreatedTime = now },
                new StudyRecordTag { TenantId = tenantId, StudyRecordId = record2.Id, TagId = tagPlanId, CreatedTime = now }
            }).ExecuteCommandAsync();
        }

        // ---- 6.8 排课规则 1 条（每周二，日期覆盖本月） ----
        var ruleExists = await db.Queryable<ScheduleRule>()
            .AnyAsync(x => x.TenantId == tenantId && x.TeacherId == teacher.Id &&
                           x.CourseId == course.Id && x.IsDeleted == false);

        if (!ruleExists)
        {
            var monthStart = new DateTime(today.Year, today.Month, 1, 0, 0, 0, DateTimeKind.Utc);
            await db.Insertable(new ScheduleRule
            {
                TenantId = tenantId,
                TeacherId = teacher.Id,
                CourseId = course.Id,
                StartDate = monthStart,
                EndDate = monthStart.AddMonths(1).AddDays(-1),
                // 真实列名是 WeekdaysJson；[2] 表示每周二。
                WeekdaysJson = "[2]",
                StartTime = "18:00",
                EndTime = "19:00",
                Location = course.Location,
                RepeatType = (int)RepeatType.Weekly,
                Status = (int)CommonStatus.Enabled,
                Remark = "演示排课规则",
                CreatedTime = now
            }).ExecuteCommandAsync();
        }
    }

    /// <summary>幂等地写入一条作业（含学生关系、提交、批改反馈）</summary>
    private static async Task<long> EnsureHomeworkAsync(
        ISqlSugarClient db,
        long tenantId,
        DateTime now,
        long teacherId,
        long courseId,
        long studentId,
        string title,
        string content,
        HomeworkStudentStatus status,
        decimal? score,
        string? comment)
    {
        var homework = await db.Queryable<Homework>()
            .Where(x => x.TenantId == tenantId && x.CourseId == courseId && x.Title == title && x.IsDeleted == false)
            .FirstAsync();

        if (homework is null)
        {
            homework = new Homework
            {
                TenantId = tenantId,
                TeacherId = teacherId,
                CourseId = courseId,
                Title = title,
                Content = content,
                Deadline = now.AddDays(7),
                ScoreEnabled = true,
                MaxScore = 100,
                Status = (int)HomeworkStatus.Published,
                CreatedTime = now
            };
            homework.Id = await db.Insertable(homework).ExecuteReturnBigIdentityAsync();
        }

        var homeworkStudent = await db.Queryable<HomeworkStudent>()
            .Where(x => x.TenantId == tenantId && x.HomeworkId == homework.Id &&
                        x.StudentId == studentId && x.IsDeleted == false)
            .FirstAsync();

        if (homeworkStudent is null)
        {
            homeworkStudent = new HomeworkStudent
            {
                TenantId = tenantId,
                HomeworkId = homework.Id,
                StudentId = studentId,
                Status = (int)status,
                Deadline = homework.Deadline,
                CreatedTime = now
            };
            homeworkStudent.Id = await db.Insertable(homeworkStudent).ExecuteReturnBigIdentityAsync();
        }

        if (status == HomeworkStudentStatus.Pending)
        {
            return homework.Id;
        }

        var submission = await db.Queryable<Submission>()
            .Where(x => x.TenantId == tenantId && x.HomeworkStudentId == homeworkStudent.Id && x.IsDeleted == false)
            .FirstAsync();

        if (submission is null)
        {
            var reviewed = status == HomeworkStudentStatus.Reviewed;
            submission = new Submission
            {
                TenantId = tenantId,
                HomeworkStudentId = homeworkStudent.Id,
                SubmitTime = now.AddDays(-1),
                Content = reviewed ? "已完成，附完整解题过程。" : "已完成并提交。",
                Status = reviewed ? (int)SubmissionStatus.Reviewed : (int)SubmissionStatus.Submitted,
                Score = score,
                IsLate = false,
                CreatedTime = now
            };
            submission.Id = await db.Insertable(submission).ExecuteReturnBigIdentityAsync();
        }

        if (status == HomeworkStudentStatus.Reviewed)
        {
            var feedbackExists = await db.Queryable<HomeworkFeedback>()
                .AnyAsync(x => x.TenantId == tenantId && x.SubmissionId == submission.Id && x.IsDeleted == false);

            if (!feedbackExists)
            {
                await db.Insertable(new HomeworkFeedback
                {
                    TenantId = tenantId,
                    SubmissionId = submission.Id,
                    TeacherId = teacherId,
                    Score = score,
                    Comment = comment,
                    ReviewStatus = (int)ReviewStatus.Reviewed,
                    CreatedTime = now
                }).ExecuteCommandAsync();
            }
        }

        return homework.Id;
    }

    /// <summary>幂等地写入一条站内消息（按用户 + 标题去重）</summary>
    private static async Task EnsureMessageAsync(
        ISqlSugarClient db,
        long tenantId,
        DateTime now,
        long userId,
        MessageType type,
        string title,
        string content,
        bool isRead,
        RelatedType relatedType = RelatedType.None,
        long? relatedId = null)
    {
        var exists = await db.Queryable<Message>()
            .AnyAsync(x => x.TenantId == tenantId && x.UserId == userId &&
                           x.Title == title && x.IsDeleted == false);

        if (exists)
        {
            return;
        }

        await db.Insertable(new Message
        {
            TenantId = tenantId,
            UserId = userId,
            Type = (int)type,
            Title = title,
            Content = content,
            RelatedType = (int)relatedType,
            RelatedId = relatedId,
            IsRead = isRead,
            ReadTime = isRead ? now : null,
            CreatedTime = now
        }).ExecuteCommandAsync();
    }

    /// <summary>幂等地写入一条已发布公告（按标题去重）</summary>
    private static async Task<long> EnsureNoticeAsync(
        ISqlSugarClient db,
        long tenantId,
        DateTime now,
        long publisherUserId,
        string publisherName,
        string title,
        string html,
        string summary,
        bool isTop,
        string? targetRoles = null)
    {
        var notice = await db.Queryable<Notice>()
            .Where(x => x.TenantId == tenantId && x.Title == title && x.IsDeleted == false)
            .FirstAsync();

        if (notice is not null)
        {
            return notice.Id;
        }

        notice = new Notice
        {
            TenantId = tenantId,
            Title = title,
            Content = html,
            Summary = summary,
            // 默认投放学生 + 家长；老师端公告需要单独指定（否则老师列表为空）
            TargetRoles = targetRoles ?? $"{AppConstants.Role.Student},{AppConstants.Role.Parent}",
            PublisherId = publisherUserId,
            PublisherName = publisherName,
            PublisherRole = AppConstants.Role.Teacher,
            IsTop = isTop,
            PublishTime = now,
            Status = (int)NoticeStatus.Published,
            ReceiverCount = 0,
            CreatedTime = now
        };
        notice.Id = await db.Insertable(notice).ExecuteReturnBigIdentityAsync();
        return notice.Id;
    }

    /// <summary>幂等地写入一个学习标签（按名称去重）</summary>
    private static async Task<long> EnsureStudyTagAsync(
        ISqlSugarClient db,
        long tenantId,
        DateTime now,
        string name,
        StudyTagType type)
    {
        var tag = await db.Queryable<StudyTag>()
            .Where(x => x.TenantId == tenantId && x.Name == name && x.IsDeleted == false)
            .FirstAsync();

        if (tag is not null)
        {
            return tag.Id;
        }

        tag = new StudyTag
        {
            TenantId = tenantId,
            Name = name,
            Type = (int)type,
            Status = (int)CommonStatus.Enabled,
            CreatedTime = now
        };
        tag.Id = await db.Insertable(tag).ExecuteReturnBigIdentityAsync();
        return tag.Id;
    }
}
