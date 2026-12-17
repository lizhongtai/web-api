using Npgsql;
using SqlSugar;
using web_core_V2.Core.Common.Logging;
using web_core_V2.Core.Domain.Entities;

namespace web_core_V2.Core.Infrastructure.Database;

/// <summary>
/// PostgreSQL CodeFirst 自动建库 + 建表 + 幂等补列 + 索引初始化（支持软删除部分唯一索引）
/// </summary>
public static class DbInitializer
{
    /// <summary>
    /// 检查目标 PostgreSQL 数据库是否存在，不存在则连接 postgres 系统库自动创建
    /// </summary>
    public static void EnsureDatabaseCreated(string connectionString)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        var databaseName = builder.Database;

        if (string.IsNullOrWhiteSpace(databaseName))
        {
            throw new InvalidOperationException("连接串未指定数据库名（Database）");
        }

        builder.Database = "postgres";

        using var conn = new NpgsqlConnection(builder.ConnectionString);
        conn.Open();

        using var checkCmd = new NpgsqlCommand("SELECT COUNT(1) FROM pg_database WHERE datname = @name", conn);
        checkCmd.Parameters.AddWithValue("name", databaseName);
        var exists = Convert.ToInt64(checkCmd.ExecuteScalar() ?? 0);

        if (exists == 0)
        {
            var safeName = databaseName.Replace("\"", "\"\"");
            using var createCmd = new NpgsqlCommand($"CREATE DATABASE \"{safeName}\"", conn);
            createCmd.ExecuteNonQuery();
            JobConsole.Write("DB", $"已自动创建 PostgreSQL 数据库：{databaseName}");
        }
    }

    private static readonly Type[] EntityTypes =
    [
        typeof(SysTenant), typeof(SysUser), typeof(SysRole), typeof(SysPermission),
        typeof(SysUserRole), typeof(SysRolePermission), typeof(SysRoleMenu),
        typeof(OperationLog), typeof(SysConfig),

        typeof(Teacher), typeof(Student), typeof(Parent), typeof(ParentStudent),
        typeof(ParentConfirmation),

        typeof(Course), typeof(CourseStudent), typeof(CourseTeacher),

        typeof(ScheduleRule), typeof(Schedule), typeof(ScheduleStudent),
        typeof(ScheduleChangeLog), typeof(LeaveRequest), typeof(MakeupRecord), typeof(ScheduleLocation),

        typeof(Attendance), typeof(AttendanceLog), typeof(AttendanceQrCode),

        typeof(Homework), typeof(HomeworkFile), typeof(HomeworkStudent), typeof(Submission), typeof(SubmissionFile),
        typeof(HomeworkFeedback), typeof(KnowledgeTag), typeof(SubmissionTag),

        typeof(StudyRecord), typeof(StudyTag), typeof(StudyRecordTag), typeof(StudentPointRecord),
        typeof(WrongQuestion), typeof(WrongQuestionTag),

        typeof(Message), typeof(Notice), typeof(MessageRead), typeof(NotificationSubscription),
        typeof(NotificationTask), typeof(MessageDevice),

        typeof(FileResource), typeof(StudentCourseAccount), typeof(CourseTransaction),

        // V2.2：学习报告 + 事件发件箱 + 导出任务
        typeof(Report), typeof(ReportMetric), typeof(ReportKnowledge), typeof(ReportComment),
        typeof(StudentDailySnapshot), typeof(EventOutbox), typeof(ExportTask),

        // AI 小助手：会话落库 + 用量流水
        typeof(AiConversation), typeof(AiMessage), typeof(AiUsageLog),

        // 2026 圣诞许愿树与贺卡分享
        typeof(XmasUser), typeof(XmasCard)
    ];

    public static void InitializeCodeFirst(ISqlSugarClient db)
    {
        EnsureAddedColumns(db);
        db.CodeFirst.SetStringDefaultLength(500).InitTables(EntityTypes);
        InitializeIndexes(db);
    }

    private static void EnsureAddedColumns(ISqlSugarClient db)
    {
        TryAddColumn(db, "AI_USAGE_LOG", "CachedTokens", "INTEGER NOT NULL DEFAULT 0");
        TryAddColumn(db, "AI_USAGE_LOG", "Route", "VARCHAR(16) NULL");
    }

    private static void TryAddColumn(ISqlSugarClient db, string table, string column, string definition)
    {
        try
        {
            var tableExists = db.Ado.GetInt(
                "SELECT COUNT(1) FROM information_schema.tables WHERE table_schema = 'public' AND table_name = @t",
                new SugarParameter("t", table)) > 0;

            if (!tableExists)
            {
                return;
            }

            var colExists = db.Ado.GetInt(
                "SELECT COUNT(1) FROM information_schema.columns WHERE table_schema = 'public' AND table_name = @t AND column_name = @c",
                new SugarParameter("t", table),
                new SugarParameter("c", column)) > 0;

            if (colExists)
            {
                return;
            }

            db.Ado.ExecuteCommand($"ALTER TABLE \"{table}\" ADD COLUMN \"{column}\" {definition}");
            JobConsole.Write("DB", $"已补列 {table}.{column}");
        }
        catch (Exception ex)
        {
            JobConsole.Write("DB", $"补列 {table}.{column} 失败（下次启动重试）：{ex.Message}");
        }
    }

    /// <summary>
    /// 关键索引初始化：
    /// 1) 业务唯一索引统一升级为 PostgreSQL 部分唯一索引（WHERE "IsDeleted" = false），兼容软删除重建；
    /// 2) 补齐登录/亲子/选课等高频复合索引。
    /// </summary>
    private static void InitializeIndexes(ISqlSugarClient db)
    {
        string[] indexSqls =
        [
            """CREATE INDEX IF NOT EXISTS "IX_Schedule_Teacher_Start_End" ON "SCH_SCHEDULE" ("TenantId", "TeacherId", "StartTime", "EndTime", "Status");""",
            """CREATE INDEX IF NOT EXISTS "IX_Schedule_Student_Start" ON "SCH_SCHEDULE_STUDENT" ("TenantId", "StudentId", "ScheduleId");""",
            """CREATE INDEX IF NOT EXISTS "IX_HomeworkStudent_Student_Status" ON "HW_HOMEWORK_STUDENT" ("TenantId", "StudentId", "Status", "Deadline");""",
            """CREATE INDEX IF NOT EXISTS "IX_Message_User_Read" ON "MSG_MESSAGE" ("TenantId", "UserId", "IsRead", "CreatedTime" DESC);""",
            """CREATE INDEX IF NOT EXISTS "IX_NotificationTask_Due" ON "MSG_NOTIFICATION_TASK" ("Status", "SendAt");""",
            """CREATE INDEX IF NOT EXISTS "IX_StudentPoint_Tenant_Student" ON "STD_STUDENT_POINT" ("TenantId", "StudentId", "CreatedTime" DESC);""",

            // 软删除兼容的部分唯一索引（Partial Unique Indexes）
            """CREATE UNIQUE INDEX IF NOT EXISTS "UX_ScheduleStudent_Schedule_Student_Active" ON "SCH_SCHEDULE_STUDENT" ("TenantId", "ScheduleId", "StudentId") WHERE "IsDeleted" = false;""",
            """CREATE UNIQUE INDEX IF NOT EXISTS "UX_Attendance_Schedule_Student_Active" ON "ATT_ATTENDANCE" ("TenantId", "ScheduleId", "StudentId") WHERE "IsDeleted" = false;""",
            """CREATE UNIQUE INDEX IF NOT EXISTS "UX_QrCode_Tenant_Token_Active" ON "ATT_QRCODE" ("TenantId", "Token") WHERE "IsDeleted" = false;""",
            """CREATE UNIQUE INDEX IF NOT EXISTS "UX_Snapshot_Tenant_Student_Date_Active" ON "RPT_STUDENT_DAILY_SNAPSHOT" ("TenantId", "StudentId", "Date") WHERE "IsDeleted" = false;""",
            """CREATE UNIQUE INDEX IF NOT EXISTS "UX_RoleMenu_Role_Menu_Active" ON "SYS_ROLE_MENU" ("TenantId", "RoleId", "MenuCode") WHERE "IsDeleted" = false;""",
            """CREATE UNIQUE INDEX IF NOT EXISTS "UX_AiConversation_Tenant_Key_Active" ON "AI_CONVERSATION" ("TenantId", "ConversationKey") WHERE "IsDeleted" = false;""",

            """CREATE INDEX IF NOT EXISTS "IX_QrCode_Schedule_Status" ON "ATT_QRCODE" ("ScheduleId", "Status");""",
            """CREATE INDEX IF NOT EXISTS "IX_Outbox_Status_Created" ON "SYS_EVENT_OUTBOX" ("Status", "CreatedTime");""",
            """CREATE UNIQUE INDEX IF NOT EXISTS "UX_Outbox_EventId" ON "SYS_EVENT_OUTBOX" ("EventId");""",
            """CREATE INDEX IF NOT EXISTS "IX_Notice_Tenant_Status_Publish" ON "MSG_NOTICE" ("TenantId", "Status", "IsTop" DESC, "PublishTime" DESC);""",
            """CREATE INDEX IF NOT EXISTS "IX_AiMessage_Key_Seq" ON "AI_MESSAGE" ("TenantId", "ConversationKey", "Seq");""",
            """CREATE INDEX IF NOT EXISTS "IX_AiConversation_Expire" ON "AI_CONVERSATION" ("TenantId", "ExpireTime");""",
            """CREATE INDEX IF NOT EXISTS "IX_AiUsage_Tenant_Created" ON "AI_USAGE_LOG" ("TenantId", "CreatedTime" DESC);""",
            """CREATE INDEX IF NOT EXISTS "IX_AiUsage_TenantUser_Created" ON "AI_USAGE_LOG" ("TenantId", "UserId", "CreatedTime" DESC);""",

            // 新增高频业务复合索引
            """CREATE INDEX IF NOT EXISTS "IX_SysUser_Tenant_Mobile" ON "SYS_USER" ("TenantId", "Mobile") WHERE "IsDeleted" = false;""",
            """CREATE INDEX IF NOT EXISTS "IX_SysUser_Tenant_OpenId" ON "SYS_USER" ("TenantId", "OpenId") WHERE "IsDeleted" = false;""",
            """CREATE INDEX IF NOT EXISTS "IX_ParentStudent_Tenant_Parent_Student" ON "BIZ_PARENT_STUDENT" ("TenantId", "ParentId", "StudentId") WHERE "IsDeleted" = false;""",
            """CREATE INDEX IF NOT EXISTS "IX_ParentStudent_Tenant_Student" ON "BIZ_PARENT_STUDENT" ("TenantId", "StudentId") WHERE "IsDeleted" = false;""",
            """CREATE INDEX IF NOT EXISTS "IX_CourseStudent_Tenant_Course_Student" ON "CRS_COURSE_STUDENT" ("TenantId", "CourseId", "StudentId") WHERE "IsDeleted" = false;""",
            """CREATE INDEX IF NOT EXISTS "IX_CourseStudent_Tenant_Student" ON "CRS_COURSE_STUDENT" ("TenantId", "StudentId") WHERE "IsDeleted" = false;""",

            // 2026 圣诞许愿树与贺卡分享索引
            """CREATE UNIQUE INDEX IF NOT EXISTS "UX_XmasUser_Email_Active" ON "XMAS_USER" ("Email") WHERE "IsDeleted" = false;""",
            """CREATE UNIQUE INDEX IF NOT EXISTS "UX_XmasCard_Code_Active" ON "XMAS_CARD" ("Code") WHERE "IsDeleted" = false;""",
            """CREATE INDEX IF NOT EXISTS "IX_XmasCard_SenderUserId" ON "XMAS_CARD" ("SenderUserId", "CreatedTime" DESC) WHERE "IsDeleted" = false;"""
        ];

        foreach (var sql in indexSqls)
        {
            ExecuteIgnore(db, sql);
        }
    }

    private static void ExecuteIgnore(ISqlSugarClient db, string sql)
    {
        try
        {
            db.Ado.ExecuteCommand(sql);
        }
        catch (Exception ex)
        {
            JobConsole.Write("DbInitializer", $"索引脚本执行跳过：{ex.Message}");
        }
    }
}
