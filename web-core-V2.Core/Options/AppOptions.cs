using Furion.ConfigurableOptions;

namespace web_core_V2.Core.Options;

/// <summary>
/// JWT 强类型配置（Furion IConfigurableOptions 规范）
/// </summary>
public sealed class JwtOptions : IConfigurableOptions
{
    public string Issuer { get; set; } = "GLT.TeacherHub";

    public string Audience { get; set; } = "TeacherHub.Client";

    public string SecretKey { get; set; } = string.Empty;

    public int AccessTokenMinutes { get; set; } = 120;

    public int RefreshTokenDays { get; set; } = 30;
}

/// <summary>
/// 文件存储配置（支持 LOCAL / MINIO / COS 腾讯云对象存储一键切换）
/// </summary>
public sealed class StorageOptions : IConfigurableOptions
{
    public string Provider { get; set; } = "MINIO";

    public string PublicPrefix { get; set; } = "/uploads";

    public MinioStorageOptions Minio { get; set; } = new();

    public TencentCosOptions TencentCos { get; set; } = new();
}

public sealed class MinioStorageOptions
{
    public string Endpoint { get; set; } = "127.0.0.1:9000";

    public string PublicEndpoint { get; set; } = string.Empty;

    public string AccessKey { get; set; } = string.Empty;

    public string SecretKey { get; set; } = string.Empty;

    public string Bucket { get; set; } = "teacherhub";

    public bool PublicRead { get; set; } = true;
}

public sealed class TencentCosOptions
{
    public string SecretId { get; set; } = string.Empty;

    public string SecretKey { get; set; } = string.Empty;

    public string Region { get; set; } = "ap-shanghai";

    public string Bucket { get; set; } = string.Empty;

    /// <summary>
    /// 自定义访问域名（如 CDN 域名）；留空则使用 https://{Bucket}.cos.{Region}.myqcloud.com
    /// </summary>
    public string PublicDomain { get; set; } = string.Empty;

    public bool UseHttps { get; set; } = true;
}

public sealed class RedisOptions : IConfigurableOptions
{
    public bool Enabled { get; set; }

    public string ConnectionString { get; set; } = "127.0.0.1:6379,allowAdmin=true";
}

public sealed class WeChatOptions : IConfigurableOptions
{
    public bool Enabled { get; set; }

    public string AppId { get; set; } = string.Empty;

    public string AppSecret { get; set; } = string.Empty;

    /// <summary>跳转小程序类型：developer（开发版）/ trial（体验版）/ formal（正式版）</summary>
    public string MiniProgramState { get; set; } = "formal";

    /// <summary>业务模板码（AppConstants.TemplateCode）→ 微信真实订阅模板 ID</summary>
    public Dictionary<string, string> Templates { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class WeatherOptions : IConfigurableOptions
{
    public string SeniverseKey { get; set; } = string.Empty;

    public string DefaultLocation { get; set; } = "31.875:120.555";

    public string FallbackLocation { get; set; } = "苏州";
}
