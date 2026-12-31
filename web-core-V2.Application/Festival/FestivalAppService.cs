using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using web_core_V2.Application.Festival.Dto;
using web_core_V2.Core.Common;
using web_core_V2.Core.Domain.Entities;
using web_core_V2.Core.Infrastructure.Repositories;
using web_core_V2.Core.Infrastructure.Storage;
using web_core_V2.Core.Options;

namespace web_core_V2.Application.Festival;

/// <summary>节日彩蛋与 2027 元旦祝福视频服务</summary>
[ApiDescriptionSettings("Default")]
[Authorize]
public sealed class FestivalAppService : IFestivalAppService, IDynamicApiController, IScoped
{
    private const string NewYear2027EnabledKey = "Festival:NewYear2027GreetingEnabled";
    private const string NewYear2027VideoKey = "1/2026NewYearCat/c8c358b37defdbb8d31b3cb84ad61f1f.mp4";
    private const string NewYear2027FallbackUrl = "https://glt-teacherhub-1548616256.cos.ap-shanghai.myqcloud.com/1/2026NewYearCat/c8c358b37defdbb8d31b3cb84ad61f1f.mp4";

    private readonly IRepository<SysConfig> _sysConfigRepo;
    private readonly IStorageService _storage;
    private readonly IOptions<StorageOptions> _storageOptions;
    private readonly ILogger<FestivalAppService> _logger;

    public FestivalAppService(
        IRepository<SysConfig> sysConfigRepo,
        IStorageService storage,
        IOptions<StorageOptions> storageOptions,
        ILogger<FestivalAppService> logger)
    {
        _sysConfigRepo = sysConfigRepo;
        _storage = storage;
        _storageOptions = storageOptions;
        _logger = logger;
    }

    [Route("/api/festival/new-year-2027")]
    [HttpGet]
    public async Task<NewYear2027GreetingDto> GetNewYear2027GreetingAsync()
    {
        var config = await _sysConfigRepo.AsQueryable()
            .Where(x => x.TenantId == CurrentUser.TenantId &&
                        x.ConfigKey == NewYear2027EnabledKey &&
                        x.IsDeleted == false)
            .FirstAsync();

        var enabled = config is not null &&
                      string.Equals(config.ConfigValue?.Trim(), "true", StringComparison.OrdinalIgnoreCase);

        return await BuildDtoAsync(enabled);
    }

    [Route("/api/festival/new-year-2027")]
    [HttpPut]
    public async Task<NewYear2027GreetingDto> UpdateNewYear2027GreetingAsync([FromBody] UpdateNewYear2027GreetingInput input)
    {
        CurrentUser.RequireAdmin();

        var tenantId = CurrentUser.TenantId;
        var userId = CurrentUser.UserId;
        var value = input.Enabled ? "true" : "false";

        var existing = await _sysConfigRepo.AsQueryable()
            .Where(x => x.TenantId == tenantId &&
                        x.ConfigKey == NewYear2027EnabledKey &&
                        x.IsDeleted == false)
            .FirstAsync();

        if (existing is null)
        {
            var entity = new SysConfig
            {
                ConfigKey = NewYear2027EnabledKey,
                ConfigValue = value,
                ConfigType = "BOOL",
                Remark = "2027元旦首页首次打开自动播放祝福视频开关"
            };
            CurrentUser.FillCreate(entity, tenantId, userId);
            await _sysConfigRepo.InsertAsync(entity);
        }
        else
        {
            existing.ConfigValue = value;
            existing.ConfigType = "BOOL";
            existing.Remark = "2027元旦首页首次打开自动播放祝福视频开关";
            CurrentUser.FillUpdate(existing, userId);
            await _sysConfigRepo.Updateable(existing)
                .UpdateColumns(x => new { x.ConfigValue, x.ConfigType, x.Remark, x.UpdatedTime, x.UpdatedUserId })
                .ExecuteCommandAsync();
        }

        return await BuildDtoAsync(input.Enabled);
    }

    private async Task<NewYear2027GreetingDto> BuildDtoAsync(bool enabled)
    {
        var bjNow = DateTime.UtcNow.AddHours(8);
        var isTargetYear = bjNow.Year == 2027;
        var videoUrl = NewYear2027FallbackUrl;

        if (string.Equals(_storageOptions.Value.Provider?.Trim(), "COS", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                videoUrl = await _storage.PresignGetAsync(NewYear2027VideoKey, 180);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "生成 2027 元旦祝福视频预签名地址失败，回退直链");
                videoUrl = NewYear2027FallbackUrl;
            }
        }

        return new NewYear2027GreetingDto
        {
            Enabled = enabled,
            CanManage = CurrentUser.IsAdmin,
            IsTargetYear = isTargetYear,
            ShouldAutoPopup = enabled && isTargetYear,
            VideoUrl = videoUrl,
            Title = "2027 元旦快乐",
            Subtitle = "岁启新章 · 万事胜意",
            Blessing = "新的一年，愿每一份认真耕耘都被温柔看见，愿课堂常有星光与笑声。祝各位老师、同学与家长 2027 元旦快乐，岁岁常安，万事顺遂！",
            ReplayHint = "点击首页右上角元旦图标，可随时再次打开祝福视频",
            ServerDate = bjNow.ToString("yyyy-MM-dd"),
            ServerYear = bjNow.Year
        };
    }
}
