using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Cocorra.BLL.Base;
using Cocorra.BLL.Services.AuditLogs;
using Cocorra.BLL.Services.ContentModeration;
using Cocorra.DAL.DTOS.RoomCategoryDto;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.RoomCategoryRepository;
using Microsoft.EntityFrameworkCore;

namespace Cocorra.BLL.Services.RoomCategoryService;

public sealed class RoomCategoryService : ResponseHandler, IRoomCategoryService
{
    private const string CategoryNotFoundMessage = "Room category not found.";
    private const string CategoryNameExistsMessage = "A room category with this Arabic or English name already exists.";
    private const string CategoryInUseMessage = "Cannot delete a room category that is used by existing rooms.";

    private readonly IRoomCategoryRepository _categoryRepo;
    private readonly IAuditLogService _auditLog;
    private readonly TimeProvider _time;

    public RoomCategoryService(
        IRoomCategoryRepository categoryRepo,
        IAuditLogService auditLog,
        TimeProvider time)
    {
        _categoryRepo = categoryRepo;
        _auditLog = auditLog;
        _time = time;
    }

    public async Task<Response<IReadOnlyList<RoomCategoryDto>>> GetActiveAsync()
    {
        var categories = await _categoryRepo.GetActiveOrderedAsync();
        var items = categories.Select(ToPublicDto).ToList();
        return Success<IReadOnlyList<RoomCategoryDto>>(items);
    }

    public async Task<Response<IReadOnlyList<AdminRoomCategoryDto>>> GetAllForAdminAsync()
    {
        var categories = await _categoryRepo.GetAllOrderedAsync();
        var countsByCategoryId = await _categoryRepo.GetRoomCountsByEffectiveCategoryAsync();
        var items = categories
            .Select(category => ToAdminDto(
                category,
                countsByCategoryId.TryGetValue(category.Id, out var count) ? count : 0))
            .ToList();

        return Success<IReadOnlyList<AdminRoomCategoryDto>>(items);
    }

    public async Task<Response<AdminRoomCategoryDto>> CreateAsync(CreateRoomCategoryDto dto, StaffActor actor)
    {
        var (validated, validationError) = ValidateCreate(dto);
        if (validated is null)
            return ValidationBadRequest<AdminRoomCategoryDto>(validationError!);

        if (await _categoryRepo.ExistsWithNormalizedNameAsync(validated.NormalizedNameAr, validated.NormalizedNameEn))
            return NameExistsConflict<AdminRoomCategoryDto>();

        var sortOrder = validated.SortOrder
            ?? Math.Min(await _categoryRepo.GetMaxSortOrderAsync() + 1, RoomCategoryRules.MaxSortOrder);
        var category = new RoomCategoryDefinition
        {
            NameAr = validated.NameAr,
            NameEn = validated.NameEn,
            NormalizedNameAr = validated.NormalizedNameAr,
            NormalizedNameEn = validated.NormalizedNameEn,
            SortOrder = sortOrder,
            IsActive = true,
            CreatedAt = _time.GetUtcNow().UtcDateTime
        };

        try
        {
            await _categoryRepo.AddAsync(category);
        }
        catch (DbUpdateException ex) when (DbConstraintChecks.IsUniqueViolation(ex))
        {
            return NameExistsConflict<AdminRoomCategoryDto>();
        }

        await RecordAuditAsync(
            actor,
            category,
            new CategoryAuditChange(
                AuditActions.RoomCategoryCreated,
                OldValues: null,
                NewValues: BuildAuditSnapshot(category),
                FromState: null,
                ToState: "Active"));

        return Created(ToAdminDto(category, roomCount: 0));
    }

