using System;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using Cocorra.DAL.Models;
using Cocorra.DAL.DTOS;
using Cocorra.DAL.DTOS.RecycleBinDto;
using Cocorra.DAL.Enums;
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

        public static IQueryable<T> FilterDeletions<T>(this IQueryable<T> rows, RecycleBinQueryDto? filters)
            where T : class, ISoftDeletable
        {
            if (filters?.DeletedById is Guid actor) rows = rows.Where(x => x.DeletedById == actor);
            if (filters?.From is DateTime from) rows = rows.Where(x => x.DeletedAt >= from);
            if (filters?.To is DateTime to) rows = rows.Where(x => x.DeletedAt < to);
            return rows;
        }

        public static IQueryable<T> DeletedPage<T, TKey>(
            this IQueryable<T> rows, Expression<Func<T, TKey>> idSelector, int pageNumber, int pageSize,
            RecycleBinQueryDto? filters) where T : class, ISoftDeletable =>
            rows.OrderPage(x => x.DeletedAt, idSelector, filters?.SortDir ?? SortDirection.Desc)
                .Skip((pageNumber - 1) * pageSize)
                .Take(pageSize);
    }
}
