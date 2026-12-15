using System.Linq.Expressions;
using SqlSugar;

namespace web_core_V2.Core.Infrastructure.Repositories;

/// <summary>
/// 基于 SqlSugar 的泛型仓储实现。业务层通过 DI 注入 <see cref="IRepository{T}"/> 使用，不再直接依赖 ISqlSugarClient。
/// </summary>
public class SqlSugarRepository<T>(ISqlSugarClient db) : IRepository<T> where T : class, new()
{
    protected ISqlSugarClient Db { get; } = db;

    public ISugarQueryable<T> AsQueryable() => Db.Queryable<T>();

    public ISugarQueryable<T> Query() => Db.Queryable<T>();

    public ISqlSugarClient AsSugarClient() => Db;

    public Task<T?> GetByIdAsync(long id, CancellationToken cancellationToken = default)
        => Db.Queryable<T>().InSingleAsync(id)!;

    public async Task<T?> FirstOrDefaultAsync(Expression<Func<T, bool>> predicate, CancellationToken cancellationToken = default)
        => await Db.Queryable<T>().Where(predicate).FirstAsync(cancellationToken);

    public Task<List<T>> GetListAsync(Expression<Func<T, bool>>? predicate = null, CancellationToken cancellationToken = default)
    {
        var query = Db.Queryable<T>();
        if (predicate is not null)
        {
            query = query.Where(predicate);
        }

        return query.ToListAsync(cancellationToken);
    }

    public Task<bool> AnyAsync(Expression<Func<T, bool>> predicate, CancellationToken cancellationToken = default)
        => Db.Queryable<T>().Where(predicate).AnyAsync(cancellationToken);

    public Task<int> CountAsync(Expression<Func<T, bool>>? predicate = null, CancellationToken cancellationToken = default)
    {
        var query = Db.Queryable<T>();
        if (predicate is not null)
        {
            query = query.Where(predicate);
        }

        return query.CountAsync(cancellationToken);
    }

    public Task<int> InsertAsync(T entity, CancellationToken cancellationToken = default)
        => Db.Insertable(entity).ExecuteCommandAsync(cancellationToken);

    public Task<int> InsertRangeAsync(List<T> entities, CancellationToken cancellationToken = default)
        => entities.Count == 0
            ? Task.FromResult(0)
            : Db.Insertable(entities).ExecuteCommandAsync(cancellationToken);

    public Task<long> InsertReturnIdentityAsync(T entity, CancellationToken cancellationToken = default)
        => Db.Insertable(entity).ExecuteReturnBigIdentityAsync(cancellationToken);

    public Task<int> UpdateAsync(T entity, CancellationToken cancellationToken = default)
        => Db.Updateable(entity).ExecuteCommandAsync(cancellationToken);

    public Task<int> DeleteAsync(Expression<Func<T, bool>> predicate, CancellationToken cancellationToken = default)
        => Db.Deleteable<T>().Where(predicate).ExecuteCommandAsync(cancellationToken);

    public IInsertable<T> Insertable(T entity) => Db.Insertable(entity);

    public IInsertable<T> Insertable(List<T> entities) => Db.Insertable(entities);

    public IInsertable<T> Insertable(T[] entities) => Db.Insertable(entities);

    public IUpdateable<T> Updateable() => Db.Updateable<T>();

    public IUpdateable<T> Updateable(T entity) => Db.Updateable(entity);

    public IUpdateable<T> Updateable(List<T> entities) => Db.Updateable(entities);

    public IUpdateable<T> Updateable(T[] entities) => Db.Updateable(entities);

    public IDeleteable<T> Deleteable() => Db.Deleteable<T>();
}