    public async Task<Response<AdminRoomCategoryDto>> UpdateAsync(int id, UpdateRoomCategoryDto dto, StaffActor actor)
    {
        var (validated, validationError) = ValidateUpdate(dto);
        if (validated is null)
            return ValidationBadRequest<AdminRoomCategoryDto>(validationError!);

        if (id <= 0)
            return CategoryNotFound<AdminRoomCategoryDto>();

        var category = await _categoryRepo.GetByIdAsync(id);
        if (category is null)
            return CategoryNotFound<AdminRoomCategoryDto>();

        if (RoomCategoryRules.IsBuiltIn(category.Id) && !validated.IsActive)
            return Conflict<AdminRoomCategoryDto>("Built-in room categories cannot be deactivated.")
                .WithErrorCode(ErrorCodes.CategoryBuiltIn);

        if (await _categoryRepo.ExistsWithNormalizedNameAsync(validated.NormalizedNameAr, validated.NormalizedNameEn, excludeId: category.Id))
            return NameExistsConflict<AdminRoomCategoryDto>();

        var oldValues = BuildAuditSnapshot(category);
        var fromState = category.IsActive ? "Active" : "Inactive";
        ApplyUpdate(category, validated, _time.GetUtcNow().UtcDateTime);

        try
        {
            await _categoryRepo.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            // Another admin deleted the category after it was loaded here.
            return CategoryNotFound<AdminRoomCategoryDto>();
        }
        catch (DbUpdateException ex) when (DbConstraintChecks.IsUniqueViolation(ex))
        {
            return NameExistsConflict<AdminRoomCategoryDto>();
        }

        await RecordAuditAsync(
            actor,
            category,
            new CategoryAuditChange(
                AuditActions.RoomCategoryUpdated,
                oldValues,
                NewValues: BuildAuditSnapshot(category),
                fromState,
                ToState: category.IsActive ? "Active" : "Inactive"));

        var roomCount = await _categoryRepo.GetRoomCountAsync(category.Id);
        return Success(ToAdminDto(category, roomCount));
    }

    public async Task<Response<string>> DeleteAsync(int id, StaffActor actor)
    {
        if (id <= 0)
            return CategoryNotFound<string>();

        var category = await _categoryRepo.GetByIdAsync(id);
        if (category is null)
            return CategoryNotFound<string>();

        if (RoomCategoryRules.IsBuiltIn(category.Id))
            return Conflict<string>("Built-in room categories cannot be deleted.")
                .WithErrorCode(ErrorCodes.CategoryBuiltIn);

        if (await _categoryRepo.HasRoomsAsync(category.Id))
            return CategoryInUseConflict();

        var oldValues = BuildAuditSnapshot(category);
        var fromState = category.IsActive ? "Active" : "Inactive";

        try
        {
            await _categoryRepo.DeleteAsync(category);
        }
        catch (DbUpdateConcurrencyException)
        {
            return CategoryNotFound<string>();
        }
        catch (DbUpdateException ex) when (DbConstraintChecks.IsForeignKeyViolation(ex))
        {
            return CategoryInUseConflict();
        }

        await RecordAuditAsync(
            actor,
            category,
            new CategoryAuditChange(
                AuditActions.RoomCategoryDeleted,
                oldValues,
                NewValues: null,
                fromState,
                ToState: "Deleted"));

        return Success("Room category deleted.");
    }

    private Response<T> ValidationBadRequest<T>(string message) =>
        BadRequest<T>(message).WithErrorCode(ErrorCodes.ValidationFailed);

    private Response<T> CategoryNotFound<T>() =>
        NotFound<T>(CategoryNotFoundMessage).WithErrorCode(ErrorCodes.CategoryNotFound);

    private Response<T> NameExistsConflict<T>() =>
        Conflict<T>(CategoryNameExistsMessage).WithErrorCode(ErrorCodes.CategoryNameExists);

    private Response<string> CategoryInUseConflict() =>
        Conflict<string>(CategoryInUseMessage).WithErrorCode(ErrorCodes.CategoryInUse);

    private static (ValidatedCreate? Input, string? Error) ValidateCreate(CreateRoomCategoryDto dto)
    {
        var (names, error) = ValidateNames(dto.NameAr, dto.NameEn);
        if (names is null)
            return (null, error);

        if (dto.SortOrder.HasValue && !IsSortOrderValid(dto.SortOrder.Value))
            return (null, SortOrderErrorMessage());

        return (new ValidatedCreate(names.NameAr, names.NameEn, names.NormalizedNameAr, names.NormalizedNameEn, dto.SortOrder), null);
    }

    private static (ValidatedUpdate? Input, string? Error) ValidateUpdate(UpdateRoomCategoryDto dto)
    {
        var (names, error) = ValidateNames(dto.NameAr, dto.NameEn);
        if (names is null)
            return (null, error);

        if (!dto.SortOrder.HasValue || !IsSortOrderValid(dto.SortOrder.Value))
            return (null, SortOrderErrorMessage());

        if (!dto.IsActive.HasValue)
            return (null, "IsActive is required.");

        return (new ValidatedUpdate(
            names.NameAr,
            names.NameEn,
            names.NormalizedNameAr,
            names.NormalizedNameEn,
            dto.SortOrder.Value,
            dto.IsActive.Value), null);
    }

