using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using Cocorra.BLL.Base;
using Cocorra.BLL.Services.AuditLogs;
using Cocorra.BLL.Services.ContentModeration;
using Cocorra.BLL.Services.RoomCategoryService;
using Cocorra.DAL.Data;
using Cocorra.DAL.DTOS.RoomCategoryDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.AuditLogRepository;
using Cocorra.DAL.Repository.RoomCategoryRepository;
using Cocorra.Tests.Helpers;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Cocorra.Tests.RoomCategories;

public sealed class RoomCategoryServiceTests : IDisposable
{
    private readonly SqliteTestHost _host = new();
    private readonly FixedTimeProvider _time = new(new DateTimeOffset(2026, 12, 28, 12, 0, 0, TimeSpan.Zero));
    private readonly StaffActor _admin = new(Guid.NewGuid(), IsAdmin: true, Roles: AppRoles.Admin);

    public void Dispose() => _host.Dispose();

    private (IServiceScope Scope, AppDbContext Db, RoomCategoryService Service) CreateHarness(TimeProvider? time = null)
    {
        var scope = _host.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var auditLog = new AuditLogService(
            new AuditLogRepository(db),
            Mock.Of<IHttpContextAccessor>(),
            NullLogger<AuditLogService>.Instance);
        var service = new RoomCategoryService(new RoomCategoryRepository(db), auditLog, time ?? _time);
        return (scope, db, service);
    }

