using Microsoft.AspNetCore.Mvc.Filters;

namespace web_core_V2.Core.Common.Attributes;

/// <summary>
/// 记录操作日志的标记特性（关键业务操作留痕）。
/// 特性本身只做标记；真正消费它并落库的是 Web.Core 中的 OperationLogFilter。
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
public sealed class OperationLogAttribute(string module, string action) : Attribute, IFilterMetadata
{
    public string Module { get; } = module;

    public string Action { get; } = action;
}
