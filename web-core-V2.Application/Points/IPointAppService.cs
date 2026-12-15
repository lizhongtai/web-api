using web_core_V2.Application.Points.Dto;

namespace web_core_V2.Application.Points;

public interface IPointAppService
{
    Task<PointOverviewDto> GetStudentsOverviewAsync(string? keyword = null, bool onlyRedeemable = false);

    Task<StudentPointLedgerDto> GetStudentRecordsAsync(long studentId, int page = 1, int pageSize = 50);

    Task<PagedPointRecordsDto> GetAllRecordsAsync(
        long? studentId = null,
        int? sourceType = null,
        string? keyword = null,
        int page = 1,
        int pageSize = 50);

    Task<PointMutationResultDto> AdjustAsync(AdjustPointInput input);

    Task<PointMutationResultDto> RedeemGiftAsync(RedeemGiftInput input);
}
