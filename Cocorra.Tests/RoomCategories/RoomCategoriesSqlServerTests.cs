using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Cocorra.BLL.Base;
using Cocorra.BLL.Services.AuditLogs;
using Cocorra.BLL.Services.RoomCategoryService;
using Cocorra.DAL.Data;
using Cocorra.DAL.DTOS.RoomCategoryDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.AuditLogRepository;
using Cocorra.DAL.Repository.RoomCategoryRepository;
using Cocorra.Tests.Helpers;
using Cocorra.Tests.PrivateRooms;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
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
    public async Task ConcurrentDeleteAndRoomInsert_OnSqlServer_ExactlyOneWinsWithConsistentDatabaseState()
    {
        var connectionString = NewDatabaseConnectionString("CocorraRoomCatDeleteRaceIT");
        var options = BuildOptions(connectionString);
        var admin = new StaffActor(Guid.NewGuid(), IsAdmin: true, Roles: AppRoles.Admin);
        var hostId = Guid.NewGuid();
        var barrier = new AsyncTwoPartyBarrier();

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

            var insertRoomTask = Task.Run(async () =>
            {
                await using var db = new AppDbContext(options);
                await barrier.ArriveAndWaitAsync();
                db.Rooms.Add(new Room
                {
                    Id = Guid.NewGuid(),
                    HostId = hostId,
                    RoomTitle = "Racing Room",
                    Category = RoomCategory.Others,
                    CategoryId = customCategoryId,
                    DurationHours = 2,
                    Status = RoomStatus.Live
                });
                try
                {
                    await db.SaveChangesAsync();
                    return (Succeeded: true, WasFkViolation: false);
                }
                catch (DbUpdateException ex) when (Cocorra.BLL.Services.ContentModeration.DbConstraintChecks.IsForeignKeyViolation(ex))
                {
                    return (Succeeded: false, WasFkViolation: true);
                }
            });

            await Task.WhenAll(deleteTask, insertRoomTask);
            var deleteResult = await deleteTask;
            var insertResult = await insertRoomTask;

            Assert.NotEqual(deleteResult.Succeeded, insertResult.Succeeded);

            await using var verifyDb = new AppDbContext(options);
            if (deleteResult.Succeeded)
            {
                Assert.True(insertResult.WasFkViolation);
                Assert.False(await verifyDb.RoomCategories.AnyAsync(c => c.Id == customCategoryId));
                Assert.Equal(0, await verifyDb.Rooms.CountAsync());
            }
            else
            {
                Assert.Equal(HttpStatusCode.Conflict, deleteResult.StatusCode);
                Assert.Equal(ErrorCodes.CategoryInUse, deleteResult.ErrorCode);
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
