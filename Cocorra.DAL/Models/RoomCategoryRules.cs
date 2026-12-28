using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using Cocorra.DAL.Enums;

namespace Cocorra.DAL.Models;

public sealed class RoomWithEffectiveCategory
{
    public required Room Room { get; init; }
    public int EffectiveCategoryId { get; init; }
}

public static class RoomCategoryRules
{
    public const int RelationshipsId = (int)RoomCategory.Relationships;
    public const int MentalHealthId = (int)RoomCategory.MentalHealth;
    public const int OthersId = (int)RoomCategory.Others;

    public const int MaxNameLength = 100;
    public const int MinSortOrder = 0;
    public const int MaxSortOrder = 10000;

    // Never edit these seed values in code: admins edit the rows and a changed seed would overwrite them.
    public static readonly DateTime SeededAtUtc = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public static RoomCategoryDefinition[] CreateSeedData() =>
    [
        new()
        {
            Id = RelationshipsId,
            NameAr = "العلاقات",
            NameEn = "Relationships",
            NormalizedNameAr = "العلاقات",
            NormalizedNameEn = "relationships",
            SortOrder = 1,
            IsActive = true,
            CreatedAt = SeededAtUtc,
            UpdatedAt = null
        },
        new()
        {
            Id = MentalHealthId,
            NameAr = "الصحة النفسية",
            NameEn = "Mental Health",
            NormalizedNameAr = "الصحه النفسيه",
            NormalizedNameEn = "mental health",
            SortOrder = 2,
            IsActive = true,
            CreatedAt = SeededAtUtc,
            UpdatedAt = null
        },
        new()
        {
            Id = OthersId,
            NameAr = "أخرى",
            NameEn = "Others",
            NormalizedNameAr = "اخري",
            NormalizedNameEn = "others",
            SortOrder = 3,
            IsActive = true,
            CreatedAt = SeededAtUtc,
            UpdatedAt = null
        }
    ];

    public static readonly IReadOnlyDictionary<int, RoomCategoryDefinition> BuiltInLookup =
        CreateSeedData().ToDictionary(c => c.Id);

    public static bool IsBuiltIn(int categoryId) =>
        categoryId is RelationshipsId or MentalHealthId or OthersId;

    public static RoomCategory ToLegacyCategory(int categoryId) =>
        IsBuiltIn(categoryId) ? (RoomCategory)categoryId : RoomCategory.Others;

    public static RoomCategoryDefinition GetBuiltInFallback(int categoryId) =>
        BuiltInLookup.TryGetValue(categoryId, out var builtIn) ? builtIn : BuiltInLookup[OthersId];

    /// <summary>
    /// Resolves the effective category id in memory; handles rows with NULL CategoryId
    /// written before this migration or after a rollback.
    /// </summary>
    public static int EffectiveId(int? categoryId, RoomCategory legacyCategory) =>
        categoryId ?? (legacyCategory is RoomCategory.Relationships or RoomCategory.MentalHealth or RoomCategory.Others
            ? (int)legacyCategory
            : OthersId);

    public static int EffectiveId(Room room) => EffectiveId(room.CategoryId, room.Category);

    /// <summary>
    /// Query-translatable equivalent of <see cref="EffectiveId(Room)"/> for SQL Server and SQLite.
    /// </summary>
    public static readonly Expression<Func<Room, int>> EffectiveIdExpression = r =>
        r.CategoryId ?? (r.Category == RoomCategory.Relationships
            || r.Category == RoomCategory.MentalHealth
            || r.Category == RoomCategory.Others
                ? (int)r.Category
                : OthersId);

    private static readonly Expression<Func<Room, RoomWithEffectiveCategory>> WithEffectiveCategoryExpression =
        BuildWithEffectiveCategoryExpression();

    public static IQueryable<Room> WhereEffectiveCategoryId(this IQueryable<Room> rooms, int categoryId)
    {
        Expression<Func<int>> target = () => categoryId;
        var predicate = Expression.Lambda<Func<Room, bool>>(
            Expression.Equal(EffectiveIdExpression.Body, target.Body),
            EffectiveIdExpression.Parameters);
        return rooms.Where(predicate);
    }

    public static IQueryable<RoomWithEffectiveCategory> WithEffectiveCategory(this IQueryable<Room> rooms) =>
        rooms.Select(WithEffectiveCategoryExpression);

    private static Expression<Func<Room, RoomWithEffectiveCategory>> BuildWithEffectiveCategoryExpression()
    {
        var param = EffectiveIdExpression.Parameters[0];
        var bindings = new MemberBinding[]
        {
            Expression.Bind(
                typeof(RoomWithEffectiveCategory).GetProperty(nameof(RoomWithEffectiveCategory.Room))!,
                param),
            Expression.Bind(
                typeof(RoomWithEffectiveCategory).GetProperty(nameof(RoomWithEffectiveCategory.EffectiveCategoryId))!,
                EffectiveIdExpression.Body)
        };
        return Expression.Lambda<Func<Room, RoomWithEffectiveCategory>>(
            Expression.MemberInit(Expression.New(typeof(RoomWithEffectiveCategory)), bindings),
            param);
    }
}
