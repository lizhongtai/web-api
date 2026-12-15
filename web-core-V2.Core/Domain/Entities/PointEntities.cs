using SqlSugar;

namespace web_core_V2.Core.Domain.Entities;

/// <summary>学生积分流水（来源：课后反馈打分 / 老师手动加减分 / 兑换礼物扣减）</summary>
[SugarTable("STD_STUDENT_POINT")]
public class StudentPointRecord : EntityBase
{
    public long StudentId { get; set; }

    /// <summary>
    /// 积分来源类型：
    /// 1 = 课后反馈打分（5星+1 / 4星+0.5 / 3星0 / 2星-0.5 / 1星-1）
    /// 2 = 手动加分
    /// 3 = 手动减分
    /// 4 = 兑换礼物（固定 -30 分，需学生签名确认）
    /// </summary>
    public int SourceType { get; set; }

    /// <summary>积分变动值（支持 0.5 分精度）</summary>
    [SugarColumn(DecimalDigits = 1, Length = 10)]
    public decimal Points { get; set; }

    /// <summary>关联业务 ID（如 StudyRecord.Id）</summary>
    public long? RelatedId { get; set; }

    /// <summary>关联课次 ID（如有）</summary>
    public long? ScheduleId { get; set; }

    /// <summary>变动备注 / 礼物名称</summary>
    [SugarColumn(Length = 500, IsNullable = true)]
    public string? Remark { get; set; }

    /// <summary>学生手写确认签名（文件 URL 或 Base64 DataURL，兑换礼物必填）</summary>
    [SugarColumn(ColumnDataType = StaticConfig.CodeFirst_BigString, IsNullable = true)]
    public string? SignatureUrl { get; set; }

    /// <summary>操作人用户 ID</summary>
    public long OperatorId { get; set; }
}
