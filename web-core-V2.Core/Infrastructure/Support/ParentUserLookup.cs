using web_core_V2.Core.Domain.Entities;
using web_core_V2.Core.Domain.Enums;
using web_core_V2.Core.Infrastructure.Repositories;

namespace web_core_V2.Core.Infrastructure.Support;

/// <summary>
/// 学生 → 绑定父母 UserId 的统一查询出口（显式注入 IRepository&lt;ParentStudent&gt;）。
/// </summary>
public sealed class ParentUserLookup
{
    private readonly IRepository<ParentStudent> _parentStudents;

    public ParentUserLookup(IRepository<ParentStudent> parentStudents)
    {
        _parentStudents = parentStudents;
    }

    public async Task<List<long>> GetParentUserIdsAsync(long studentId)
    {
        var map = await GetParentUserIdsAsync([studentId]);
        return map.GetValueOrDefault(studentId, []);
    }

    public async Task<Dictionary<long, List<long>>> GetParentUserIdsAsync(IEnumerable<long> studentIds)
    {
        var ids = studentIds.Distinct().ToList();
        if (ids.Count == 0)
        {
            return [];
        }

        var rows = await _parentStudents.AsQueryable()
            .InnerJoin<Parent>((ps, p) => ps.ParentId == p.Id)
            .Where((ps, p) => ids.Contains(ps.StudentId) &&
                              ps.TenantId == p.TenantId &&
                              ps.IsDeleted == false && ps.Status == (int)CommonStatus.Enabled &&
                              p.IsDeleted == false)
            .Select((ps, p) => new { ps.StudentId, p.UserId })
            .ToListAsync();

        return rows
            .GroupBy(x => x.StudentId)
            .ToDictionary(g => g.Key, g => g.Select(x => x.UserId).Distinct().ToList());
    }
}
