using Microsoft.AspNetCore.Mvc.Filters;

namespace web_core_V2.Core.Common.Attributes;

/// <summary>
/// 声明接口所需的后台菜单权限编码（与 <see cref="Infrastructure.Support.MenuCatalog"/> 一致）。
/// 特性本身只做标记；真正消费它并按角色-菜单表鉴权的是 Web.Core 中的 RequireMenuFilter。
/// 传入多个编码时满足任意一个即放行；SuperAdmin / TenantAdmin 自动放行。
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false, Inherited = true)]
public sealed class RequireMenuAttribute(params string[] menuCodes) : Attribute, IFilterMetadata
{
    public string[] MenuCodes { get; } = menuCodes;
}
