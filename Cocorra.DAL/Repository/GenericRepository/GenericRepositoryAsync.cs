using Cocorra.DAL.Data;
using Cocorra.DAL.Models;
using Microsoft.EntityFrameworkCore;

namespace Cocorra.DAL.Repository.GenericRepository;

public class GenericRepositoryAsync<T> : IGenericRepositoryAsync<T> where T : BaseEntity
{
    #region Vars / Props

    protected readonly AppDbContext _dbContext;

    #endregion

    #region Constructor(s)
    public GenericRepositoryAsync(AppDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    #endregion

    #region Actions

    public virtual async Task<T?> GetByIdAsync(Guid id)
    {
        return await _dbContext.Set<T>().FindAsync(id);
    }

    public IQueryable<T> GetTableNoTracking()
    {
        // دي شغالة تمام لأن الـ Global Query Filter في الـ DbContext بيطبق عليها تلقائي
        return _dbContext.Set<T>().AsNoTracking().AsQueryable();
    }

    public IQueryable<T> GetTableAsTracking()
    {
        // ودي كمان شغالة تمام
        return _dbContext.Set<T>().AsQueryable();
    }

    public virtual async Task AddRangeAsync(ICollection<T> entities)
    {
        await _dbContext.Set<T>().AddRangeAsync(entities);
        await _dbContext.SaveChangesAsync();
    }

    public virtual async Task<T> AddAsync(T entity)
    {
        await _dbContext.Set<T>().AddAsync(entity);
        await _dbContext.SaveChangesAsync();
        return entity;
    }

    public virtual async Task UpdateAsync(T entity)
    {
        _dbContext.Set<T>().Update(entity);
        await _dbContext.SaveChangesAsync();
    }

    // 👇 ملاحظة بخصوص الحذف:
    // بما إنك عدلت الـ SaveChanges في الـ DbContext عشان تحول الحذف لـ Soft Delete
    // فتقدر تسيب الكود ده زي ما هو (Remove)، والـ Context هيحوله لـ Update IsDeleted=true
    public virtual async Task DeleteAsync(T entity)
    {
        _dbContext.Set<T>().Remove(entity);
        await _dbContext.SaveChangesAsync();
    }

    public virtual async Task DeleteRangeAsync(ICollection<T> entities)
    {
        _dbContext.Set<T>().RemoveRange(entities);
        await _dbContext.SaveChangesAsync();
    }

    public async Task SaveChangesAsync()
    {
        await _dbContext.SaveChangesAsync();
    }

    public async Task<TResult> ExecuteInTransactionAsync<TResult>(Func<Task<(bool Commit, TResult Result)>> work)
    {
        // EnableRetryOnFailure is on in production, and the retrying strategy refuses a
        // user-initiated transaction unless the whole unit runs through it.
        var strategy = _dbContext.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            await using var transaction = await _dbContext.Database.BeginTransactionAsync();
            try
            {
                var (commit, result) = await work();
                if (commit)
                {
                    await transaction.CommitAsync();
                }
                else
                {
                    await transaction.RollbackAsync();
                    _dbContext.ChangeTracker.Clear();
                }
                return result;
            }
            catch
            {
                // Also covers a retry by the execution strategy: it must not start over
                // with entities still tracked from the attempt that was rolled back.
                _dbContext.ChangeTracker.Clear();
                throw;
            }
        });
    }

    public virtual async Task UpdateRangeAsync(ICollection<T> entities)
    {
        _dbContext.Set<T>().UpdateRange(entities);
        await _dbContext.SaveChangesAsync();
    }
    #endregion

}
