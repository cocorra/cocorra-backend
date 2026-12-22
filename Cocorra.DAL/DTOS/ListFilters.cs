using Cocorra.DAL.Enums;
using System.Linq.Expressions;

namespace Cocorra.DAL.DTOS;

public class ListFilters
{
    public string? Search { get; set; }
    public DateTime? From { get; set; }
    public DateTime? To { get; set; }
    public string? SortBy { get; set; }
    public SortDirection? SortDir { get; set; }
}

public sealed class AccountFilters : ListFilters
{
    public int PageNumber { get; set; } = 1;
    public int? PageSize { get; set; }
    public UserStatus? Status { get; set; }
    public string? Role { get; set; }
    public bool? HasVoice { get; set; }
    public bool IncludeReRecord { get; set; }
}

public sealed class ReportFilters : ListFilters
{
    public ReportSource? Source { get; set; }
    public string? TargetType { get; set; }
}

public sealed class TextRoomFilters : ListFilters
{
    public TextRoomStatus? Status { get; set; }
    public bool? Enabled { get; set; }
    public bool? AlwaysOn { get; set; }
    public int PageNumber { get; set; } = 1;
    public int? PageSize { get; set; }
}

public static class ListOrdering
{
    public static IOrderedQueryable<T> OrderPage<T, TKey, TId>(this IQueryable<T> rows,
        Expression<Func<T, TKey>> key, Expression<Func<T, TId>> id, SortDirection direction) =>
        direction == SortDirection.Asc
            ? rows.OrderBy(key).ThenBy(id)
            : rows.OrderByDescending(key).ThenByDescending(id);
}