    private static void ApplyUpdate(RoomCategoryDefinition category, ValidatedUpdate input, DateTime updatedAt)
    {
        category.NameAr = input.NameAr;
        category.NameEn = input.NameEn;
        category.NormalizedNameAr = input.NormalizedNameAr;
        category.NormalizedNameEn = input.NormalizedNameEn;
        category.SortOrder = input.SortOrder;
        category.IsActive = input.IsActive;
        category.UpdatedAt = updatedAt;
    }

    private static (ValidatedNames? Names, string? Error) ValidateNames(string? rawNameAr, string? rawNameEn)
    {
        var nameAr = (rawNameAr ?? string.Empty).Trim();
        var nameEn = (rawNameEn ?? string.Empty).Trim();
        var normalizedNameAr = TextNormalizer.NormalizeTerm(nameAr);
        var normalizedNameEn = TextNormalizer.NormalizeTerm(nameEn);

        if (string.IsNullOrEmpty(normalizedNameAr))
            return (null, "Arabic name must contain at least one valid character.");

        if (string.IsNullOrEmpty(normalizedNameEn))
            return (null, "English name must contain at least one valid character.");

        if (nameAr.Length > RoomCategoryRules.MaxNameLength || normalizedNameAr.Length > RoomCategoryRules.MaxNameLength)
            return (null, $"Arabic name must not exceed {RoomCategoryRules.MaxNameLength} characters.");

        if (nameEn.Length > RoomCategoryRules.MaxNameLength || normalizedNameEn.Length > RoomCategoryRules.MaxNameLength)
            return (null, $"English name must not exceed {RoomCategoryRules.MaxNameLength} characters.");

        return (new ValidatedNames(nameAr, nameEn, normalizedNameAr, normalizedNameEn), null);
    }

    private static bool IsSortOrderValid(int sortOrder) =>
        sortOrder is >= RoomCategoryRules.MinSortOrder and <= RoomCategoryRules.MaxSortOrder;

    private static string SortOrderErrorMessage() =>
        $"Sort order must be between {RoomCategoryRules.MinSortOrder} and {RoomCategoryRules.MaxSortOrder}.";

    private static RoomCategoryDto ToPublicDto(RoomCategoryDefinition category) => new()
    {
        Id = category.Id,
        NameAr = category.NameAr,
        NameEn = category.NameEn,
        SortOrder = category.SortOrder
    };

    private static AdminRoomCategoryDto ToAdminDto(RoomCategoryDefinition category, int roomCount) => new()
    {
        Id = category.Id,
        NameAr = category.NameAr,
        NameEn = category.NameEn,
        SortOrder = category.SortOrder,
        IsActive = category.IsActive,
        IsBuiltIn = RoomCategoryRules.IsBuiltIn(category.Id),
        RoomCount = roomCount,
        CreatedAt = category.CreatedAt,
        UpdatedAt = category.UpdatedAt
    };

    private static object BuildAuditSnapshot(RoomCategoryDefinition category) => new
    {
        nameAr = category.NameAr,
        nameEn = category.NameEn,
        sortOrder = category.SortOrder,
        isActive = category.IsActive
    };

    private Task RecordAuditAsync(
        StaffActor actor,
        RoomCategoryDefinition category,
        CategoryAuditChange change) =>
        _auditLog.RecordAsync(new AuditEntry(
            change.Action,
            actor.UserId,
            null,
            category.NameEn,
            new { oldValues = change.OldValues, newValues = change.NewValues })
        {
            Category = AuditCategories.Room,
            EntityType = AuditEntityTypes.RoomCategory,
            EntityId = category.Id.ToString(),
            FromState = change.FromState,
            ToState = change.ToState,
            ActorRole = actor.Roles
        });

    private sealed record CategoryAuditChange(
        string Action,
        object? OldValues,
        object? NewValues,
        string? FromState,
        string ToState);

    private sealed record ValidatedNames(
        string NameAr,
        string NameEn,
        string NormalizedNameAr,
        string NormalizedNameEn);

    private sealed record ValidatedCreate(
        string NameAr,
        string NameEn,
        string NormalizedNameAr,
        string NormalizedNameEn,
        int? SortOrder);

    private sealed record ValidatedUpdate(
        string NameAr,
        string NameEn,
        string NormalizedNameAr,
        string NormalizedNameEn,
        int SortOrder,
        bool IsActive);
}
