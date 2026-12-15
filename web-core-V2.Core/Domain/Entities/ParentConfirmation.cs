using SqlSugar;
using web_core_V2.Core.Domain.Enums;

namespace web_core_V2.Core.Domain.Entities;

/// <summary>
/// 父母确认单：学生发起「标记作业完成 / 请假申请」时，若绑定了父母，
/// 必须先经父母同意才推送到教师端；未绑定父母则直接执行直达教师端（不建此单）。
///
/// 状态流转：Pending →（父母同意）Approved → 执行业务（完成作业 / 创建请假单）→ 通知教师
///                    →（父母拒绝）Rejected → 终止，仅通知学生。
/// </summary>
[SugarTable("BIZ_PARENT_CONFIRMATION")]
public class ParentConfirmation : EntityBase
{
    /// <summary>业务主体学生</summary>
    public long StudentId { get; set; }

    /// <summary>发起人（学生账号 UserId）</summary>
    public long ApplicantId { get; set; }

    /// <summary>业务类型（ParentConfirmBizType）</summary>
    public int BizType { get; set; }

    /// <summary>业务 Id：作业 Id / 课次 Id</summary>
    public long BizId { get; set; }

    /// <summary>给父母看的摘要（如「张三 完成《一元二次方程》作业」）</summary>
    [SugarColumn(Length = 200)]
    public string Summary { get; set; } = string.Empty;

    /// <summary>业务参数（请假原因 / 完成备注），同意时回填业务</summary>
    [SugarColumn(ColumnDataType = StaticConfig.CodeFirst_BigString, IsNullable = true)]
    public string? Payload { get; set; }

    public int Status { get; set; } = (int)ParentConfirmStatus.Pending;

    /// <summary>处理的家长 UserId</summary>
    public long? HandlerUserId { get; set; }

    /// <summary>父母的处理备注（同意/拒绝原因）</summary>
    [SugarColumn(Length = 200, IsNullable = true)]
    public string? ResultRemark { get; set; }

    public DateTime? HandledTime { get; set; }
}
