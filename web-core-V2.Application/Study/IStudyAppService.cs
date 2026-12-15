using Microsoft.AspNetCore.Mvc;
using web_core_V2.Application.Study.Dto;
using web_core_V2.Core.Common.Results;

namespace web_core_V2.Application.Study;

/// <summary>学习档案与错题本接口（doc 23）</summary>
public interface IStudyAppService
{
    Task<PagedResult<StudyRecordDto>> GetPagedAsync([FromQuery] StudyQueryInput query);

    Task<StudyRecordDto> GetAsync(long id);

    Task<long> CreateAsync([FromBody] CreateStudyRecordInput input);

    Task<long> UpdateStudyRecordAsync(long id, [FromBody] UpdateStudyRecordInput input);

    Task<int> CreateClassRecordAsync(long scheduleId, [FromBody] ClassRecordInput input);

    Task<List<StudyTagDto>> GetTagsAsync();

    Task<long> CreateTagAsync([FromBody] CreateStudyTagInput input);

    Task<PagedResult<WrongQuestionDto>> GetWrongQuestionsAsync([FromQuery] PagedRequest query);

    Task<long> CreateWrongQuestionAsync([FromBody] WrongQuestionInput input);

    Task<long> UpdateWrongQuestionApiAsync(long id, [FromBody] WrongQuestionInput input);

    Task<bool> DeleteWrongQuestionApiAsync(long id);
}
