using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Cocorra.BLL.Base;
using Cocorra.BLL.Services.AuditLogs;
using Cocorra.BLL.Services.ChatService;
using Cocorra.BLL.Services.ContentModeration;
using Cocorra.BLL.Services.EventTracking;
using Cocorra.BLL.Services.RecycleBin;
using Cocorra.BLL.Services.TextRooms;
using Cocorra.DAL.Data;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.Tests.Helpers;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Cocorra.Tests.RecycleBin;

/// <summary>
/// Verifies the migrated SQL Server filtered unique index on WordDictionaryEntries
/// (<c>[IsDeleted] = 0</c>) and 409 conflict detection on restore against real LocalDB.
/// </summary>
public sealed class RecycleBinSqlServerTests : IClassFixture<RecycleBinSqlServerTests.SqlServerDatabase>
{
    private readonly SqlServerDatabase _database;

    public RecycleBinSqlServerTests(SqlServerDatabase database) => _database = database;

    [LocalDbFact]
    public async Task WordDictionaryFilteredUniqueIndex_BinnedAndLiveDuplicates_AllowsOneLiveBlocksSecondAndConflictsOnRestore()
    {
        await _database.EnsureCreatedAsync();

        var clock = new MutableTimeProvider(TextRoomTestHost.DefaultNow);
        var audit = new RecordingAuditLogService();
        var admin = new StaffActor(Guid.NewGuid(), IsAdmin: true, AppRoles.Admin);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMemoryCache();
        services.AddDbContext<AppDbContext>(o =>
            o.UseSqlServer(_database.ConnectionString, sql => sql.MigrationsAssembly("Cocorra.DAL")));
        services.AddIdentityCore<ApplicationUser>()
            .AddRoles<IdentityRole<Guid>>()
            .AddEntityFrameworkStores<AppDbContext>();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<ITextRoomBroadcaster>(new RecordingTextRoomBroadcaster());
        services.AddSingleton<IAuditLogService>(audit);
        services.AddSingleton(Mock.Of<IChatService>());
        services.AddSingleton(Mock.Of<IEventTracker>());
        services.AddTextRoomEngine();
        services.AddContentModeration();
        services.AddRecycleBin();

        await using var provider = services.BuildServiceProvider();

        var binnedId = Guid.NewGuid();
        var liveDuplicateId = Guid.NewGuid();
        var secondLiveDuplicateId = Guid.NewGuid();

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.WordDictionaryEntries.Add(NewEntry(binnedId, "filtereddup", clock.UtcNow));
            await db.SaveChangesAsync();
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            var dict = scope.ServiceProvider.GetRequiredService<IWordDictionaryService>();
            var deleted = await dict.DeleteAsync(binnedId, admin);
            Assert.True(deleted.Succeeded, deleted.Message);
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.WordDictionaryEntries.Add(NewEntry(liveDuplicateId, "FILTEREDDUP", clock.UtcNow));
            await db.SaveChangesAsync();
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.WordDictionaryEntries.Add(NewEntry(secondLiveDuplicateId, "filtereddup", clock.UtcNow));
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }

        Response<string> restoreResult;
        await using (var scope = provider.CreateAsyncScope())
        {
            var bin = scope.ServiceProvider.GetRequiredService<IRecycleBinService>();
            restoreResult = await bin.RestoreAsync(
                AuditEntityTypes.WordDictionaryEntry,
                binnedId.ToString(),
                admin);
        }

        Assert.False(restoreResult.Succeeded);
        Assert.Equal(HttpStatusCode.Conflict, restoreResult.StatusCode);
        Assert.Empty(audit.ByAction(AuditActions.RecycleBinRestored));

        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            var binnedRow = await db.WordDictionaryEntries
                .IgnoreQueryFilters()
                .AsNoTracking()
                .SingleAsync(e => e.Id == binnedId);
            Assert.True(binnedRow.IsDeleted);
            Assert.Equal(clock.UtcNow, binnedRow.DeletedAt);
            Assert.Equal(admin.UserId, binnedRow.DeletedById);

            var liveRow = await db.WordDictionaryEntries
                .AsNoTracking()
                .SingleAsync(e => e.Id == liveDuplicateId);
            Assert.False(liveRow.IsDeleted);

            var rejectedRow = await db.WordDictionaryEntries
                .IgnoreQueryFilters()
                .AsNoTracking()
                .SingleOrDefaultAsync(e => e.Id == secondLiveDuplicateId);
            Assert.Null(rejectedRow);
        }
    }

    private static WordDictionaryEntry NewEntry(Guid id, string term, DateTime createdAt) => new()
    {
        Id = id,
        Term = term,
        NormalizedTerm = "filtereddup",
        MatchType = WordMatchType.WholeWord,
        Category = WordCategory.Spam,
        Severity = ModerationSeverity.Medium,
        Action = WordAction.MaskWord,
        IsActive = true,
        CreatedAt = createdAt
    };

    /// <summary>One migrated database per test class, created lazily so skipped runs never touch LocalDB.</summary>
    public sealed class SqlServerDatabase : IAsyncLifetime
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private bool _created;

        public string ConnectionString { get; } =
            $@"Server=(localdb)\MSSQLLocalDB;Database=CocorraRecycleBinIT_{Guid.NewGuid():N};Trusted_Connection=True;TrustServerCertificate=True;MultipleActiveResultSets=True";

        public DbContextOptions<AppDbContext> Options => new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer(ConnectionString, sql => sql.MigrationsAssembly("Cocorra.DAL"))
            .Options;

        public async Task EnsureCreatedAsync()
        {
            await _gate.WaitAsync();
            try
            {
                if (_created)
                    return;
                await using var db = new AppDbContext(Options);
                await db.Database.MigrateAsync();
                _created = true;
            }
            finally
            {
                _gate.Release();
            }
        }

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            if (!_created)
                return;
            await using var db = new AppDbContext(Options);
            await db.Database.EnsureDeletedAsync();
        }
    }
}
