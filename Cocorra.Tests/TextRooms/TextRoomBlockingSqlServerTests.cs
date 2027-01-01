using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Cocorra.BLL.Base;
using Cocorra.BLL.Services.TextRooms;
using Cocorra.DAL.Data;
using Cocorra.DAL.DTOS.TextRoomDto;
using Cocorra.DAL.Models;
using Cocorra.Tests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Cocorra.Tests.TextRooms
{
    /// <summary>
    /// Verifies text-room history and live block queries against a migrated SQL Server database
    /// (real UserBlocks indexes and SQL Server query translation).
    /// </summary>
    public sealed class TextRoomBlockingSqlServerTests : IClassFixture<TextRoomBlockingSqlServerTests.SqlServerDatabase>
    {
        private readonly SqlServerDatabase _database;

        public TextRoomBlockingSqlServerTests(SqlServerDatabase database) => _database = database;

        [LocalDbFact]
        public async Task BlockQueries_OnMigratedSqlServer_FilterHistoryPagesAndResolveLiveExclusionsInSingleQuery()
        {
            await _database.EnsureCreatedAsync();

            var interceptor = new BlockQueryCounterInterceptor();
            using var host = new TextRoomTestHost(
                sqlServer: _database.ConnectionString,
                configureDb: o => o.AddInterceptors(interceptor));

            var admin = await host.CreateUserAsync(AppRoles.Admin);
            var alice = await host.CreateUserAsync(AppRoles.User, "Alice", "Blocker");
            var bob = await host.CreateUserAsync(AppRoles.User, "Bob", "Blocked");
            var charlie = await host.CreateUserAsync(AppRoles.User, "Charlie", "Peer");
            var tracker = host.Services.GetRequiredService<ITextRoomPresenceTracker>();

            var room = await TextRoomTestFixtures.CreateRoomAsync(host, TextRoomTestHost.AdminActor(admin));
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(host, room.RoomId, admin.Id, "admin-c", isStaff: true);
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(host, room.RoomId, alice.Id, "alice-c");
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(host, room.RoomId, bob.Id, "bob-c");
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(host, room.RoomId, charlie.Id, "charlie-c");

            await host.WithDb(async db =>
            {
                db.UserBlocks.AddRange(
                    new UserBlock { BlockerId = alice.Id, BlockedId = bob.Id, CreatedAt = host.Clock.UtcNow },
                    new UserBlock { BlockerId = admin.Id, BlockedId = bob.Id, CreatedAt = host.Clock.UtcNow });
                await db.SaveChangesAsync();
            });

            // Interleave visible (Charlie) and blocked (Bob) messages to verify full-page SQL paging.
            var visibleIds = new List<long>();
            for (var i = 1; i <= 4; i++)
            {
                var vis = await host.With<ITextRoomService, SendTextRoomMessageResultDto>(s =>
                    s.SendMessageAsync(room.RoomId, charlie.Id, $"visible-{i}", senderIsStaff: false));
                Assert.Equal(SendTextRoomMessageStatus.Sent, vis.Status);
                visibleIds.Add(vis.Message!.Id);

                var blk = await host.With<ITextRoomService, SendTextRoomMessageResultDto>(s =>
                    s.SendMessageAsync(room.RoomId, bob.Id, $"blocked-{i}", senderIsStaff: false));
                Assert.Equal(SendTextRoomMessageStatus.Sent, blk.Status);
            }

            var page1 = await host.With<ITextRoomService, Response<List<TextRoomMessageDto>>>(s =>
                s.GetMessagesAsync(room.RoomId, alice.Id, beforeId: null, limit: 2, viewerIsStaff: false));
            Assert.True(page1.Succeeded);
            Assert.Equal(visibleIds.Skip(2).Take(2).ToArray(), page1.Data!.Select(m => m.Id).ToArray());

            var page2 = await host.With<ITextRoomService, Response<List<TextRoomMessageDto>>>(s =>
                s.GetMessagesAsync(room.RoomId, alice.Id, beforeId: page1.Data![0].Id, limit: 2, viewerIsStaff: false));
            Assert.True(page2.Succeeded);
            Assert.Equal(visibleIds.Take(2).ToArray(), page2.Data!.Select(m => m.Id).ToArray());

            var staffHistory = await host.With<ITextRoomService, Response<List<TextRoomMessageDto>>>(s =>
                s.GetMessagesAsync(room.RoomId, admin.Id, beforeId: null, limit: 50, viewerIsStaff: true));
            Assert.Equal(8, staffHistory.Data!.Count);

            // Live send by Bob runs one UserBlocks query and excludes only Alice's non-staff connection.
            for (var i = 0; i < 505; i++)
                tracker.AddConnection(room.RoomId, Guid.NewGuid(), $"extra-{i}", isStaff: false);

            interceptor.Reset();
            var liveSend = await host.With<ITextRoomService, SendTextRoomMessageResultDto>(s =>
                s.SendMessageAsync(room.RoomId, bob.Id, "Live SQL Server message", senderIsStaff: false));

            Assert.Equal(SendTextRoomMessageStatus.Sent, liveSend.Status);
            Assert.Equal(1, interceptor.UserBlocksSelectCount);

            var lastBroadcast = host.Broadcaster.CallsTo(nameof(ITextRoomBroadcaster.MessageReceivedAsync))[^1];
            var excluded = Assert.IsAssignableFrom<IReadOnlyList<string>>(lastBroadcast[1]);
            Assert.Equal(new[] { "alice-c" }, excluded.ToArray());
        }

        private sealed class BlockQueryCounterInterceptor : DbCommandInterceptor
        {
            private int _count;

            public int UserBlocksSelectCount => Volatile.Read(ref _count);

            public void Reset() => Interlocked.Exchange(ref _count, 0);

            public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
                DbCommand command,
                CommandEventData eventData,
                InterceptionResult<DbDataReader> result,
                CancellationToken cancellationToken = default)
            {
                if (command.CommandText.Contains("UserBlocks", StringComparison.OrdinalIgnoreCase)
                    && command.CommandText.Contains("SELECT", StringComparison.OrdinalIgnoreCase))
                {
                    Interlocked.Increment(ref _count);
                }

                return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
            }
        }

        public sealed class SqlServerDatabase : IAsyncLifetime
        {
            private readonly SemaphoreSlim _gate = new(1, 1);
            private bool _created;

            public string ConnectionString { get; } =
                $@"Server=(localdb)\MSSQLLocalDB;Database=CocorraTextRoomBlockIT_{Guid.NewGuid():N};Trusted_Connection=True;TrustServerCertificate=True;MultipleActiveResultSets=True";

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
}
