using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using web_core_V2.Core.Domain.Entities;
using web_core_V2.Core.Options;

namespace web_core_V2.Core.Infrastructure.Storage;

/// <summary>
/// 腾讯云 COS 原生对象存储实现（Virtual-Hosted-Style + COS 官方 q-sign-algorithm=sha1 签名）。
/// 彻底规避 MinIO SDK 默认 Path-Style 被腾讯云 COS 拒绝的问题，Singleton 线程安全。
/// </summary>
public sealed class TencentCosStorageService : IStorageService
{
    private readonly HttpClient _http;
    private readonly string _secretId;
    private readonly string _secretKey;
    private readonly string _host;
    private readonly string _scheme;
    private readonly string _publicBase;

    public TencentCosStorageService(IOptions<StorageOptions> options)
    {
        var cos = options.Value.TencentCos;
        if (string.IsNullOrWhiteSpace(cos.SecretId) || string.IsNullOrWhiteSpace(cos.SecretKey))
        {
            throw new InvalidOperationException("缺少 Storage:TencentCos:SecretId 或 SecretKey");
        }

        if (string.IsNullOrWhiteSpace(cos.Bucket))
        {
            throw new InvalidOperationException("缺少 Storage:TencentCos:Bucket（格式如 teacherhub-1250000000）");
        }

        var region = string.IsNullOrWhiteSpace(cos.Region) ? "ap-shanghai" : cos.Region.Trim();
        var bucket = cos.Bucket.Trim();
        _secretId = cos.SecretId.Trim();
        _secretKey = cos.SecretKey.Trim();
        _scheme = cos.UseHttps ? "https" : "http";
        _host = $"{bucket}.cos.{region}.myqcloud.com";

        _publicBase = !string.IsNullOrWhiteSpace(cos.PublicDomain)
            ? cos.PublicDomain.TrimEnd('/')
            : $"{_scheme}://{_host}";

        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            AutomaticDecompression = DecompressionMethods.All
        };
        _http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMinutes(2)
        };
    }

    public async Task<FileResource> SaveAsync(
        Stream stream,
        string fileName,
        string? contentType,
        long tenantId,
        long userId,
        CancellationToken cancellationToken = default)
    {
        var safeName = Path.GetFileName(fileName);
        var extension = Path.GetExtension(safeName).ToLowerInvariant();
        var now = DateTime.UtcNow;
        var key = $"{tenantId}/{now:yyyyMMdd}/{Guid.NewGuid():N}{extension}";

        // 读取为可寻址字节流，确保发送准确的 Content-Length（COS 不接受未知长度 PUT）
        byte[] payload;
        if (stream is MemoryStream existingMs && existingMs.Position == 0)
        {
            payload = existingMs.ToArray();
        }
        else
        {
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms, cancellationToken);
            payload = ms.ToArray();
        }

        var encodedKey = EncodeObjectKey(key);
        var requestUrl = $"{_scheme}://{_host}/{encodedKey}";
        var auth = BuildAuthorization("put", key, includeHost: true, validSeconds: 600);

        using var req = new HttpRequestMessage(HttpMethod.Put, requestUrl);
        req.Headers.Host = _host;
        req.Headers.TryAddWithoutValidation("Authorization", auth);

        var content = new ByteArrayContent(payload);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(
            string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType);
        content.Headers.ContentLength = payload.Length;
        req.Content = content;

        using var resp = await _http.SendAsync(req, cancellationToken);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync(cancellationToken);
            throw new InvalidOperationException(
                $"腾讯云 COS 上传失败 (HTTP {(int)resp.StatusCode}): {Truncate(errBody, 240)}");
        }

        if (stream.CanSeek)
        {
            stream.Position = 0;
        }

        return new FileResource
        {
            TenantId = tenantId,
            OwnerUserId = userId,
            FileName = safeName,
            FileKey = key,
            FileUrl = $"{_publicBase}/{encodedKey}",
            MimeType = contentType,
            Size = payload.Length,
            StorageProvider = "COS",
            Hash = string.Empty,
            CreatedTime = DateTime.UtcNow,
            CreatedUserId = userId
        };
    }

    public async Task<bool> DeleteAsync(string fileKey)
    {
        if (string.IsNullOrWhiteSpace(fileKey))
        {
            return false;
        }

        var cleanKey = fileKey.TrimStart('/');
        var encodedKey = EncodeObjectKey(cleanKey);
        var requestUrl = $"{_scheme}://{_host}/{encodedKey}";
        var auth = BuildAuthorization("delete", cleanKey, includeHost: true, validSeconds: 300);

        using var req = new HttpRequestMessage(HttpMethod.Delete, requestUrl);
        req.Headers.Host = _host;
        req.Headers.TryAddWithoutValidation("Authorization", auth);

        using var resp = await _http.SendAsync(req);
        if (resp.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }

        return resp.IsSuccessStatusCode;
    }

    public Task<string> PresignGetAsync(string fileKey, int expiryMinutes = 120)
    {
        var cleanKey = (fileKey ?? string.Empty).TrimStart('/');
        var encodedKey = EncodeObjectKey(cleanKey);
        var validSeconds = Math.Max(60, expiryMinutes * 60);
        // 预签名 URL 不绑定 host 头，兼容默认 COS 域名与自定义加速域名
        var signQuery = BuildAuthorization("get", cleanKey, includeHost: false, validSeconds: validSeconds);
        return Task.FromResult($"{_publicBase}/{encodedKey}?{signQuery}");
    }

    private string BuildAuthorization(string httpMethod, string objectKey, bool includeHost, int validSeconds)
    {
        var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var keyTime = $"{nowUnix - 60};{nowUnix + validSeconds}";
        var signKey = HmacSha1Hex(_secretKey, keyTime);

        var path = "/" + objectKey.TrimStart('/');
        var headerList = includeHost ? "host" : string.Empty;
        var httpHeaders = includeHost ? $"host={Uri.EscapeDataString(_host).ToLowerInvariant()}" : string.Empty;

        var httpString = $"{httpMethod.ToLowerInvariant()}\n{path}\n\n{httpHeaders}\n";
        var stringToSign = $"sha1\n{keyTime}\n{Sha1Hex(httpString)}\n";
        var signature = HmacSha1Hex(signKey, stringToSign);

        return $"q-sign-algorithm=sha1" +
               $"&q-ak={_secretId}" +
               $"&q-sign-time={keyTime}" +
               $"&q-key-time={keyTime}" +
               $"&q-header-list={headerList}" +
               $"&q-url-param-list=" +
               $"&q-signature={signature}";
    }

    private static string EncodeObjectKey(string key) =>
        string.Join("/", key.TrimStart('/').Split('/').Select(Uri.EscapeDataString));

    private static string Sha1Hex(string text)
    {
        var hash = SHA1.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string HmacSha1Hex(string key, string data)
    {
        using var hmac = new HMACSHA1(Encoding.UTF8.GetBytes(key));
        var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(data));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static string Truncate(string s, int maxLen) =>
        string.IsNullOrEmpty(s) ? string.Empty : (s.Length <= maxLen ? s : s[..maxLen] + "...");
}
