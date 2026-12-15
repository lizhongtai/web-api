using System.Linq.Expressions;
using SqlSugar;

namespace web_core_V2.Core.Infrastructure.Repositories;

/// <summary>
/// 通用泛型仓储接口：统一收口单表查询与持久化操作，隔离业务层对 ISqlSugarClient 的直接依赖。
/// </summary>
public interface IRepository<T> where T : class, new()
{
    /// <summary>获取可组合查询（自动应用全局软删除等过滤器）</summary>
    ISugarQueryable<T> AsQueryable();

    /// <summary><see cref="AsQueryable"/> 的简写别名</summary>
    ISugarQueryable<T> Query();

    Task<T?> GetByIdAsync(long id, CancellationToken cancellationToken = default);

    Task<T?> FirstOrDefaultAsync(Expression<Func<T, bool>> predicate, CancellationToken cancellationToken = default);

    Task<List<T>> GetListAsync(Expression<Func<T, bool>>? predicate = null, CancellationToken cancellationToken = default);

    Task<bool> AnyAsync(Expression<Func<T, bool>> predicate, CancellationToken cancellationToken = default);

    Task<int> CountAsync(Expression<Func<T, bool>>? predicate = null, CancellationToken cancellationToken = default);

    Task<int> InsertAsync(T entity, CancellationToken cancellationToken = default);

    Task<int> InsertRangeAsync(List<T> entities, CancellationToken cancellationToken = default);

    Task<long> InsertReturnIdentityAsync(T entity, CancellationToken cancellationToken = default);

    Task<int> UpdateAsync(T entity, CancellationToken cancellationToken = default);

    Task<int> DeleteAsync(Expression<Func<T, bool>> predicate, CancellationToken cancellationToken = default);

    IInsertable<T> Insertable(T entity);

    IInsertable<T> Insertable(List<T> entities);

    IInsertable<T> Insertable(T[] entities);

    IUpdateable<T> Updateable();

    IUpdateable<T> Updateable(T entity);

    IUpdateable<T> Updateable(List<T> entities);

    IUpdateable<T> Updateable(T[] entities);

    IDeleteable<T> Deleteable();

    /// <summary>获取底层 SqlSugar 客户端（用于跨表事务等高级操作）</summary>
    ISqlSugarClient AsSugarClient();
}
