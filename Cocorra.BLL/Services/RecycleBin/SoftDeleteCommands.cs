using System;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using Cocorra.DAL.Models;
using Microsoft.EntityFrameworkCore;

namespace Cocorra.BLL.Services.RecycleBin
{
    internal static class SoftDeleteCommands
    {
        // Single statements guarded by IsDeleted: after a concurrent restore, a racing purge affects
        // zero rows instead of deleting the now-live row.
        public static Task<int> RestoreAsync<T>(IQueryable<T> rows) where T : class, ISoftDeletable =>
            rows.Where(x => x.IsDeleted).ExecuteUpdateAsync(s => s
                .SetProperty(x => x.IsDeleted, false)
                .SetProperty(x => x.DeletedAt, (DateTime?)null)
                .SetProperty(x => x.DeletedById, (Guid?)null)
                .SetProperty(x => x.DeleteReason, (string?)null));

        public static Task<int> PurgeAsync<T>(IQueryable<T> rows) where T : class, ISoftDeletable =>
            rows.Where(x => x.IsDeleted).ExecuteDeleteAsync();

        /// <summary>The Recycle Bin order: newest deletion first, ties broken by id.</summary>
        public static IQueryable<T> NewestDeletedPage<T, TKey>(
            this IQueryable<T> rows, Expression<Func<T, TKey>> idSelector, int pageNumber, int pageSize)
            where T : class, ISoftDeletable =>
            rows.OrderByDescending(x => x.DeletedAt)
                .ThenByDescending(idSelector)
                .Skip((pageNumber - 1) * pageSize)
                .Take(pageSize);
    }
}