    private async Task<ApplicationUser> SeedHostAsync(AppDbContext db)
    {
        var id = Guid.NewGuid();
        var user = new ApplicationUser
        {
            Id = id,
            UserName = $"host-{id:N}",
            Email = $"host-{id:N}@cocorra.test",
            FirstName = "Host",
            LastName = "User",
            Status = UserStatus.Active
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user;
    }

    private async Task<List<AuditLog>> ReadAuditsAsync()
    {
        using var scope = _host.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.AuditLogs.AsNoTracking().OrderBy(a => a.Id).ToListAsync();
    }

    [Fact]
    public void SeedData_NormalizedConstantsMatchTextNormalizerAndEnsureCreatedSeedsBuiltIns()
    {
        var seeded = RoomCategoryRules.CreateSeedData();
        Assert.Equal(3, seeded.Length);

        foreach (var item in seeded)
        {
            Assert.Equal(TextNormalizer.NormalizeTerm(item.NameAr), item.NormalizedNameAr);
            Assert.Equal(TextNormalizer.NormalizeTerm(item.NameEn), item.NormalizedNameEn);
            Assert.Equal(RoomCategoryRules.SeededAtUtc, item.CreatedAt);
            Assert.True(item.IsActive);
        }

        using var scope = _host.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var persisted = db.RoomCategories.AsNoTracking().OrderBy(c => c.Id).ToList();
        Assert.Equal(new[] { 1, 2, 3 }, persisted.Select(c => c.Id).ToArray());
        Assert.Equal(new[] { "Relationships", "Mental Health", "Others" }, persisted.Select(c => c.NameEn).ToArray());
        Assert.Equal(new[] { "العلاقات", "الصحة النفسية", "أخرى" }, persisted.Select(c => c.NameAr).ToArray());
    }

    [Fact]
    public void AppDbContext_RoomEntity_HasCategoryIdForeignKeyAndNoShadowCategoryColumn()
    {
        using var scope = _host.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var roomEntity = db.Model.FindEntityType(typeof(Room))!;

        var categoryIdProp = roomEntity.FindProperty(nameof(Room.CategoryId));
        Assert.NotNull(categoryIdProp);
        Assert.True(categoryIdProp!.IsNullable);

        var shadowCategoryProps = roomEntity.GetProperties()
            .Where(p => p.IsShadowProperty() && p.Name.Contains("Category", StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.Empty(shadowCategoryProps);

        var fk = Assert.Single(roomEntity.GetForeignKeys(), f => f.PrincipalEntityType.ClrType == typeof(RoomCategoryDefinition));
        Assert.Equal(new[] { nameof(Room.CategoryId) }, fk.Properties.Select(p => p.Name).ToArray());
        Assert.Equal(DeleteBehavior.Restrict, fk.DeleteBehavior);
    }

    [Fact]
    public void AuditActions_ContainsAllRoomCategoryActions()
    {
        Assert.Contains(AuditActions.RoomCategoryCreated, AuditActions.All);
        Assert.Contains(AuditActions.RoomCategoryUpdated, AuditActions.All);
        Assert.Contains(AuditActions.RoomCategoryDeleted, AuditActions.All);
    }

    [Fact]
    public async Task CreateAsync_OmittedSortOrderUsesMaxPlusOneTrimsNamesAndAuditsOldAndNewValues()
    {
        var (scope, db, service) = CreateHarness();
        using (scope)
        {
            var first = await service.CreateAsync(
                new CreateRoomCategoryDto { NameAr = "  التربية  ", NameEn = "  Parenting  " },
                _admin);

            Assert.True(first.Succeeded, first.Message);
            Assert.Equal(HttpStatusCode.Created, first.StatusCode);
            Assert.Equal(4, first.Data!.Id);
            Assert.Equal("التربية", first.Data.NameAr);
            Assert.Equal("Parenting", first.Data.NameEn);
            Assert.Equal(4, first.Data.SortOrder);
            Assert.True(first.Data.IsActive);
            Assert.False(first.Data.IsBuiltIn);
            Assert.Equal(0, first.Data.RoomCount);
            Assert.Equal(_time.GetUtcNow().UtcDateTime, first.Data.CreatedAt);
            Assert.Null(first.Data.UpdatedAt);

            var explicitOrder = await service.CreateAsync(
                new CreateRoomCategoryDto { NameAr = "العمل", NameEn = "Career", SortOrder = 25 },
                _admin);
            Assert.True(explicitOrder.Succeeded);
            Assert.Equal(25, explicitOrder.Data!.SortOrder);

            var nextDefault = await service.CreateAsync(
                new CreateRoomCategoryDto { NameAr = "الهوايات", NameEn = "Hobbies" },
                _admin);
            Assert.True(nextDefault.Succeeded);
            Assert.Equal(26, nextDefault.Data!.SortOrder);

            var persisted = await db.RoomCategories.AsNoTracking().SingleAsync(c => c.Id == first.Data.Id);
            Assert.Equal(TextNormalizer.NormalizeTerm("التربية"), persisted.NormalizedNameAr);
            Assert.Equal("parenting", persisted.NormalizedNameEn);
        }

        var audits = await ReadAuditsAsync();
        Assert.Equal(3, audits.Count);
        var createdAudit = audits[0];
        Assert.Equal(AuditActions.RoomCategoryCreated, createdAudit.Action);
        Assert.Equal(AuditCategories.Room, createdAudit.Category);
        Assert.Equal(AuditEntityTypes.RoomCategory, createdAudit.EntityType);
        Assert.Equal("4", createdAudit.EntityId);
        Assert.Equal(_admin.UserId, createdAudit.ActorUserId);

        using var doc = JsonDocument.Parse(createdAudit.DetailsJson!);
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("oldValues").ValueKind);
        var newVals = doc.RootElement.GetProperty("newValues");
        Assert.Equal("التربية", newVals.GetProperty("nameAr").GetString());
        Assert.Equal("Parenting", newVals.GetProperty("nameEn").GetString());
        Assert.Equal(4, newVals.GetProperty("sortOrder").GetInt32());
        Assert.True(newVals.GetProperty("isActive").GetBoolean());
    }

    [Theory]
    [InlineData("اخري", "Unique En One")]
    [InlineData("أُخْرَى", "Unique En Two")]
    [InlineData("أخـرى", "Unique En Three")]
    [InlineData("أخرى\u200B", "Unique En Four")]
    [InlineData("الصحه   النفسيه", "Unique En Five")]
    [InlineData("فئة جديدة", "MENTAL HEALTH")]
    [InlineData("فئة جديدة أخرى", "mental   health")]
    [InlineData("فئة غير مكررة", "Mental\u200B Health")]
    public async Task CreateAsync_DuplicateByNormalizedArabicOrEnglishVariant_ReturnsConflictAndPersistsNothing(
        string nameAr,
        string nameEn)
    {
        var (scope, db, service) = CreateHarness();
        using (scope)
        {
            var result = await service.CreateAsync(
                new CreateRoomCategoryDto { NameAr = nameAr, NameEn = nameEn },
                _admin);

            Assert.False(result.Succeeded);
            Assert.Equal(HttpStatusCode.Conflict, result.StatusCode);
            Assert.Equal(ErrorCodes.CategoryNameExists, result.ErrorCode);
            Assert.Equal(3, await db.RoomCategories.CountAsync());
        }

        Assert.Empty(await ReadAuditsAsync());
    }

    [Fact]
    public async Task CreateAsync_NameLength100AcceptedAnd101Refused()
    {
        var (scope, db, service) = CreateHarness();
        using (scope)
        {
            var maxAr = new string('ب', 100);
            var maxEn = new string('a', 100);
            var accepted = await service.CreateAsync(
                new CreateRoomCategoryDto { NameAr = maxAr, NameEn = maxEn, SortOrder = 0 },
                _admin);

            Assert.True(accepted.Succeeded, accepted.Message);
            Assert.Equal(100, accepted.Data!.NameAr.Length);
            Assert.Equal(100, accepted.Data.NameEn.Length);
            Assert.Equal(0, accepted.Data.SortOrder);

            var maxOrder = await service.CreateAsync(
                new CreateRoomCategoryDto { NameAr = "أقصى ترتيب", NameEn = "Max Order", SortOrder = 10000 },
                _admin);
            Assert.True(maxOrder.Succeeded, maxOrder.Message);
            Assert.Equal(10000, maxOrder.Data!.SortOrder);

            var overAr = await service.CreateAsync(
                new CreateRoomCategoryDto { NameAr = new string('ب', 101), NameEn = "Valid En" },
                _admin);
            var overEn = await service.CreateAsync(
                new CreateRoomCategoryDto { NameAr = "اسم صحيح", NameEn = new string('a', 101) },
                _admin);

            Assert.Equal(HttpStatusCode.BadRequest, overAr.StatusCode);
            Assert.Equal(ErrorCodes.ValidationFailed, overAr.ErrorCode);
            Assert.Equal(HttpStatusCode.BadRequest, overEn.StatusCode);
            Assert.Equal(ErrorCodes.ValidationFailed, overEn.ErrorCode);
            Assert.Equal(5, await db.RoomCategories.CountAsync());
        }
    }

    [Theory]
    [InlineData("", "Valid", null)]
    [InlineData("   \t  ", "Valid", null)]
    [InlineData("\u200B\u200F\uFEFF", "Valid", null)]
    [InlineData("\u064E\u0650\u0640", "Valid", null)]
    [InlineData("صحيح", "", null)]
    [InlineData("صحيح", "   ", null)]
    [InlineData("صحيح", "\u200B\uFEFF", null)]
    [InlineData("صحيح", "Valid", -1)]
    [InlineData("صحيح", "Valid", 10001)]
    public async Task CreateAsync_InvalidNamesOrSortOrder_ReturnsValidationFailedAndWritesNothing(
        string nameAr,
        string nameEn,
        int? sortOrder)
    {
        var (scope, db, service) = CreateHarness();
        using (scope)
        {
            var result = await service.CreateAsync(
                new CreateRoomCategoryDto { NameAr = nameAr, NameEn = nameEn, SortOrder = sortOrder },
                _admin);

            Assert.False(result.Succeeded);
            Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
            Assert.Equal(ErrorCodes.ValidationFailed, result.ErrorCode);
            Assert.Equal(3, await db.RoomCategories.CountAsync());
        }

        Assert.Empty(await ReadAuditsAsync());
    }

    [Fact]
    public async Task UpdateAsync_BuiltInCanBeRenamedAndReorderedKeepingOwnName_ButCannotBeDeactivated()
    {
        var (scope, db, service) = CreateHarness();
        using (scope)
        {
            var deactivate = await service.UpdateAsync(
                RoomCategoryRules.MentalHealthId,
                new UpdateRoomCategoryDto
                {
                    NameAr = "اسم مختلف",
                    NameEn = "Different Name",
                    SortOrder = 99,
                    IsActive = false
                },
                _admin);

            Assert.False(deactivate.Succeeded);
            Assert.Equal(HttpStatusCode.Conflict, deactivate.StatusCode);
            Assert.Equal(ErrorCodes.CategoryBuiltIn, deactivate.ErrorCode);

            var untouched = await db.RoomCategories.AsNoTracking().SingleAsync(c => c.Id == RoomCategoryRules.MentalHealthId);
            Assert.Equal("الصحة النفسية", untouched.NameAr);
            Assert.Equal("Mental Health", untouched.NameEn);
            Assert.Equal(2, untouched.SortOrder);
            Assert.True(untouched.IsActive);
            Assert.Null(untouched.UpdatedAt);

            var renameTime = new FixedTimeProvider(_time.GetUtcNow().AddHours(2));
            var (renameScope, _, renameService) = CreateHarness(renameTime);
            using (renameScope)
            {
                // Keeping the same English name (with different spacing/case) while renaming Arabic must not trigger duplicate.
                var rename = await renameService.UpdateAsync(
                    RoomCategoryRules.MentalHealthId,
                    new UpdateRoomCategoryDto
                    {
                        NameAr = "الصحة النفسية والدعم",
                        NameEn = "Mental  Health",
                        SortOrder = 10,
                        IsActive = true
                    },
                    _admin);

                Assert.True(rename.Succeeded, rename.Message);
                Assert.Equal(HttpStatusCode.OK, rename.StatusCode);
                Assert.Equal("الصحة النفسية والدعم", rename.Data!.NameAr);
                Assert.Equal("Mental  Health", rename.Data.NameEn);
                Assert.Equal(10, rename.Data.SortOrder);
                Assert.True(rename.Data.IsActive);
                Assert.True(rename.Data.IsBuiltIn);
                Assert.Equal(renameTime.GetUtcNow().UtcDateTime, rename.Data.UpdatedAt);

                // Colliding with another built-in's normalized name still returns 409 CATEGORY_NAME_EXISTS.
                var collide = await renameService.UpdateAsync(
                    RoomCategoryRules.MentalHealthId,
                    new UpdateRoomCategoryDto
                    {
                        NameAr = "اخري",
                        NameEn = "Mental Health",
                        SortOrder = 10,
                        IsActive = true
                    },
                    _admin);
                Assert.Equal(HttpStatusCode.Conflict, collide.StatusCode);
                Assert.Equal(ErrorCodes.CategoryNameExists, collide.ErrorCode);
            }
        }

        var audit = Assert.Single(await ReadAuditsAsync());
        Assert.Equal(AuditActions.RoomCategoryUpdated, audit.Action);
        Assert.Equal(AuditCategories.Room, audit.Category);
        Assert.Equal(AuditEntityTypes.RoomCategory, audit.EntityType);
        Assert.Equal("2", audit.EntityId);
        using var doc = JsonDocument.Parse(audit.DetailsJson!);
        Assert.Equal("الصحة النفسية", doc.RootElement.GetProperty("oldValues").GetProperty("nameAr").GetString());
        Assert.Equal(2, doc.RootElement.GetProperty("oldValues").GetProperty("sortOrder").GetInt32());
        Assert.Equal("الصحة النفسية والدعم", doc.RootElement.GetProperty("newValues").GetProperty("nameAr").GetString());
        Assert.Equal(10, doc.RootElement.GetProperty("newValues").GetProperty("sortOrder").GetInt32());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task DeleteAsync_BuiltInCategory_ReturnsCategoryBuiltInAndLeavesRowUntouched(int builtInId)
    {
        var (scope, db, service) = CreateHarness();
        using (scope)
        {
            var result = await service.DeleteAsync(builtInId, _admin);

            Assert.False(result.Succeeded);
            Assert.Equal(HttpStatusCode.Conflict, result.StatusCode);
            Assert.Equal(ErrorCodes.CategoryBuiltIn, result.ErrorCode);
            Assert.True(await db.RoomCategories.AnyAsync(c => c.Id == builtInId));
        }

        Assert.Empty(await ReadAuditsAsync());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-42)]
    [InlineData(999)]
    public async Task UpdateAndDelete_UnknownZeroOrNegativeId_ReturnsCategoryNotFound(int invalidId)
    {
        var (scope, _, service) = CreateHarness();
        using (scope)
        {
            var update = await service.UpdateAsync(
                invalidId,
                new UpdateRoomCategoryDto { NameAr = "جديد", NameEn = "New", SortOrder = 5, IsActive = true },
                _admin);
            var delete = await service.DeleteAsync(invalidId, _admin);

            Assert.Equal(HttpStatusCode.NotFound, update.StatusCode);
            Assert.Equal(ErrorCodes.CategoryNotFound, update.ErrorCode);
            Assert.Equal(HttpStatusCode.NotFound, delete.StatusCode);
            Assert.Equal(ErrorCodes.CategoryNotFound, delete.ErrorCode);
        }

        Assert.Empty(await ReadAuditsAsync());
    }

    [Fact]
    public async Task UpdateAsync_MissingRequiredSortOrderOrIsActive_ReturnsValidationFailed()
    {
        var dtoMissingBoth = new UpdateRoomCategoryDto { NameAr = "جديد", NameEn = "New", SortOrder = null, IsActive = null };
        var validationResults = new List<ValidationResult>();
        Assert.False(Validator.TryValidateObject(dtoMissingBoth, new ValidationContext(dtoMissingBoth), validationResults, validateAllProperties: true));
        Assert.Contains(validationResults, r => r.MemberNames.Contains(nameof(UpdateRoomCategoryDto.SortOrder)));
        Assert.Contains(validationResults, r => r.MemberNames.Contains(nameof(UpdateRoomCategoryDto.IsActive)));

        var (scope, _, service) = CreateHarness();
        using (scope)
        {
            var missingOrder = await service.UpdateAsync(
                1,
                new UpdateRoomCategoryDto { NameAr = "العلاقات", NameEn = "Relationships", SortOrder = null, IsActive = true },
                _admin);
            var missingActive = await service.UpdateAsync(
                1,
                new UpdateRoomCategoryDto { NameAr = "العلاقات", NameEn = "Relationships", SortOrder = 1, IsActive = null },
                _admin);

            Assert.Equal(HttpStatusCode.BadRequest, missingOrder.StatusCode);
            Assert.Equal(ErrorCodes.ValidationFailed, missingOrder.ErrorCode);
            Assert.Equal(HttpStatusCode.BadRequest, missingActive.StatusCode);
            Assert.Equal(ErrorCodes.ValidationFailed, missingActive.ErrorCode);
        }

        Assert.Empty(await ReadAuditsAsync());
    }

    [Fact]
    public async Task DeleteAsync_CustomInUseRefusedUnusedSucceedsAndRepositoryHonorsLegacyColumnPath()
    {
        var (scope, db, service) = CreateHarness();
        using (scope)
        {
            var host = await SeedHostAsync(db);
            var createdInUse = await service.CreateAsync(new CreateRoomCategoryDto { NameAr = "التربية", NameEn = "Parenting" }, _admin);
            var createdUnused = await service.CreateAsync(new CreateRoomCategoryDto { NameAr = "السفر", NameEn = "Travel" }, _admin);
            Assert.True(createdInUse.Succeeded);
            Assert.True(createdUnused.Succeeded);

            var customId = createdInUse.Data!.Id;
            var unusedId = createdUnused.Data!.Id;

            db.Rooms.AddRange(
                new Room { Id = Guid.NewGuid(), HostId = host.Id, RoomTitle = "Custom Room", Category = RoomCategory.Others, CategoryId = customId },
                // Legacy rows with NULL CategoryId: 0 and 99 resolve to Others (3), 2 resolves to Mental Health (2).
                new Room { Id = Guid.NewGuid(), HostId = host.Id, RoomTitle = "Legacy Zero", Category = (RoomCategory)0, CategoryId = null },
                new Room { Id = Guid.NewGuid(), HostId = host.Id, RoomTitle = "Legacy 99", Category = (RoomCategory)99, CategoryId = null },
                new Room { Id = Guid.NewGuid(), HostId = host.Id, RoomTitle = "Legacy MH", Category = RoomCategory.MentalHealth, CategoryId = null });
            await db.SaveChangesAsync();

            var repo = new RoomCategoryRepository(db);
            Assert.False(await repo.HasRoomsAsync(RoomCategoryRules.RelationshipsId));
            Assert.True(await repo.HasRoomsAsync(RoomCategoryRules.MentalHealthId));
            Assert.True(await repo.HasRoomsAsync(RoomCategoryRules.OthersId));
            Assert.True(await repo.HasRoomsAsync(customId));

            var deleteInUse = await service.DeleteAsync(customId, _admin);
            Assert.False(deleteInUse.Succeeded);
            Assert.Equal(HttpStatusCode.Conflict, deleteInUse.StatusCode);
            Assert.Equal(ErrorCodes.CategoryInUse, deleteInUse.ErrorCode);
            Assert.True(await db.RoomCategories.AnyAsync(c => c.Id == customId));

            var deleteUnused = await service.DeleteAsync(unusedId, _admin);
            Assert.True(deleteUnused.Succeeded);
            Assert.Equal(HttpStatusCode.OK, deleteUnused.StatusCode);
            Assert.False(await db.RoomCategories.AnyAsync(c => c.Id == unusedId));

            var adminList = await service.GetAllForAdminAsync();
            Assert.True(adminList.Succeeded);
            var byId = adminList.Data!.ToDictionary(x => x.Id);
            Assert.Equal(0, byId[1].RoomCount);
            Assert.Equal(1, byId[2].RoomCount);
            Assert.Equal(2, byId[3].RoomCount);
            Assert.Equal(1, byId[customId].RoomCount);
        }

        var audits = await ReadAuditsAsync();
        Assert.Equal(3, audits.Count);
        var deletedAudit = audits.Last();
        Assert.Equal(AuditActions.RoomCategoryDeleted, deletedAudit.Action);
        Assert.Equal(AuditCategories.Room, deletedAudit.Category);
        Assert.Equal(AuditEntityTypes.RoomCategory, deletedAudit.EntityType);
        using var doc = JsonDocument.Parse(deletedAudit.DetailsJson!);
        Assert.Equal("Travel", doc.RootElement.GetProperty("oldValues").GetProperty("nameEn").GetString());
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("newValues").ValueKind);
    }

    [Fact]
    public async Task GetActiveAndAdminLists_OrderBySortOrderThenIdAndFilterInactiveOnlyFromPublicList()
    {
        var (scope, _, service) = CreateHarness();
        using (scope)
        {
            var catA = await service.CreateAsync(new CreateRoomCategoryDto { NameAr = "ألف", NameEn = "Alpha", SortOrder = 2 }, _admin);
            var catB = await service.CreateAsync(new CreateRoomCategoryDto { NameAr = "باء", NameEn = "Beta", SortOrder = 1 }, _admin);
            var catInactive = await service.CreateAsync(new CreateRoomCategoryDto { NameAr = "مخفي", NameEn = "Hidden", SortOrder = 0 }, _admin);

            var deactivated = await service.UpdateAsync(
                catInactive.Data!.Id,
                new UpdateRoomCategoryDto { NameAr = "مخفي", NameEn = "Hidden", SortOrder = 0, IsActive = false },
                _admin);
            Assert.True(deactivated.Succeeded);
            Assert.False(deactivated.Data!.IsActive);

            var publicList = await service.GetActiveAsync();
            Assert.True(publicList.Succeeded);
            Assert.Equal(
                new[] { 1, catB.Data!.Id, 2, catA.Data!.Id, 3 },
                publicList.Data!.Select(c => c.Id).ToArray());

            var adminList = await service.GetAllForAdminAsync();
            Assert.True(adminList.Succeeded);
            Assert.Equal(
                new[] { catInactive.Data.Id, 1, catB.Data.Id, 2, catA.Data.Id, 3 },
                adminList.Data!.Select(c => c.Id).ToArray());
        }
    }

    [Fact]
    public async Task DeleteAsync_FkViolationOnSaveMapsToCategoryInUse_OtherDbErrorsPropagate()
    {
        var custom = new RoomCategoryDefinition { Id = 10, NameAr = "مخصص", NameEn = "Custom", IsActive = true };

        var fkRepo = new Mock<IRoomCategoryRepository>();
        fkRepo.Setup(r => r.GetByIdAsync(10)).ReturnsAsync(custom);
        fkRepo.Setup(r => r.HasRoomsAsync(10)).ReturnsAsync(false);
        fkRepo.Setup(r => r.DeleteAsync(custom))
            .ThrowsAsync(new DbUpdateException("FK error", new Exception("SQLite Error 19: 'FOREIGN KEY constraint failed'.")));

        var auditMock = new Mock<IAuditLogService>();
        var fkService = new RoomCategoryService(fkRepo.Object, auditMock.Object, _time);

        var fkResult = await fkService.DeleteAsync(10, _admin);
        Assert.False(fkResult.Succeeded);
        Assert.Equal(HttpStatusCode.Conflict, fkResult.StatusCode);
        Assert.Equal(ErrorCodes.CategoryInUse, fkResult.ErrorCode);
        auditMock.Verify(a => a.RecordAsync(It.IsAny<AuditEntry>()), Times.Never);

        var genericRepo = new Mock<IRoomCategoryRepository>();
        genericRepo.Setup(r => r.GetByIdAsync(10)).ReturnsAsync(custom);
        genericRepo.Setup(r => r.HasRoomsAsync(10)).ReturnsAsync(false);
        genericRepo.Setup(r => r.DeleteAsync(custom))
            .ThrowsAsync(new DbUpdateException("Transient I/O failure", new InvalidOperationException("Disk full")));

        var genericService = new RoomCategoryService(genericRepo.Object, auditMock.Object, _time);
        await Assert.ThrowsAsync<DbUpdateException>(() => genericService.DeleteAsync(10, _admin));
        auditMock.Verify(a => a.RecordAsync(It.IsAny<AuditEntry>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpdateAndDelete_WhenRowDeletedByAnotherScopeBeforeSave_ReturnsCategoryNotFoundWithoutAuditingOrRecreating(
        bool isDelete)
    {
        int customId;
        var (seedScope, _, seedService) = CreateHarness();
        using (seedScope)
        {
            var created = await seedService.CreateAsync(
                new CreateRoomCategoryDto { NameAr = "مؤقت", NameEn = "Temporary" },
                _admin);
            Assert.True(created.Succeeded, created.Message);
            customId = created.Data!.Id;
        }

        HttpStatusCode statusCode;
        string? errorCode;
        bool succeeded;

        using (var raceScope = _host.CreateScope())
        {
            var db = raceScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var auditLog = new AuditLogService(
                new AuditLogRepository(db),
                Mock.Of<IHttpContextAccessor>(),
                NullLogger<AuditLogService>.Instance);
            var repo = new BeforeSaveRoomCategoryRepository(
                new RoomCategoryRepository(db),
                async () =>
                {
                    using var otherScope = _host.CreateScope();
                    var otherDb = otherScope.ServiceProvider.GetRequiredService<AppDbContext>();
                    var existing = await otherDb.RoomCategories.SingleAsync(c => c.Id == customId);
                    otherDb.RoomCategories.Remove(existing);
                    await otherDb.SaveChangesAsync();
                });
            var service = new RoomCategoryService(repo, auditLog, _time);

            if (isDelete)
            {
                var result = await service.DeleteAsync(customId, _admin);
                succeeded = result.Succeeded;
                statusCode = result.StatusCode;
                errorCode = result.ErrorCode;
            }
            else
            {
                var result = await service.UpdateAsync(
                    customId,
                    new UpdateRoomCategoryDto { NameAr = "محدث", NameEn = "Updated", SortOrder = 5, IsActive = true },
                    _admin);
                succeeded = result.Succeeded;
                statusCode = result.StatusCode;
                errorCode = result.ErrorCode;
            }
        }

        Assert.False(succeeded);
        Assert.Equal(HttpStatusCode.NotFound, statusCode);
        Assert.Equal(ErrorCodes.CategoryNotFound, errorCode);

        using (var verifyScope = _host.CreateScope())
        {
            var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.False(await verifyDb.RoomCategories.AsNoTracking().AnyAsync(c => c.Id == customId));
        }

        var audit = Assert.Single(await ReadAuditsAsync());
        Assert.Equal(AuditActions.RoomCategoryCreated, audit.Action);
    }

    [Fact]
    public async Task CreateAsync_OmittedSortOrderNearOrAtMaxSortOrder_CapsAtMaxAndAllowsUpdate()
    {
        int cappedId;
        var (scope, _, service) = CreateHarness();
        using (scope)
        {
            var nearMax = await service.CreateAsync(
                new CreateRoomCategoryDto
                {
                    NameAr = "قبل الأقصى",
                    NameEn = "Near Max",
                    SortOrder = RoomCategoryRules.MaxSortOrder - 1
                },
                _admin);
            Assert.True(nearMax.Succeeded, nearMax.Message);

            var reachedMax = await service.CreateAsync(
                new CreateRoomCategoryDto { NameAr = "وصل الأقصى", NameEn = "Reached Max" },
                _admin);
            Assert.True(reachedMax.Succeeded, reachedMax.Message);
            Assert.Equal(HttpStatusCode.Created, reachedMax.StatusCode);
            Assert.Equal(RoomCategoryRules.MaxSortOrder, reachedMax.Data!.SortOrder);

            var alreadyAtMax = await service.CreateAsync(
                new CreateRoomCategoryDto { NameAr = "عند الأقصى", NameEn = "Already Max" },
                _admin);
            Assert.True(alreadyAtMax.Succeeded, alreadyAtMax.Message);
            Assert.Equal(HttpStatusCode.Created, alreadyAtMax.StatusCode);
            Assert.Equal(RoomCategoryRules.MaxSortOrder, alreadyAtMax.Data!.SortOrder);
            cappedId = alreadyAtMax.Data.Id;

            var updated = await service.UpdateAsync(
                cappedId,
                new UpdateRoomCategoryDto
                {
                    NameAr = "عند الأقصى محدث",
                    NameEn = "Already Max Updated",
                    SortOrder = RoomCategoryRules.MaxSortOrder,
                    IsActive = true
                },
                _admin);
            Assert.True(updated.Succeeded, updated.Message);
            Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
            Assert.Equal(RoomCategoryRules.MaxSortOrder, updated.Data!.SortOrder);
        }

        using (var verifyScope = _host.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
            var persisted = await db.RoomCategories.AsNoTracking().SingleAsync(c => c.Id == cappedId);
            Assert.Equal(RoomCategoryRules.MaxSortOrder, persisted.SortOrder);
            Assert.Equal("Already Max Updated", persisted.NameEn);
        }
    }

    private sealed class BeforeSaveRoomCategoryRepository : IRoomCategoryRepository
    {
        private readonly RoomCategoryRepository _inner;
        private readonly Func<Task> _beforeSave;

        public BeforeSaveRoomCategoryRepository(RoomCategoryRepository inner, Func<Task> beforeSave)
        {
            _inner = inner;
            _beforeSave = beforeSave;
        }

        public Task<List<RoomCategoryDefinition>> GetAllOrderedAsync() => _inner.GetAllOrderedAsync();
        public Task<List<RoomCategoryDefinition>> GetActiveOrderedAsync() => _inner.GetActiveOrderedAsync();
        public Task<RoomCategoryDefinition?> GetByIdAsync(int id) => _inner.GetByIdAsync(id);
        public Task<RoomCategoryDefinition?> GetByIdNoTrackingAsync(int id) => _inner.GetByIdNoTrackingAsync(id);
        public Task<Dictionary<int, RoomCategoryDefinition>> GetLookupAsync() => _inner.GetLookupAsync();
        public Task<Dictionary<int, int>> GetRoomCountsByEffectiveCategoryAsync() => _inner.GetRoomCountsByEffectiveCategoryAsync();
        public Task<int> GetRoomCountAsync(int categoryId) => _inner.GetRoomCountAsync(categoryId);
        public Task<bool> HasRoomsAsync(int categoryId) => _inner.HasRoomsAsync(categoryId);
        public Task<bool> ExistsWithNormalizedNameAsync(string normalizedNameAr, string normalizedNameEn, int? excludeId = null) =>
            _inner.ExistsWithNormalizedNameAsync(normalizedNameAr, normalizedNameEn, excludeId);
        public Task<int> GetMaxSortOrderAsync() => _inner.GetMaxSortOrderAsync();
        public Task AddAsync(RoomCategoryDefinition category) => _inner.AddAsync(category);

        public async Task SaveChangesAsync()
        {
            await _beforeSave();
            await _inner.SaveChangesAsync();
        }

        public async Task DeleteAsync(RoomCategoryDefinition category)
        {
            await _beforeSave();
            await _inner.DeleteAsync(category);
        }
    }
}
