using SqlSugar;

namespace web_core_V2.Core.Domain.Entities;

/// <summary>
/// 2026 圣诞贺卡分享记录
/// </summary>
[SugarTable("XMAS_CARD")]
public class XmasCard : EntityBase
{
    /// <summary>对外分享短码（10 位 URL 安全随机码）</summary>
    [SugarColumn(Length = 24, IsNullable = false)]
    public string Code { get; set; } = string.Empty;

    /// <summary>寄件人用户 ID（关联 XMAS_USER.Id）</summary>
    public long SenderUserId { get; set; }

    /// <summary>收件人邮箱地址（归一化小写）</summary>
    [SugarColumn(Length = 128, IsNullable = false)]
    public string RecipientEmail { get; set; } = string.Empty;

    /// <summary>所选圣诞树编号（0..23）</summary>
    public int TreeIndex { get; set; }

    /// <summary>祝福心愿文案（1..20 字，列宽预留 40）</summary>
    [SugarColumn(Length = 40, IsNullable = false)]
    public string WishText { get; set; } = string.Empty;

    /// <summary>是否匿名寄出（true 时公开详情严禁返回寄件人姓名与邮箱）</summary>
    public bool IsAnonymous { get; set; }
}
