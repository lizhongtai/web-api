using SqlSugar;

namespace web_core_V2.Core.Domain.Entities;

/// <summary>
/// 业务实体基类（多租户 + 软删除 + 审计字段）
/// </summary>
public abstract class EntityBase
{
    [SugarColumn(IsPrimaryKey = true, IsIdentity = true)]
    public long Id { get; set; }

    public long TenantId { get; set; }

    public bool IsDeleted { get; set; }

    public DateTime CreatedTime { get; set; }

    public long? CreatedUserId { get; set; }

    public DateTime? UpdatedTime { get; set; }

    public long? UpdatedUserId { get; set; }
}

/// <summary>
/// 乐观并发控制实体基类（PostgreSQL 适配版本：采用整数版本号替代 SQL Server ROWVERSION）
/// </summary>
public abstract class VersionedEntityBase : EntityBase
{
    /// <summary>
    /// 乐观锁版本号
    /// </summary>
    [SugarColumn(DefaultValue = "1", IsEnableUpdateVersionValidation = true)]
    public long Version { get; set; } = 1;
}
