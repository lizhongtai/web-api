using Microsoft.AspNetCore.Http;
using web_core_V2.Core.Domain.Entities;
using web_core_V2.Core.Infrastructure.Repositories;

namespace web_core_V2.Core.Infrastructure.Support;

/// <summary>
/// 操作日志写入工具（doc 10）
/// </summary>
public interface IOperationLogWriter
{
    Task WriteAsync(
        long tenantId,
        long userId,
        string module,
        string action,
        string? businessType = null,
        long? businessId = null,
        string? oldValue = null,
        string? newValue = null,
        bool result = true,
        string? errorMessage = null,
        string? requestPath = null,
        string? requestMethod = null);
}

public sealed class OperationLogWriter : IOperationLogWriter
{
    private readonly IRepository<OperationLog> _operationLogRepo;
    private readonly IHttpContextAccessor _accessor;

    public OperationLogWriter(IRepository<OperationLog> operationLogRepo, IHttpContextAccessor accessor)
    {
        _operationLogRepo = operationLogRepo;
        _accessor = accessor;
    }

    public async Task WriteAsync(
        long tenantId,
        long userId,
        string module,
        string action,
        string? businessType = null,
        long? businessId = null,
        string? oldValue = null,
        string? newValue = null,
        bool result = true,
        string? errorMessage = null,
        string? requestPath = null,
        string? requestMethod = null)
    {
        var context = _accessor.HttpContext;
        var rawPath = requestPath ?? context?.Request.Path.Value;
        var rawUa = context?.Request.Headers.UserAgent.ToString();
        var log = new OperationLog
        {
            TenantId = tenantId,
            UserId = userId,
            Module = OperationLogLocalizer.TranslateModule(module),
            Action = OperationLogLocalizer.TranslateAction(action),
            BusinessType = OperationLogLocalizer.TranslateModule(businessType ?? module),
            BusinessId = businessId,
            OldValue = oldValue,
            NewValue = newValue,
            Result = result,
            ErrorMessage = Truncate(errorMessage, 2000),
            RequestPath = Truncate(rawPath, 500),
            RequestMethod = Truncate(requestMethod ?? context?.Request.Method, 16),
            RequestIp = Truncate(context?.Connection.RemoteIpAddress?.ToString(), 64),
            UserAgent = Truncate(rawUa, 500),
            CreatedTime = DateTime.UtcNow
        };

        try
        {
            await _operationLogRepo.InsertAsync(log);
        }
        catch
        {
            // 日志失败不能影响主流程
        }
    }

    private static string? Truncate(string? value, int maxLength)
        => string.IsNullOrEmpty(value) || value.Length <= maxLength ? value : value[..maxLength];
}
