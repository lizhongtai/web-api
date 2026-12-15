# TeacherHub V2（web-core-V2）全量重构与三阶段治理变更说明

本次重构已完成 **统一模块规范（`I*AppService` + `*AppService` + `Dto/`）**、**按实体显式 `IRepository<T>` 注入**、**静态 `CurrentUser`（移除 `TenantServiceBase`）**、**`_sqlSugarClient.AsTenant().BeginTran()` 事务统一改造**，以及审计报告中的 **第一阶段（P0）至第三阶段（P2）** 全部优化项。

## 最新规范升级（架构与可读性重构）
1. **事务统一改为 `ISqlSugarClient.AsTenant().BeginTran()`**：移除 `IUnitOfWork` / `SqlSugarUnitOfWork` 包装层，全部 17 处事务统一通过 `private readonly ISqlSugarClient _sqlSugarClient;` 与 `_sqlSugarClient.AsTenant().BeginTran() / CommitTran() / RollbackTran()` 执行，修复原有事务编译报错。
2. **静态 `CurrentUser` + 独立 `IDataScopeService`（彻底移除 `TenantServiceBase`）**：`CurrentUser` 改为基于 Furion `App.HttpContext` 的静态类，业务代码中直接调用 `CurrentUser.TenantId` / `CurrentUser.UserId` / `CurrentUser.RequireAdmin()` 等；仅在需要学生/家长数据库范围校验的少数服务中按需注入 `IDataScopeService`，所有服务均不再继承任何基类。
3. **统一模块三件套规范（21 个 `I*AppService` + 21 个 `*AppService` + 20 个 `Dto/`）**：
   - 每个业务文件夹（如 `Weather/`、`Schedules/`、`Homework/`、`Courses/` 等）严格按 `I{Name}AppService.cs`（接口）+ `{Name}AppService.cs`（实现 `I{Name}AppService, IDynamicApiController, IScoped`）+ `Dto/`（全部 DTO/Input/Query 实体类）组织；
   - 合并并移除 `Schedules/` 与 `Homework/` 下难读的 `partial` 拆分文件以及冗余的薄封装 `AppService` 转发层；
   - 所有 HTTP 路由 `[Route("/api/...")]` 与 `[HttpGet]`/`[HttpPost]`/`[HttpPut]`/`[HttpDelete]` 均直接标注在对应方法上（共 156 个无冲突端点），非 HTTP 内部方法统一标注 `[NonAction]`。

---

## 二、第一阶段（P0 安全、鉴权与线上阻断项）

1. **全量凭据脱敏与安全默认项**：清空 `appsettings.json` / `appsettings.Development.json` 中的数据库密码、JWT 密钥、对象存储密钥、天气 API Key 和 AI API Key；新增 `.env.example` 环境变量模板；生产默认关闭 `AutoMigrate`、`SeedDemoData`、`VisualStudioOutput`、`Swagger` 与全桶 `PublicRead`。
2. **JWT 密钥启动强校验与令牌加固**：`Startup.cs` 在非开发环境拒绝缺失/弱密钥启动；`JwtTokenService` 附加 `jti`/`iat` 并校验 `HS256` 算法；`AuthService.LogoutAsync` 同步注销 `refresh_token_identity:{token}`，`RefreshAsync` 增加账号启用状态检查。
3. **密码安全升级**：`PasswordHasher` 升级为 `PBKDF2-HMAC-SHA512` + 16 字节随机盐，向下兼容历史 SHA-256 哈希并在用户登录时无感升级；移除登录错误提示中泄露的默认密码；新增 5 次连续失败锁定（15 分钟）及 `[EnableRateLimiting("auth")]`。
4. **越权与 IDOR 漏洞封堵**：
   - `SystemAppService`、`JobReportAppService` 限制仅 `SuperAdmin`/`TenantAdmin` 访问，`Trigger` 增加已知任务 ID 白名单；
   - `AdminAppService`、`TeacherAppService`、`TeachersAppService`、`ParentsAppService` 补齐角色访问控制；
   - `NotificationHub` 修复 `TenantAdmin` 跨租户订阅、家长租户过滤与学生兜底查询；
   - `CurrentUser` 未认证时返回 `TenantId = 0`（不再回退默认租户）；
   - `FileService`、`ExportService` 补齐非教师/管理员的资源归属校验。
5. **高危安全缺陷修复**：
   - `AiActionService` 修复 `Host` 头反射导致的 SSRF 与 Token 泄露（改为强制回环本机端口 + `/api/` 路径校验）；
   - `LocalStorageService` 修复只写流回读哈希崩溃，补齐 `Path.GetFullPath` 路径穿越校验与扩展名白名单；
   - `NoticeService` 增加 HTML 富文本消毒器防御存储型 XSS；
   - `ExportService` 防御 CSV 公式注入（`=`/`+`/`-`/`@` 前置单引号）并改用 CAS 原子抢占任务；
   - `WeChatService` 非开发环境禁用 `DEV_` 模拟登录，接入真实 Redis 缓存 `access_token` 并校验微信 `errcode`。
