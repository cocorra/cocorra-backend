using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Cocorra.BLL.Base;
using Cocorra.BLL.Services.AuditLogs;
using Cocorra.BLL.Services.EventTracking;
using Cocorra.BLL.Services.LiveKit;
using Cocorra.BLL.Services.NotificationService;
using Cocorra.BLL.Services.RoomCategoryService;
using Cocorra.BLL.Services.RoomInviteService;
using Cocorra.BLL.Services.RoomService;
using Cocorra.BLL.Services.Upload;
using Cocorra.DAL.Data;
using Cocorra.DAL.DTOS.RoomCategoryDto;
using Cocorra.DAL.DTOS.RoomDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.AnalyticsRepository;
using Cocorra.DAL.Repository.AuditLogRepository;
using Cocorra.DAL.Repository.RoomCategoryRepository;
using Cocorra.DAL.Repository.RoomRepository;
using Cocorra.Tests.Helpers;
using Cocorra.Tests.PrivateRooms;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Cocorra.Tests.RoomCategories;

public sealed class RoomCategoriesSqlServerTests
{
    private const string PreviousMigration = "20261228114325_AddUserPreferredLanguage";

    private static DbContextOptions<AppDbContext> BuildOptions(string connectionString) =>
        new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer(connectionString, sql => sql.MigrationsAssembly("Cocorra.DAL"))
            .Options;

    private static string NewDatabaseConnectionString(string prefix) =>
        $@"Server=(localdb)\MSSQLLocalDB;Database={prefix}_{Guid.NewGuid():N};Trusted_Connection=True;TrustServerCertificate=True;MultipleActiveResultSets=True";

    private static RoomCategoryService BuildService(AppDbContext db, IRoomCategoryRepository? repoOverride = null) =>
        new(
            repoOverride ?? new RoomCategoryRepository(db),
            new AuditLogService(
                new AuditLogRepository(db),
                Mock.Of<IHttpContextAccessor>(),
                NullLogger<AuditLogService>.Instance),
            TimeProvider.System);

    [LocalDbFact]
    public async Task Migration_AddRoomCategories_BackfillsPreservesLegacyColumnSurvivesReMigrateAssignsId4AndDownRestoresSchema()
    {
        var connectionString = NewDatabaseConnectionString("CocorraRoomCatMigIT");
        var options = BuildOptions(connectionString);

        var hostId = Guid.NewGuid();
        var roomZeroId = Guid.NewGuid();
        var roomOneId = Guid.NewGuid();
        var roomTwoId = Guid.NewGuid();
        var roomThreeId = Guid.NewGuid();
        var room99Id = Guid.NewGuid();
        var rollbackRoomId = Guid.NewGuid();
        var now = new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);
        var admin = new StaffActor(Guid.NewGuid(), IsAdmin: true, Roles: AppRoles.Admin);

