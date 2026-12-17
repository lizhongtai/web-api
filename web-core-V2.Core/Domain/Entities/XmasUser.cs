using SqlSugar;

namespace web_core_V2.Core.Domain.Entities;

/// <summary>
/// 2026 圣诞许愿树与贺卡分享用户（独立邮箱验证码体系，不依赖多租户机构账号）
/// </summary>
[SugarTable("XMAS_USER")]
public class XmasUser : EntityBase
{
    /// <summary>归一化后的小写邮箱地址</summary>
    [SugarColumn(Length = 128, IsNullable = false)]
    public string Email { get; set; } = string.Empty;

    /// <summary>用户昵称 / 署名（1..20 字，列宽预留 40）</summary>
    [SugarColumn(Length = 40, IsNullable = false)]
    public string Name { get; set; } = string.Empty;
}
