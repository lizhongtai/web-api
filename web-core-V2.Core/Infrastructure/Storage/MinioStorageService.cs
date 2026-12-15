using System.Collections.Concurrent;
using Microsoft.Extensions.Configuration;
using Minio;
using Minio.DataModel.Args;
using Minio.Exceptions;
using web_core_V2.Core.Domain.Entities;

namespace web_core_V2.Core.Infrastructure.Storage;

/// <summary>
/// MinIO 对象存储实现（Singleton 安全，支持 HTTPS WithSSL、非可寻址流 -1 大小以及前缀级公开读策略）。
/// </summary>
public sealed class MinioStorageService : IStorageService
{
    private readonly IMinioClient _client;
    private readonly string _bucket;
    private readonly string _publicBase;
    private readonly bool _publicRead;
    private readonly string _publicReadPrefix;
    private readonly Task _ensureBucket;

    private static readonly ConcurrentDictionary<string, Task> Provisioned = new();

    public MinioStorageService(IConfiguration configuration)
    {
        var endpoint = configuration.GetValue<string>("Storage:Minio:Endpoint") ?? "127.0.0.1:9000";
        var accessKey = configuration.GetValue<string>("Storage:Minio:AccessKey") ?? throw new InvalidOperationException("缺少 Storage:Minio:AccessKey");
        var secretKey = configuration.GetValue<string>("Storage:Minio:SecretKey") ?? throw new InvalidOperationException("缺少 Storage:Minio:SecretKey");
        _bucket = configuration.GetValue<string>("Storage:Minio:Bucket") ?? "teacherhub";

        _publicBase = (configuration.GetValue<string>("Storage:Minio:PublicEndpoint") ?? ("http://" + endpoint)).TrimEnd('/');
        _publicRead = configuration.GetValue("Storage:Minio:PublicRead", false);
        _publicReadPrefix = (configuration.GetValue<string>("Storage:Minio:PublicReadPrefix") ?? "public/*").TrimStart('/');

        var useSsl = _publicBase.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        var clientEndpoint = _publicBase
            .Replace("https://", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("http://", string.Empty, StringComparison.OrdinalIgnoreCase)
            .TrimEnd('/');

        var builder = new MinioClient()
            .WithEndpoint(clientEndpoint)
            .WithCredentials(accessKey, secretKey);

        if (useSsl)
        {
            builder = builder.WithSSL();
        }

        _client = builder.Build();
        _ensureBucket = EnsureBucketAsync();
    }

    public Task ReadyAsync() => _ensureBucket;

    private Task EnsureBucketAsync()
    {
        return Provisioned.GetOrAdd(_bucket, async bucket =>
        {
            try
            {
                await ProvisionBucketAsync();
            }
            catch
            {
                Provisioned.TryRemove(bucket, out _);
                throw;
            }
        });
    }

    private async Task ProvisionBucketAsync()
    {
        var exists = await _client.BucketExistsAsync(new BucketExistsArgs().WithBucket(_bucket));
        if (!exists)
        {
            await _client.MakeBucketAsync(new MakeBucketArgs().WithBucket(_bucket));
        }

        if (_publicRead)
        {
            await _client.SetPolicyAsync(new SetPolicyArgs()
                .WithBucket(_bucket)
                .WithPolicy(PublicReadPolicyJson));
        }
    }

    /// <summary>
    /// 仅对公开前缀（默认 public/*）放开匿名 GetObject，避免全桶私有作业/头像/报表裸露。
    /// </summary>
    private string PublicReadPolicyJson =>
        """
        {
          "Version": "2012-10-17",
          "Statement": [
            {
              "Effect": "Allow",
              "Principal": { "AWS": ["*"] },
              "Action": ["s3:GetObject"],
              "Resource": ["arn:aws:s3:::BUCKET/PREFIX"]
            }
          ]
        }
        """.Replace("BUCKET", _bucket).Replace("PREFIX", _publicReadPrefix);

    public async Task<FileResource> SaveAsync(
        Stream stream,
        string fileName,
        string? contentType,
        long tenantId,
        long userId,
        CancellationToken cancellationToken = default)
    {
        await ReadyAsync();

        var safeName = Path.GetFileName(fileName);
        var extension = Path.GetExtension(safeName).ToLowerInvariant();
        var now = DateTime.UtcNow;
        var key = $"{tenantId}/{now:yyyyMMdd}/{Guid.NewGuid():N}{extension}";

        var objectSize = stream.CanSeek ? stream.Length - stream.Position : -1L;
        await _client.PutObjectAsync(new PutObjectArgs()
            .WithBucket(_bucket)
            .WithObject(key)
            .WithStreamData(stream)
            .WithObjectSize(objectSize)
            .WithContentType(contentType ?? "application/octet-stream"), cancellationToken);

        var recordedSize = stream.CanSeek ? stream.Length : Math.Max(0, objectSize);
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
            FileUrl = $"{_publicBase}/{_bucket}/{key}",
            MimeType = contentType,
            Size = recordedSize,
            StorageProvider = "MINIO",
            Hash = string.Empty,
            CreatedTime = DateTime.UtcNow,
            CreatedUserId = userId
        };
    }

    public async Task<bool> DeleteAsync(string fileKey)
    {
        await ReadyAsync();
        try
        {
            await _client.RemoveObjectAsync(new RemoveObjectArgs().WithBucket(_bucket).WithObject(fileKey));
            return true;
        }
        catch (ObjectNotFoundException)
        {
            return false;
        }
    }

    public async Task<string> PresignGetAsync(string fileKey, int expiryMinutes = 120)
    {
        await ReadyAsync();
        return await _client.PresignedGetObjectAsync(new PresignedGetObjectArgs()
            .WithBucket(_bucket)
            .WithObject(fileKey)
            .WithExpiry(expiryMinutes * 60));
    }
}
