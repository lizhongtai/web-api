using Microsoft.AspNetCore.Mvc;
using web_core_V2.Application.Homeworks.Dto;
using web_core_V2.Core.Common.Results;
using web_core_V2.Core.Domain.Entities;

namespace web_core_V2.Application.Homeworks;

/// <summary>作业接口（doc 23 / doc 26）</summary>
public interface IHomeworkAppService
{
    Task<PagedResult<HomeworkListDto>> GetPagedAsync([FromQuery] HomeworkQueryInput query);

    Task<PagedResult<HomeworkListDto>> GetMyTodoAsync([FromQuery] PagedRequest query, [FromQuery] long? studentId = null);

    Task<HomeworkDetailDto> GetAsync(long id, [FromQuery] long? studentId = null);

    Task<long> CreateAsync([FromBody] HomeworkInput input);

    Task<long> UpdateHomeworkAsync(long id, [FromBody] HomeworkInput input);

    Task<int> AssignAsync(long id, [FromBody] AssignInput input);

    Task<long> SubmitAsync(long id, [FromBody] SubmitInput input);

    Task<CompleteResultDto> CompleteAsync(long id, [FromBody] HomeworkCompleteInput input);

    Task<bool> DeleteAsync(long id);

    Task<List<SubmissionDto>> GetSubmissionsAsync(long id);

    Task<bool> ReviewSubmissionAsync(long submissionId, [FromBody] ReviewInput input);

    Task<long> ReviewStudentAsync(long id, long studentId, [FromBody] ReviewInput input);

    /// <summary>内部调用：父母确认通过后执行作业完成</summary>
    Task InternalCompleteAsync(long studentId, long homeworkId, string? remark, bool byParent);

    /// <summary>内部调用：获取归属作业</summary>
    Task<Homework> GetOwnedAsync(long id);
}
