namespace Cocorra.DAL.Repository.GenericRepository;

public interface IGenericRepositoryAsync<T> where T : class
{
    Task DeleteRangeAsync(ICollection<T> entities);
    Task<T?> GetByIdAsync(Guid id);
    Task SaveChangesAsync();

    /// <summary>
    /// Runs <paramref name="work"/> inside a database transaction under the context's
    /// execution strategy, committing only when it returns Commit = true. On rollback the
    /// change tracker is cleared so nothing the work loaded outlives the undone writes.
    /// </summary>
    Task<TResult> ExecuteInTransactionAsync<TResult>(Func<Task<(bool Commit, TResult Result)>> work);

    IQueryable<T> GetTableNoTracking();
    IQueryable<T> GetTableAsTracking();
    Task<T> AddAsync(T entity);
    Task AddRangeAsync(ICollection<T> entities);
    Task UpdateAsync(T entity);
    Task UpdateRangeAsync(ICollection<T> entities);
    Task DeleteAsync(T entity);
}
