namespace web_core_V2.Core.Infrastructure.Storage;

/// <summary>
/// 启动时把对象存储打通（建桶 + 匿名读策略）。
///
/// 为什么不能「等第一次用到再说」：IStorageService 注册为 Scoped，只有请求解析到它才会跑
/// 构造里的懒初始化，而「翻通知/看公告」这条路径根本不碰存储服务。公告正文里落库的是裸对象
/// 地址（富文本没法带签名），匿名读策略没打上就是 403 —— 已发布的插图会一直裂到有人重新
/// 上传一次文件为止。这里把它挪到启动，重启即自愈。
/// </summary>
public sealed class StorageWarmupService : IHostedService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<StorageWarmupService> _logger;

    public StorageWarmupService(IServiceScopeFactory scopeFactory, ILogger<StorageWarmupService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            // LOCAL 存储直接写 wwwroot，没有需要预热的东西
            if (scope.ServiceProvider.GetService<IStorageService>() is not MinioStorageService minio)
            {
                return;
            }

            await minio.ReadyAsync();
            _logger.LogInformation("对象存储已预热：桶存在性与匿名读策略已确认");
        }
        catch (Exception ex)
        {
            // 不往外抛：MinIO 比后端晚起来会让整个站点起不来，代价远大于这次预热没做成
            _logger.LogError(ex, "对象存储预热失败：公告里的插图会显示为 403，请确认 MinIO 已启动");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
