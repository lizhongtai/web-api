# 2026 圣诞许愿树与贺卡分享 — 后端补丁说明（web-api）

本补丁基于 `web-api` 仓库现有的 `.NET 10 + Furion 4.9.9 + SqlSugar + PostgreSQL` 架构规范实现，解压后可直接覆盖至 `web-api/` 根目录。

## 文件清单

### 新增文件（8 个）
- `web-core-V2.Core/Options/SesOptions.cs` — `IConfigurableOptions` 配置类，通过 `[OptionsSettings("TencentSes")]` 绑定 `TencentSes` 节点。
- `web-core-V2.Core/Domain/Entities/XmasUser.cs` — `XMAS_USER` 表实体（继承 `EntityBase`）。
- `web-core-V2.Core/Domain/Entities/XmasCard.cs` — `XMAS_CARD` 表实体（继承 `EntityBase`）。
- `web-core-V2.Core/Infrastructure/Email/ITencentSesService.cs` — 腾讯云 SES 邮件服务接口。
- `web-core-V2.Core/Infrastructure/Email/TencentSesService.cs` — 基于 `TencentCloudSDK.Ses` V20201002 的模板邮件发送实现。
- `web-core-V2.Application/XmasCard/Dto/XmasCardDtos.cs` — 请求/响应 DTO 定义。
- `web-core-V2.Application/XmasCard/IXmasCardAppService.cs` — 动态 WebAPI 服务接口。
- `web-core-V2.Application/XmasCard/XmasCardAppService.cs` — 6 个 `/api/xmas/*` 接口实现与 `X-Xmas-Token` 签发/校验。

### 修改文件（7 个）
- `web-core-V2.Core/web-core-V2.Core.csproj` — 新增 `TencentCloudSDK.Ses` (`3.0.1145`) 包引用。
- `web-core-V2.Core/Infrastructure/Database/DbInitializer.cs` — 注册 `XmasUser`、`XmasCard` CodeFirst 建表及部分唯一索引（`UX_XmasUser_Email_Active`、`UX_XmasCard_Code_Active`、`IX_XmasCard_SenderUserId`）。
- `web-core-V2.Web.Core/Startup.cs` — 注册 `AddConfigurableOptions<SesOptions>()` 与 `AddScoped<ITencentSesService, TencentSesService>()`。
- `web-core-V2.Web.Entry/appsettings.json` — 新增 `TencentSes` 配置节点。
- `web-core-V2.Web.Entry/appsettings.Development.json` — 新增 `TencentSes` 配置节点。
- `web-core-V2.Web.Entry/appsettings.Production.json` — 新增 `TencentSes` 配置节点。
- `.env.example` — 新增 `TencentSes__*` 环境变量模板。

## API 路由总览

| 方法 | 路由 | 鉴权 | 说明 |
| --- | --- | --- | --- |
| `POST` | `/api/xmas/send-code` | `[AllowAnonymous]` | 发送 6 位验证码（60s 冷却，5 分钟有效，最多 5 次尝试） |
| `POST` | `/api/xmas/auth` | `[AllowAnonymous]` | 校验验证码并 upsert `XMAS_USER`，返回 30 天 `X-Xmas-Token` |
| `GET` | `/api/xmas/me` | `X-Xmas-Token` | 校验独立 Token，返回当前用户信息（失效返回 401） |
| `GET` | `/api/xmas/users/lookup?email=...` | `[AllowAnonymous]` | 按小写邮箱精确查询用户是否存在及昵称 |
| `POST` | `/api/xmas/cards` | `X-Xmas-Token` | 校验参数、生成 10 位随机短码、落库并通过 SES 发送通知邮件 |
| `GET` | `/api/xmas/cards/{code}` | `[AllowAnonymous]` | 公开读取贺卡详情；匿名贺卡严格隐藏 `senderName` 与 `senderEmail` |

## 部署与验证步骤

1. **合并补丁**：将 `web-api-xmas-patch.zip` 解压覆盖到 `web-api/` 仓库根目录。
2. **还原依赖并编译**：
   ```bash
   dotnet restore
   dotnet build -c Release
   ```
3. **自动建表**：启动服务时若 `Database:AutoMigrate = true`，`DbInitializer` 会自动创建 `XMAS_USER`、`XMAS_CARD` 两张表及唯一索引。
4. **验证腾讯云 SES 地域（Region）**：
   - 默认配置为 `ap-guangzhou`。请确认发信域名 `mail.grettway.com` 与模板 `75625` / `75626` 均位于广州地域；若模板创建在腾讯云香港地域，请将 `TencentSes:Region` 改为 `ap-hongkong`。
5. **生产密钥管理建议**：
   - 生产部署时建议通过环境变量 `TencentSes__SecretId`、`TencentSes__SecretKey`、`TencentSes__TokenSecret` 覆盖配置，避免在公开仓库暴露真实密钥。