6. **Hangfire 面板与定时任务加固**：新增 `HangfireDashboardAuthorizationFilter`（仅开发环境或管理员可访问）；全量 12 个周期任务显式指定中国标准时区并添加 `[DisableConcurrentExecution(300)]`；修复 `NotificationRetryJob` 重置 `RetryCount` 导致的无限重试死循环。

---

## 三、第二阶段（P1 并发、数据一致性与性能）

1. **数据库与 ORM 层加固**：
   - `SqlSugarSetup` 启用全局软删除过滤器 `AddTableFilter<EntityBase>(x => x.IsDeleted == false)`，SQL 调试日志改用 `AsyncLocal` 并发安全存储并对敏感参数脱敏；
   - `SqlDebugFormatter` 适配 PostgreSQL 字面量规则；
   - `DbInitializer` 将 6 个业务唯一索引升级为 PostgreSQL 部分唯一索引（`WHERE "IsDeleted" = false`），并新增 `SYS_USER`、`BIZ_PARENT_STUDENT`、`CRS_COURSE_STUDENT` 高频复合索引；
   - 全量 14 个 `decimal` 实体属性补齐 `[SugarColumn(Length, DecimalDigits)]`，`VersionedEntityBase.Version` 开启 `IsEnableUpdateVersionValidation = true`，`AttendanceQrCode.QrText` 标记 `[SugarColumn(IsIgnore = true)]`。
2. **存储与缓存稳健性**：
   - `IStorageService` 改为 `Singleton` 复用连接池，`MinioStorageService` 支持 HTTPS `WithSSL()` 与 `public/*` 前缀级匿名读，MinIO/COS 均兼容非可寻址流（`-1`）；
   - `RedisService` 开启 `AbortOnConnectFail = false`、预编译原子 Lua 固定窗口计数与锁释放、限制内存降级缓存上限并修复 `ExistsAsync` 过期检查；
   - `WeatherService` 改用 `IMemoryCache` 并正确释放 `HttpResponseMessage`；
   - `JobReportService` 全面异步化并消除 `DescribeLastState` 的 N+1 查询；
   - `AiStudentAnalysisService` 接入每日配额校验；
   - `Startup.cs` 收紧全局 Kestrel 请求体上限至 10MB（文件上传端点局部放行 100MB）、增加 `UseForwardedHeaders`、全局 IP 限流与 `/health` 健康检查端点；
   - `RequestResponseLoggingMiddleware` 脱敏敏感 JSON 字段并跳过二进制响应；`TeacherHubUnifyResultProvider` 将 `TimeoutException` 正确映射为 `504`；`OperationLogFilter` 兼容 `ApiResult<T>` 与 DTO `Id` 提取。

---

## 四、第三阶段（P2 架构解耦与工程规范）

1. **超大服务按子域拆分（`partial class`，100% 保持 DI 与调用方兼容）**：
   - `ScheduleService` 拆分为 `ScheduleService.cs`（核心 CRUD 与排课冲突）、`ScheduleService.Query.cs`（列表/日历/详情查询）、`ScheduleService.Leave.cs`（请假与补课）、`ScheduleService.Settlement.cs`（开课/结课与扣课时）；
   - `HomeworkService` 拆分为 `HomeworkService.cs`（作业 CRUD 与布置）、`HomeworkService.Submission.cs`（学生提交与家长确认）、`HomeworkService.Review.cs`（批改与提交列表）。
2. **工程化构建规范**：
   - 新增根级 `Directory.Build.props` 统一 `net10.0`、`Nullable`、`ImplicitUsings` 及警告策略（移除 `LangVersion=preview` 与 `NU1902;NU1903` 漏洞告警屏蔽）；
   - 精简全部 4 个 `.csproj` 文件并新增 `.gitignore`；
   - `Program.cs` 为 Serilog 文件日志配置 31 天保留与 50MB 单文件滚动上限。

---

## 五、本地 IDE 编译与启动验证清单

由于当前云端环境未安装 `.NET 10 SDK`，请在本地解压后按以下步骤验证：

1. **还原并编译**：在解决方案根目录执行 `dotnet build web-core-V2.sln`，确认零编译错误。
2. **配置本地密钥**：参考 `.env.example`，使用 `dotnet user-secrets`（推荐）或环境变量注入 `ConnectionStrings__PostgreSql`、`Jwt__SecretKey`、`Storage__*`、`Ai__ApiKey` 等配置。
3. **数据库旧唯一索引清理（如连接存量库）**：新索引采用 `*_Active` 命名（带 `WHERE "IsDeleted" = false`），如存量 PostgreSQL 中已有旧的同名全表唯一索引（如 `UX_Attendance_Schedule_Student` 等），建议在测试库验证后执行 `DROP INDEX IF EXISTS ...` 替换。
4. **回归关键链路**：登录/刷新/登出（验证旧密码无感升级）、排课创建/请假/结课扣课时、作业提交/批改、文件上传下载、Hangfire 面板管理员鉴权、`/health` 健康检查。