        try
        {
            await using (var db = new AppDbContext(options))
            {
                var migrator = db.GetService<IMigrator>();
                await migrator.MigrateAsync(PreviousMigration);

                await db.Database.ExecuteSqlInterpolatedAsync($@"
                    INSERT INTO [AspNetUsers]
                        ([Id], [AccessFailedCount], [Age], [CreateAt], [Email], [EmailConfirmed], [FirstName], [LastName],
                         [LockoutEnabled], [NormalizedEmail], [NormalizedUserName], [PhoneNumberConfirmed],
                         [RefreshTokenExpiryTime], [SecurityStamp], [Status], [TwoFactorEnabled], [UserName], [PreferredLanguage])
                    VALUES
                        ({hostId}, 0, 30, {now}, {"host@catmig.test"}, 1, {"Legacy"}, {"Host"},
                         0, {"HOST@CATMIG.TEST"}, {"HOST@CATMIG.TEST"}, 0,
                         {now}, {Guid.NewGuid().ToString()}, {(int)UserStatus.Active}, 0, {"host@catmig.test"}, {"ar"});");

                await db.Database.ExecuteSqlInterpolatedAsync($@"
                    INSERT INTO [Rooms]
                        ([Id], [Category], [CreatedAt], [DefaultSpeakerDurationMinutes], [Description], [DurationHours],
                         [HostId], [IsPrivate], [RequireHostApproval], [RoomTitle], [SelectionMode], [ShowInPublicFeed],
                         [StageCapacity], [StartDate], [status], [TotalCapacity])
                    VALUES
                        ({roomZeroId}, 0, {now}, 5, {"Zero"}, 2, {hostId}, 0, 0, {"Room 0"}, 0, 1, 5, {now}, 1, 50),
                        ({roomOneId}, 1, {now}, 5, {"One"}, 2, {hostId}, 0, 0, {"Room 1"}, 0, 1, 5, {now}, 1, 50),
                        ({roomTwoId}, 2, {now}, 5, {"Two"}, 2, {hostId}, 0, 0, {"Room 2"}, 0, 1, 5, {now}, 1, 50),
                        ({roomThreeId}, 3, {now}, 5, {"Three"}, 2, {hostId}, 0, 0, {"Room 3"}, 0, 1, 5, {now}, 1, 50),
                        ({room99Id}, 99, {now}, 5, {"NinetyNine"}, 2, {hostId}, 0, 0, {"Room 99"}, 0, 1, 5, {now}, 1, 50);");

                await migrator.MigrateAsync();
                Assert.False(db.Database.HasPendingModelChanges());
            }

            await using (var verifyDb = new AppDbContext(options))
            {
                var rooms = await verifyDb.Rooms.AsNoTracking().ToDictionaryAsync(r => r.Id);
                Assert.Equal(3, rooms[roomZeroId].CategoryId);
                Assert.Equal((RoomCategory)0, rooms[roomZeroId].Category);
                Assert.Equal(1, rooms[roomOneId].CategoryId);
                Assert.Equal(RoomCategory.Relationships, rooms[roomOneId].Category);
                Assert.Equal(2, rooms[roomTwoId].CategoryId);
                Assert.Equal(RoomCategory.MentalHealth, rooms[roomTwoId].Category);
                Assert.Equal(3, rooms[roomThreeId].CategoryId);
                Assert.Equal(RoomCategory.Others, rooms[roomThreeId].Category);
                Assert.Equal(3, rooms[room99Id].CategoryId);
                Assert.Equal((RoomCategory)99, rooms[room99Id].Category);

                // An old-release INSERT omitting CategoryId still works and resolves via the effective-id rule.
                await verifyDb.Database.ExecuteSqlInterpolatedAsync($@"
                    INSERT INTO [Rooms]
                        ([Id], [Category], [CreatedAt], [DefaultSpeakerDurationMinutes], [Description], [DurationHours],
                         [HostId], [IsPrivate], [RequireHostApproval], [RoomTitle], [SelectionMode], [ShowInPublicFeed],
                         [StageCapacity], [StartDate], [status], [TotalCapacity])
                    VALUES
                        ({rollbackRoomId}, 2, {now}, 5, {"Post-rollback"}, 2, {hostId}, 0, 0, {"Rollback Room"}, 0, 1, 5, {now}, 1, 50);");

                var rollbackRoom = await verifyDb.Rooms.AsNoTracking().SingleAsync(r => r.Id == rollbackRoomId);
                Assert.Null(rollbackRoom.CategoryId);
                Assert.Equal(2, RoomCategoryRules.EffectiveId(rollbackRoom));

                var repo = new RoomCategoryRepository(verifyDb);
                var counts = await repo.GetRoomCountsByEffectiveCategoryAsync();
                Assert.Equal(1, counts[1]);
                Assert.Equal(2, counts[2]);
                Assert.Equal(3, counts[3]);

                // Admin rename of built-in survives another MigrateAsync, and first custom gets id 4.
                var service = BuildService(verifyDb);
                var renamed = await service.UpdateAsync(
                    2,
                    new UpdateRoomCategoryDto { NameAr = "العافية النفسية", NameEn = "Mental Wellness", SortOrder = 2, IsActive = true },
                    admin);
                Assert.True(renamed.Succeeded, renamed.Message);

                var created = await service.CreateAsync(
                    new CreateRoomCategoryDto { NameAr = "التربية", NameEn = "Parenting" },
                    admin);
                Assert.True(created.Succeeded, created.Message);
                Assert.Equal(4, created.Data!.Id);
            }

            await using (var reMigrateDb = new AppDbContext(options))
            {
                await reMigrateDb.Database.MigrateAsync();
                var mentalWellness = await reMigrateDb.RoomCategories.AsNoTracking().SingleAsync(c => c.Id == 2);
                Assert.Equal("Mental Wellness", mentalWellness.NameEn);
                Assert.Equal("العافية النفسية", mentalWellness.NameAr);

                // Down restores the previous schema cleanly.
                var migrator = reMigrateDb.GetService<IMigrator>();
                await migrator.MigrateAsync(PreviousMigration);
            }

            await using (var sqlConn = new SqlConnection(connectionString))
            {
                await sqlConn.OpenAsync();
                await using var cmd = sqlConn.CreateCommand();
                cmd.CommandText = @"
                    SELECT
                        CASE WHEN OBJECT_ID(N'[dbo].[RoomCategories]', N'U') IS NULL THEN 0 ELSE 1 END,
                        CASE WHEN COL_LENGTH(N'[dbo].[Rooms]', N'CategoryId') IS NULL THEN 0 ELSE 1 END,
                        (SELECT COUNT(*) FROM [dbo].[Rooms]);";

                await using var reader = await cmd.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal(0, reader.GetInt32(0));
                Assert.Equal(0, reader.GetInt32(1));
                Assert.Equal(6, reader.GetInt32(2));
            }
        }
        finally
        {
            await using var cleanupDb = new AppDbContext(options);
            await cleanupDb.Database.EnsureDeletedAsync();
        }
    }

    [LocalDbFact]
    public async Task ConcurrentCreate_SameNormalizedNameOnSqlServer_ExactlyOneWinsAndOtherReturnsCategoryNameExists()
    {
        var connectionString = NewDatabaseConnectionString("CocorraRoomCatCreateRaceIT");
        var options = BuildOptions(connectionString);
        var admin = new StaffActor(Guid.NewGuid(), IsAdmin: true, Roles: AppRoles.Admin);
        var barrier = new AsyncTwoPartyBarrier();

        try
        {
            await using (var setupDb = new AppDbContext(options))
                await setupDb.Database.MigrateAsync();

            async Task<Response<AdminRoomCategoryDto>> RunCreateAsync(string nameAr, string nameEn)
            {
                await using var db = new AppDbContext(options);
                var repo = new GatedCategoryRepository(db, beforeAddBarrier: barrier);
                var service = BuildService(db, repo);
                return await service.CreateAsync(new CreateRoomCategoryDto { NameAr = nameAr, NameEn = nameEn }, admin);
            }

            var results = await Task.WhenAll(
                RunCreateAsync("التربية", "Parenting"),
                RunCreateAsync("التربيه", "PARENTING"));

            Assert.Equal(1, results.Count(r => r.Succeeded && r.StatusCode == HttpStatusCode.Created));
            var conflict = Assert.Single(results, r => !r.Succeeded);
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
            Assert.Equal(ErrorCodes.CategoryNameExists, conflict.ErrorCode);

            await using var verifyDb = new AppDbContext(options);
            Assert.Equal(4, await verifyDb.RoomCategories.CountAsync());
            Assert.Single(await verifyDb.AuditLogs.Where(a => a.Action == AuditActions.RoomCategoryCreated).ToListAsync());
        }
        finally
        {
            await using var cleanupDb = new AppDbContext(options);
            await cleanupDb.Database.EnsureDeletedAsync();
        }
    }

    [LocalDbFact]
    public async Task ConcurrentDeleteAndRoomCreate_OnSqlServer_ExactlyOneWinsAndLoserCleansUpOrReturnsCategoryInUse()
    {
        var connectionString = NewDatabaseConnectionString("CocorraRoomCatDeleteRaceIT");
        var options = BuildOptions(connectionString);
        var admin = new StaffActor(Guid.NewGuid(), IsAdmin: true, Roles: AppRoles.Admin);
        var hostId = Guid.NewGuid();
        var barrier = new AsyncTwoPartyBarrier();
        const string uploadedImageUrl = "https://cdn.cocorra.test/Rooms/race.jpg";

        var uploadMock = new Mock<IUploadImage>();
        uploadMock.Setup(u => u.SaveImageAsync(It.IsAny<IFormFile>(), "Rooms")).ReturnsAsync(uploadedImageUrl);
        var fileMock = new Mock<IFormFile>();
        fileMock.Setup(f => f.Length).Returns(64);
        fileMock.Setup(f => f.FileName).Returns("race.jpg");

        try
        {
            int customCategoryId;
            await using (var setupDb = new AppDbContext(options))
            {
                await setupDb.Database.MigrateAsync();
                setupDb.Users.Add(new ApplicationUser
                {
                    Id = hostId,
                    UserName = $"host-{hostId:N}",
                    Email = $"host-{hostId:N}@race.test",
                    FirstName = "Race",
                    LastName = "Host",
                    Status = UserStatus.Active
                });
                await setupDb.SaveChangesAsync();

                var created = await BuildService(setupDb).CreateAsync(
                    new CreateRoomCategoryDto { NameAr = "سباق", NameEn = "Race Topic" },
                    admin);
                Assert.True(created.Succeeded, created.Message);
                customCategoryId = created.Data!.Id;
            }

            var deleteTask = Task.Run(async () =>
            {
                await using var db = new AppDbContext(options);
                var repo = new GatedCategoryRepository(db, beforeDeleteBarrier: barrier);
                return await BuildService(db, repo).DeleteAsync(customCategoryId, admin);
            });

            var createRoomTask = Task.Run(async () =>
            {
                await using var db = new AppDbContext(options);
                var roomService = BuildRoomService(db, new GatedRoomAddRepository(db, barrier), uploadMock.Object);
                return await roomService.CreateRoomAsync(
                    new CreateRoomDto { RoomTitle = "Racing Room", DurationHours = 2, CategoryId = customCategoryId },
                    hostId,
                    fileMock.Object);
            });

            await Task.WhenAll(deleteTask, createRoomTask);
            var deleteResult = await deleteTask;
            var createResult = await createRoomTask;

            Assert.NotEqual(deleteResult.Succeeded, createResult.Succeeded);

            await using var verifyDb = new AppDbContext(options);
            if (deleteResult.Succeeded)
            {
                Assert.Equal(HttpStatusCode.BadRequest, createResult.StatusCode);
                Assert.Equal(ErrorCodes.CategoryNotAvailable, createResult.ErrorCode);
                uploadMock.Verify(u => u.DeleteImage(uploadedImageUrl), Times.Once);
                Assert.False(await verifyDb.RoomCategories.AnyAsync(c => c.Id == customCategoryId));
                Assert.Equal(0, await verifyDb.Rooms.CountAsync());
            }
            else
            {
                Assert.Equal(HttpStatusCode.Conflict, deleteResult.StatusCode);
                Assert.Equal(ErrorCodes.CategoryInUse, deleteResult.ErrorCode);
                uploadMock.Verify(u => u.DeleteImage(It.IsAny<string>()), Times.Never);
                Assert.True(await verifyDb.RoomCategories.AnyAsync(c => c.Id == customCategoryId));
                Assert.Equal(1, await verifyDb.Rooms.CountAsync(r => r.CategoryId == customCategoryId));
            }
        }
        finally
        {
            await using var cleanupDb = new AppDbContext(options);
            await cleanupDb.Database.EnsureDeletedAsync();
        }
    }

    [LocalDbFact]
    public async Task AdminRoomLists_OnSqlServer_SearchBilingualSortByEnglishNameAndFilterWithNullCategoryIdRows()
    {
        var connectionString = NewDatabaseConnectionString("CocorraRoomCatListSqlIT");
        var options = BuildOptions(connectionString);
        var admin = new StaffActor(Guid.NewGuid(), IsAdmin: true, Roles: AppRoles.Admin);
        var hostId = Guid.NewGuid();
        var t0 = new DateTime(2026, 12, 15, 10, 0, 0, DateTimeKind.Utc);

        try
        {
            int careerId;
            Guid careerRoomId, othersRoomId, nullZeroRoomId, nullMhRoomId, relRoomId;

            await using (var setupDb = new AppDbContext(options))
            {
                await setupDb.Database.MigrateAsync();
                setupDb.Users.Add(new ApplicationUser
                {
                    Id = hostId,
                    UserName = $"host-{hostId:N}",
                    Email = $"host-{hostId:N}@sql.test",
                    FirstName = "Sql",
                    LastName = "Host",
                    Status = UserStatus.Active
                });
                await setupDb.SaveChangesAsync();

                var career = await BuildService(setupDb).CreateAsync(
                    new CreateRoomCategoryDto { NameAr = "النمو المهني", NameEn = "Career Growth" }, admin);
                careerId = career.Data!.Id;

                var rooms = new[]
                {
                    new Room { Id = Guid.NewGuid(), HostId = hostId, RoomTitle = "R Career", Status = RoomStatus.Ended, Category = RoomCategory.Others, CategoryId = careerId, StartDate = t0.AddHours(1), CreatedAt = t0.AddHours(1) },
                    new Room { Id = Guid.NewGuid(), HostId = hostId, RoomTitle = "R Others", Status = RoomStatus.Ended, Category = RoomCategory.Others, CategoryId = 3, StartDate = t0.AddHours(2), CreatedAt = t0.AddHours(2) },
                    new Room { Id = Guid.NewGuid(), HostId = hostId, RoomTitle = "R Legacy Zero", Status = RoomStatus.Ended, Category = (RoomCategory)0, CategoryId = null, StartDate = t0.AddHours(3), CreatedAt = t0.AddHours(3) },
                    new Room { Id = Guid.NewGuid(), HostId = hostId, RoomTitle = "R Legacy MH", Status = RoomStatus.Ended, Category = RoomCategory.MentalHealth, CategoryId = null, StartDate = t0.AddHours(4), CreatedAt = t0.AddHours(4) },
                    new Room { Id = Guid.NewGuid(), HostId = hostId, RoomTitle = "R Rel", Status = RoomStatus.Ended, Category = RoomCategory.Relationships, CategoryId = 1, StartDate = t0.AddHours(5), CreatedAt = t0.AddHours(5) }
                };
                (careerRoomId, othersRoomId, nullZeroRoomId, nullMhRoomId, relRoomId) =
                    (rooms[0].Id, rooms[1].Id, rooms[2].Id, rooms[3].Id, rooms[4].Id);

                setupDb.Rooms.AddRange(rooms);
                await setupDb.SaveChangesAsync();
            }

            await using var readDb = new AppDbContext(options);
            var roomService = BuildRoomService(readDb);

            AdminRoomListQuery Query(string? search = null, RoomCategory? legacy = null, int? roomCatId = null, AdminRoomSortField sort = AdminRoomSortField.Date, SortDirection dir = SortDirection.Asc) =>
                new(AdminRoomScope.Ended, search, legacy, null, null, null, null, sort, dir, 1, 50) { RoomCategoryId = roomCatId };

            var searchArabic = await roomService.GetAdminRoomsAsync(Query(search: "النمو المهني"));
            Assert.Equal(new[] { careerRoomId }, searchArabic.Data!.Select(r => r.Id).ToArray());

            var searchSpaceless = await roomService.GetAdminRoomsAsync(Query(search: "CAREERGROWTH"));
            Assert.Equal(new[] { careerRoomId }, searchSpaceless.Data!.Select(r => r.Id).ToArray());

            var searchMhSpaceless = await roomService.GetAdminRoomsAsync(Query(search: "MENTALHEALTH"));
            Assert.Equal(new[] { nullMhRoomId }, searchMhSpaceless.Data!.Select(r => r.Id).ToArray());

            var filterEffectiveOthers = await roomService.GetAdminRoomsAsync(Query(roomCatId: 3));
            Assert.Equal(new HashSet<Guid> { othersRoomId, nullZeroRoomId }, filterEffectiveOthers.Data!.Select(r => r.Id).ToHashSet());

            var filterLegacyOthers = await roomService.GetAdminRoomsAsync(Query(legacy: RoomCategory.Others));
            Assert.Equal(new HashSet<Guid> { careerRoomId, othersRoomId }, filterLegacyOthers.Data!.Select(r => r.Id).ToHashSet());

            var sortAsc = await roomService.GetAdminRoomsAsync(Query(sort: AdminRoomSortField.Category, dir: SortDirection.Asc));
            Assert.Equal(new[] { careerRoomId, nullMhRoomId, othersRoomId, nullZeroRoomId, relRoomId }, sortAsc.Data!.Select(r => r.Id).ToArray());

            var sortDesc = await roomService.GetAdminRoomsAsync(Query(sort: AdminRoomSortField.Category, dir: SortDirection.Desc));
            Assert.Equal(new[] { relRoomId, nullZeroRoomId, othersRoomId, nullMhRoomId, careerRoomId }, sortDesc.Data!.Select(r => r.Id).ToArray());
        }
        finally
        {
            await using var cleanupDb = new AppDbContext(options);
            await cleanupDb.Database.EnsureDeletedAsync();
        }
    }

    [LocalDbFact]
    public async Task AnalyticsQueries_OnSqlServer_TranslateEffectiveCategoryGroupingAndReportRates()
    {
        var connectionString = NewDatabaseConnectionString("CocorraRoomCatAnalyticsSqlIT");
        var options = BuildOptions(connectionString);
        var admin = new StaffActor(Guid.NewGuid(), IsAdmin: true, Roles: AppRoles.Admin);
        var t0 = new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc);

        try
        {
            Guid customRoomId, inactiveRoomId, nullZeroRoomId, renamedMhRoomId;

            await using (var setupDb = new AppDbContext(options))
            {
                await setupDb.Database.MigrateAsync();
                var catService = BuildService(setupDb);

                Assert.True((await catService.UpdateAsync(
                    RoomCategoryRules.MentalHealthId,
                    new UpdateRoomCategoryDto { NameAr = "العافية", NameEn = "Wellness", SortOrder = 2, IsActive = true },
                    admin)).Succeeded);

                var custom = await catService.CreateAsync(new CreateRoomCategoryDto { NameAr = "التربية", NameEn = "Parenting" }, admin);
                var inactive = await catService.CreateAsync(new CreateRoomCategoryDto { NameAr = "مؤرشف", NameEn = "Archived" }, admin);
                Assert.True((await catService.UpdateAsync(
                    inactive.Data!.Id,
                    new UpdateRoomCategoryDto { NameAr = "مؤرشف", NameEn = "Archived", SortOrder = 5, IsActive = false },
                    admin)).Succeeded);

                var hostId = Guid.NewGuid();
                var listenerId = Guid.NewGuid();
                var reporterId = Guid.NewGuid();
                setupDb.Users.AddRange(
                    new ApplicationUser { Id = hostId, UserName = $"h-{hostId:N}", Email = $"h-{hostId:N}@sql.test", FirstName = "H", LastName = "T", Status = UserStatus.Active },
                    new ApplicationUser { Id = listenerId, UserName = $"l-{listenerId:N}", Email = $"l-{listenerId:N}@sql.test", FirstName = "L", LastName = "T", Status = UserStatus.Active },
                    new ApplicationUser { Id = reporterId, UserName = $"r-{reporterId:N}", Email = $"r-{reporterId:N}@sql.test", FirstName = "R", LastName = "T", Status = UserStatus.Active });

                customRoomId = Guid.NewGuid();
                inactiveRoomId = Guid.NewGuid();
                nullZeroRoomId = Guid.NewGuid();
                renamedMhRoomId = Guid.NewGuid();

                setupDb.Rooms.AddRange(
                    new Room { Id = customRoomId, HostId = hostId, RoomTitle = "Custom", Category = RoomCategory.Others, CategoryId = custom.Data!.Id, Status = RoomStatus.Live, CreatedAt = t0, StartDate = t0 },
                    new Room { Id = inactiveRoomId, HostId = hostId, RoomTitle = "Inactive", Category = RoomCategory.Others, CategoryId = inactive.Data.Id, Status = RoomStatus.Ended, CreatedAt = t0, StartDate = t0 },
                    new Room { Id = nullZeroRoomId, HostId = hostId, RoomTitle = "Legacy0", Category = (RoomCategory)0, CategoryId = null, Status = RoomStatus.Ended, CreatedAt = t0, StartDate = t0 },
                    new Room { Id = renamedMhRoomId, HostId = hostId, RoomTitle = "Renamed", Category = RoomCategory.MentalHealth, CategoryId = null, Status = RoomStatus.Live, CreatedAt = t0, StartDate = t0 });

                setupDb.RoomParticipants.AddRange(
                    new RoomParticipant { RoomId = customRoomId, UserId = listenerId, JoinedAt = t0.AddMinutes(5) },
                    new RoomParticipant { RoomId = inactiveRoomId, UserId = listenerId, JoinedAt = t0.AddMinutes(5) },
                    new RoomParticipant { RoomId = nullZeroRoomId, UserId = listenerId, JoinedAt = t0.AddMinutes(5) });

                setupDb.Reports.Add(new Report
                {
                    Id = Guid.NewGuid(),
                    ReporterId = reporterId,
                    ReportedRoomId = inactiveRoomId,
                    Description = "safety spike",
                    CreatedAt = t0.AddMinutes(10)
                });

                setupDb.UserEvents.AddRange(
                    new UserEvent { EventId = Guid.NewGuid(), EventType = EventTypes.RoomJoined, UserId = listenerId, RoomId = customRoomId, OccurredAtUtc = t0.AddMinutes(5) },
                    new UserEvent { EventId = Guid.NewGuid(), EventType = EventTypes.RoomJoined, UserId = listenerId, RoomId = renamedMhRoomId, OccurredAtUtc = t0.AddMinutes(6) });

                await setupDb.SaveChangesAsync();
            }

            await using var readDb = new AppDbContext(options);
            var analyticsRepo = new AnalyticsRepository(readDb);
            var from = t0.AddDays(-1);
            var to = t0.AddDays(1);

            var roomAnalytics = await analyticsRepo.GetRoomAnalyticsAsync(from, to);
            Assert.Equal(
                new HashSet<string> { "Parenting", "Archived", "Others", "Wellness" },
                roomAnalytics.RoomsByCategory.Select(c => c.Category).ToHashSet());

            var mostActive = await analyticsRepo.GetMostActiveRoomsAsync(from, to);
            Assert.Equal(new HashSet<string> { "Parenting", "Wellness" }, mostActive.Select(r => r.Category).ToHashSet());

            var reportRate = await analyticsRepo.GetReportRateByCategoryAsync(from, to);
            var byCat = reportRate.Categories.ToDictionary(c => c.Category);
            Assert.Equal(5, byCat.Count);
            Assert.Equal(1000.0, byCat["Archived"].ReportsPer1000Joins);
            Assert.Equal(0.0, byCat["Parenting"].ReportsPer1000Joins);
            Assert.Equal(0.0, byCat["Others"].ReportsPer1000Joins);
            Assert.Null(byCat["Wellness"].ReportsPer1000Joins);
            Assert.Null(byCat["Relationships"].ReportsPer1000Joins);
        }
        finally
        {
            await using var cleanupDb = new AppDbContext(options);
            await cleanupDb.Database.EnsureDeletedAsync();
        }
    }

    private static RoomService BuildRoomService(AppDbContext db, IRoomRepository? roomRepoOverride = null, IUploadImage? uploadImage = null)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["AppSettings:BaseUrl"] = "https://api.cocorra.test" })
            .Build();
        var liveKitMock = new Mock<ILiveKitService>();
        liveKitMock.Setup(l => l.EnsureRoomExistsAsync(It.IsAny<Guid>(), It.IsAny<TimeSpan>())).ReturnsAsync(true);

        return new RoomService(
            roomRepoOverride ?? new RoomRepository(db),
            Mock.Of<IMediator>(),
            uploadImage ?? Mock.Of<IUploadImage>(),
            config,
            Mock.Of<IPushNotificationService>(),
            TestIdentityHelper.CreateMockUserManager().Object,
            liveKitMock.Object,
            Options.Create(new LiveKitSettings { ServerUrl = "wss://lk", ApiKey = "k", ApiSecret = "s" }),
            Mock.Of<IEventTracker>(),
            NullLogger<RoomService>.Instance,
            new AuditLogService(new AuditLogRepository(db), Mock.Of<IHttpContextAccessor>(), NullLogger<AuditLogService>.Instance),
            Options.Create(new InviteSettings()),
            new RoomCategoryRepository(db));
    }

    private sealed class GatedRoomAddRepository : RoomRepository
    {
        private readonly AsyncTwoPartyBarrier _beforeAddBarrier;

        public GatedRoomAddRepository(AppDbContext dbContext, AsyncTwoPartyBarrier beforeAddBarrier)
            : base(dbContext)
        {
            _beforeAddBarrier = beforeAddBarrier;
        }

        public override async Task<Room> AddAsync(Room entity)
        {
            await _beforeAddBarrier.ArriveAndWaitAsync();
            return await base.AddAsync(entity);
        }
    }

    private sealed class GatedCategoryRepository : RoomCategoryRepository, IRoomCategoryRepository
    {
        private readonly AsyncTwoPartyBarrier? _beforeAddBarrier;
        private readonly AsyncTwoPartyBarrier? _beforeDeleteBarrier;

        public GatedCategoryRepository(
            AppDbContext dbContext,
            AsyncTwoPartyBarrier? beforeAddBarrier = null,
            AsyncTwoPartyBarrier? beforeDeleteBarrier = null)
            : base(dbContext)
        {
            _beforeAddBarrier = beforeAddBarrier;
            _beforeDeleteBarrier = beforeDeleteBarrier;
        }

        async Task IRoomCategoryRepository.AddAsync(RoomCategoryDefinition category)
        {
            if (_beforeAddBarrier is not null)
                await _beforeAddBarrier.ArriveAndWaitAsync();

            await base.AddAsync(category);
        }

        async Task IRoomCategoryRepository.DeleteAsync(RoomCategoryDefinition category)
        {
            if (_beforeDeleteBarrier is not null)
                await _beforeDeleteBarrier.ArriveAndWaitAsync();

            await base.DeleteAsync(category);
        }
    }
}
