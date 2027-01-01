using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Cocorra.API.Hubs;
using Cocorra.BLL.Base;
using Cocorra.BLL.Services.ChatService;
using Cocorra.BLL.Services.TextRooms;
using Cocorra.DAL.DTOS.TextRoomDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.Tests.Helpers;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using Xunit;

namespace Cocorra.Tests.TextRooms
{
    public class TextRoomMaintenanceTests : IDisposable
    {
        private readonly TextRoomTestHost _host = new();

        public void Dispose() => _host.Dispose();

        [Fact]
        public async Task ProcessRoomLifecycle_ActivatesScheduledRoomWhenOpensAtPasses()
        {
            var admin = await _host.CreateUserAsync(AppRoles.Admin);
            var room = await TextRoomTestFixtures.CreateRoomAsync(
                _host,
                TextRoomTestHost.AdminActor(admin),
                TextRoomTestFixtures.ValidRoomDto(configure: d => d.OpensAt = _host.Clock.UtcNow.AddMinutes(30)));

            Assert.Equal(TextRoomStatus.Scheduled.ToString(), room.Status);

            _host.Clock.Advance(TimeSpan.FromMinutes(29));
            var beforeDue = await _host.With<ITextRoomMaintenance, int>(m => m.ProcessRoomLifecycleAsync());
            Assert.Equal(0, beforeDue);

            _host.Clock.Advance(TimeSpan.FromMinutes(1));
            var onDue = await _host.With<ITextRoomMaintenance, int>(m => m.ProcessRoomLifecycleAsync());
            Assert.Equal(1, onDue);

            var status = await _host.WithDb(db =>
                db.TextRooms.AsNoTracking().Where(r => r.Id == room.RoomId).Select(r => r.Status).SingleAsync());
            Assert.Equal(TextRoomStatus.Active, status);
        }

        [Fact]
        public async Task ProcessRoomLifecycle_ClosesTimedRoomAtClosesAtWithExpiredReasonAndBroadcast()
        {
            var admin = await _host.CreateUserAsync(AppRoles.Admin);
            var room = await TextRoomTestFixtures.CreateRoomAsync(
                _host,
                TextRoomTestHost.AdminActor(admin),
                TextRoomTestFixtures.ValidRoomDto(configureSettings: s =>
                {
                    s.IsAlwaysOn = false;
                    s.DurationMinutes = 60;
                }));

            _host.Clock.Advance(TimeSpan.FromMinutes(59));
            var beforeExpiry = await _host.With<ITextRoomMaintenance, int>(m => m.ProcessRoomLifecycleAsync());
            Assert.Equal(0, beforeExpiry);

            _host.Clock.Advance(TimeSpan.FromMinutes(1));
            var atExpiry = await _host.With<ITextRoomMaintenance, int>(m => m.ProcessRoomLifecycleAsync());
            Assert.Equal(1, atExpiry);

            var entity = await _host.WithDb(db => db.TextRooms.AsNoTracking().SingleAsync(r => r.Id == room.RoomId));
            Assert.Equal(TextRoomStatus.Closed, entity.Status);
            Assert.Equal("Expired", entity.CloseReason);
            Assert.Equal(_host.Clock.UtcNow, entity.ClosedAt);

            var closedBroadcast = Assert.Single(_host.Broadcaster.CallsTo(nameof(ITextRoomBroadcaster.RoomClosedAsync)));
            Assert.Equal(room.RoomId, closedBroadcast[0]);
            Assert.Equal("Expired", closedBroadcast[1]);
        }

        [Fact]
        public async Task ProcessRoomLifecycle_AlwaysOnRoomNeverCloses()
        {
            var admin = await _host.CreateUserAsync(AppRoles.Admin);
            var room = await TextRoomTestFixtures.CreateRoomAsync(
                _host,
                TextRoomTestHost.AdminActor(admin),
                TextRoomTestFixtures.ValidRoomDto(configureSettings: s =>
                {
                    s.IsAlwaysOn = true;
                    s.DurationMinutes = null;
                }));

            _host.Clock.Advance(TimeSpan.FromDays(365));
            var affected = await _host.With<ITextRoomMaintenance, int>(m => m.ProcessRoomLifecycleAsync());

            Assert.Equal(0, affected);
            var entity = await _host.WithDb(db => db.TextRooms.AsNoTracking().SingleAsync(r => r.Id == room.RoomId));
            Assert.Equal(TextRoomStatus.Active, entity.Status);
            Assert.Null(entity.ClosedAt);
        }

        [Fact]
        public async Task ProcessRoomLifecycle_BacklogLargerThanOneBatch_ClosesMostOverdueRoomFirst()
        {
            const int batchLimit = 200;
            var now = _host.Clock.UtcNow;
            var openedAt = now.AddHours(-11);
            // Last by primary key, insertion order and OpensAt index, so only ordering by ClosesAt picks it.
            var longOverdueId = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff");
            await _host.WithDb(async db =>
            {
                for (var i = 0; i < batchLimit; i++)
                    db.TextRooms.Add(DueRoom(Guid.NewGuid(), openedAt, closesAt: now.AddMinutes(-1)));
                await db.SaveChangesAsync();
                db.TextRooms.Add(DueRoom(longOverdueId, openedAt, closesAt: now.AddHours(-10)));
                await db.SaveChangesAsync();
            });

            var closed = await _host.With<ITextRoomMaintenance, int>(m => m.ProcessRoomLifecycleAsync());

            Assert.Equal(batchLimit, closed);
            var longOverdueStatus = await _host.WithDb(db =>
                db.TextRooms.AsNoTracking().Where(r => r.Id == longOverdueId).Select(r => r.Status).SingleAsync());
            Assert.Equal(TextRoomStatus.Closed, longOverdueStatus);

            static TextRoom DueRoom(Guid id, DateTime opensAt, DateTime closesAt) => new()
            {
                Id = id,
                Title = "Backlog room",
                Status = TextRoomStatus.Active,
                OpensAt = opensAt,
                ClosesAt = closesAt,
                Settings = new TextRoomSettings { IsAlwaysOn = false, DurationMinutes = 60 }
            };
        }

        [Fact]
        public async Task CloseRoomByStaff_ClosesWholeOverflowFamily_AndSubsequentUpdateReturnsConflict()
        {
            var admin = await _host.CreateUserAsync(AppRoles.Admin);
            var u1 = await _host.CreateUserAsync(AppRoles.User);
            var u2 = await _host.CreateUserAsync(AppRoles.User);
            var u3 = await _host.CreateUserAsync(AppRoles.User);
            var adminActor = TextRoomTestHost.AdminActor(admin);

            var primary = await TextRoomTestFixtures.CreateRoomAsync(
                _host,
                adminActor,
                TextRoomTestFixtures.ValidRoomDto(configureSettings: s =>
                {
                    s.MaxParticipants = 2;
                    s.AutoOverflowEnabled = true;
                    s.MaxOverflowInstances = 2;
                }));

            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, primary.RoomId, u1.Id, "c1");
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, primary.RoomId, u2.Id, "c2");
            var overflowId = await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, primary.RoomId, u3.Id, "c3");
            Assert.NotEqual(primary.RoomId, overflowId);

            var close = await _host.With<ITextRoomAdminService, Response<string>>(svc =>
                svc.CloseRoomAsync(primary.RoomId, "Scheduled maintenance", adminActor));
            Assert.True(close.Succeeded);

            var family = await _host.WithDb(db =>
                db.TextRooms.AsNoTracking()
                    .Where(r => r.Id == primary.RoomId || r.Id == overflowId)
                    .ToListAsync());
            Assert.Equal(2, family.Count);
            Assert.All(family, r =>
            {
                Assert.Equal(TextRoomStatus.Closed, r.Status);
                Assert.Equal("Scheduled maintenance", r.CloseReason);
                Assert.Equal(_host.Clock.UtcNow, r.ClosedAt);
            });

            var closedRoomIds = _host.Broadcaster
                .CallsTo(nameof(ITextRoomBroadcaster.RoomClosedAsync))
                .Select(args => (Guid)args[0]!)
                .ToHashSet();
            Assert.Contains(primary.RoomId, closedRoomIds);
            Assert.Contains(overflowId, closedRoomIds);

            var updateClosed = await _host.With<ITextRoomAdminService, Response<TextRoomStaffViewDto>>(svc =>
                svc.UpdateRoomAsync(primary.RoomId, TextRoomTestFixtures.ValidRoomDto("Cannot Edit Closed"), adminActor));
            Assert.False(updateClosed.Succeeded);
            Assert.Equal(HttpStatusCode.Conflict, updateClosed.StatusCode);
        }

        [Fact]
        public async Task UpdateRoom_OnLongRunningAlwaysOnRoom_KeepsRotationClockInsteadOfRotatingImmediately()
        {
            var admin = await _host.CreateUserAsync(AppRoles.Admin);
            var actor = TextRoomTestHost.AdminActor(admin);
            var pool = new List<TextRoomTopicDto>
            {
                TextRoomTestFixtures.Topic("Topic A", "Prompt A"),
                TextRoomTestFixtures.Topic("Topic B", "Prompt B")
            };
            TextRoomUpsertDto Dto(string title) => TextRoomTestFixtures.ValidRoomDto(
                title: title,
                configureSettings: s =>
                {
                    s.IsAlwaysOn = true;
                    s.DurationMinutes = null;
                    s.RotateTopicEveryMinutes = 60;
                    s.ClearHistoryOnRotate = true;
                },
                configure: d => d.TopicPool = pool);

            var room = await TextRoomTestFixtures.CreateRoomAsync(_host, actor, Dto("Lobby"));
            _host.Clock.Advance(TimeSpan.FromMinutes(90));
            Assert.Equal(1, await _host.With<ITextRoomMaintenance, int>(m => m.RotateDueTopicsAsync()));
            var rotated = await _host.WithDb(db => db.TextRooms.AsNoTracking().SingleAsync(r => r.Id == room.RoomId));

            var update = await _host.With<ITextRoomAdminService, Response<TextRoomStaffViewDto>>(svc =>
                svc.UpdateRoomAsync(room.RoomId, Dto("Lobby (typo fixed)"), actor));
            Assert.True(update.Succeeded);

            _host.Clock.Advance(TimeSpan.FromMinutes(1));
            Assert.Equal(0, await _host.With<ITextRoomMaintenance, int>(m => m.RotateDueTopicsAsync()));
            var afterEdit = await _host.WithDb(db => db.TextRooms.AsNoTracking().SingleAsync(r => r.Id == room.RoomId));
            Assert.Equal(rotated.NextRotationAt, afterEdit.NextRotationAt);
            Assert.Equal(rotated.HistoryClearedAt, afterEdit.HistoryClearedAt);
        }

        [Fact]
        public async Task UpdateRoom_ChangingRotationInterval_RestartsTheClockFromNow()
        {
            var admin = await _host.CreateUserAsync(AppRoles.Admin);
            var actor = TextRoomTestHost.AdminActor(admin);
            TextRoomUpsertDto Dto(int rotateMinutes) => TextRoomTestFixtures.ValidRoomDto(configureSettings: s =>
            {
                s.IsAlwaysOn = true;
                s.DurationMinutes = null;
                s.RotateTopicEveryMinutes = rotateMinutes;
            });

            var room = await TextRoomTestFixtures.CreateRoomAsync(_host, actor, Dto(60));
            _host.Clock.Advance(TimeSpan.FromMinutes(30));

            await _host.With<ITextRoomAdminService, Response<TextRoomStaffViewDto>>(svc =>
                svc.UpdateRoomAsync(room.RoomId, Dto(120), actor));

            var updated = await _host.WithDb(db => db.TextRooms.AsNoTracking().SingleAsync(r => r.Id == room.RoomId));
            Assert.Equal(_host.Clock.UtcNow.AddMinutes(120), updated.NextRotationAt);
        }

        [Fact]
        public async Task RotateDueTopics_RotatesPoolInOrderAndWraps_ClearsHistoryAndBumpsConfigVersion()
        {
            var admin = await _host.CreateUserAsync(AppRoles.Admin);
            var topicA = TextRoomTestFixtures.Topic("Morning Reflections", "What are you grateful for?");
            var topicB = TextRoomTestFixtures.Topic("Night Wind-Down", "What went well today?", "Plans for tomorrow?");

            var room = await TextRoomTestFixtures.CreateRoomAsync(
                _host,
                TextRoomTestHost.AdminActor(admin),
                TextRoomTestFixtures.ValidRoomDto(
                    title: "Initial Lobby",
                    configureSettings: s =>
                    {
                        s.IsAlwaysOn = true;
                        s.DurationMinutes = null;
                        s.RotateTopicEveryMinutes = 60;
                        s.ClearHistoryOnRotate = true;
                    },
                    configure: d => d.TopicPool = new List<TextRoomTopicDto> { topicA, topicB }));

            var initialVersion = room.ConfigVersion;

            _host.Clock.Advance(TimeSpan.FromMinutes(60));
            var rot1 = await _host.With<ITextRoomMaintenance, int>(m => m.RotateDueTopicsAsync());
            Assert.Equal(1, rot1);

            var after1 = await _host.WithDb(db => db.TextRooms.AsNoTracking().SingleAsync(r => r.Id == room.RoomId));
            Assert.Equal(topicA.Title, after1.Title);
            Assert.Equal(topicA.Prompts, after1.DiscussionPrompts);
            Assert.Equal(_host.Clock.UtcNow, after1.HistoryClearedAt);
            Assert.Equal(initialVersion + 1, after1.ConfigVersion);

            _host.Clock.Advance(TimeSpan.FromMinutes(60));
            var rot2 = await _host.With<ITextRoomMaintenance, int>(m => m.RotateDueTopicsAsync());
            Assert.Equal(1, rot2);

            var after2 = await _host.WithDb(db => db.TextRooms.AsNoTracking().SingleAsync(r => r.Id == room.RoomId));
            Assert.Equal(topicB.Title, after2.Title);
            Assert.Equal(topicB.Prompts, after2.DiscussionPrompts);
            Assert.Equal(_host.Clock.UtcNow, after2.HistoryClearedAt);
            Assert.Equal(initialVersion + 2, after2.ConfigVersion);

            _host.Clock.Advance(TimeSpan.FromMinutes(60));
            var rot3 = await _host.With<ITextRoomMaintenance, int>(m => m.RotateDueTopicsAsync());
            Assert.Equal(1, rot3);

            var after3 = await _host.WithDb(db => db.TextRooms.AsNoTracking().SingleAsync(r => r.Id == room.RoomId));
            Assert.Equal(topicA.Title, after3.Title);
            Assert.Equal(topicA.Prompts, after3.DiscussionPrompts);
            Assert.Equal(initialVersion + 3, after3.ConfigVersion);

            var historyClearedCalls = _host.Broadcaster
                .CallsTo(nameof(ITextRoomBroadcaster.HistoryClearedAsync))
                .Where(args => (Guid)args[0]! == room.RoomId)
                .ToList();
            Assert.Equal(3, historyClearedCalls.Count);

            var configUpdatedCalls = _host.Broadcaster
                .CallsTo(nameof(ITextRoomBroadcaster.ConfigUpdatedAsync))
                .Select(args => (TextRoomClientConfigDto)args[0]!)
                .Where(c => c.RoomId == room.RoomId)
                .ToList();
            Assert.Equal(3, configUpdatedCalls.Count);
            Assert.Equal(initialVersion + 3, configUpdatedCalls[^1].ConfigVersion);
        }

        [Fact]
        public async Task SpawnDueSchedules_SpawnsTopicsInOrderAndClosesPreviousRoomWhenConfigured()
        {
            var admin = await _host.CreateUserAsync(AppRoles.Admin);
            var topic0 = TextRoomTestFixtures.Topic("Session Alpha", "Alpha Q1");
            var topic1 = TextRoomTestFixtures.Topic("Session Beta", "Beta Q1");

            var schedule = await TextRoomTestFixtures.CreateScheduleAsync(
                _host,
                TextRoomTestHost.AdminActor(admin),
                TextRoomTestFixtures.ValidScheduleDto(
                    configureSettings: s =>
                    {
                        s.IsAlwaysOn = false;
                        s.DurationMinutes = 180;
                    },
                    configure: sc =>
                    {
                        sc.SpawnEveryMinutes = 60;
                        sc.ClosePreviousOnSpawn = true;
                        sc.FirstSpawnAt = _host.Clock.UtcNow;
                        sc.TopicPool = new List<TextRoomTopicDto> { topic0, topic1 };
                    }));

            var firstSpawn = await _host.With<ITextRoomMaintenance, int>(m => m.SpawnDueSchedulesAsync());
            Assert.Equal(1, firstSpawn);

            var room1 = await _host.WithDb(db =>
                db.TextRooms.AsNoTracking().SingleAsync(r => r.ScheduleId == schedule.Id));
            Assert.Equal(topic0.Title, room1.Title);
            Assert.Equal(topic0.Prompts, room1.DiscussionPrompts);
            Assert.Equal(TextRoomStatus.Active, room1.Status);

            _host.Clock.Advance(TimeSpan.FromMinutes(60));
            var secondSpawn = await _host.With<ITextRoomMaintenance, int>(m => m.SpawnDueSchedulesAsync());
            Assert.Equal(1, secondSpawn);

            var rooms = await _host.WithDb(db =>
                db.TextRooms.AsNoTracking()
                    .Where(r => r.ScheduleId == schedule.Id)
                    .OrderBy(r => r.OpensAt)
                    .ToListAsync());
            Assert.Equal(2, rooms.Count);
            Assert.Equal(TextRoomStatus.Closed, rooms[0].Status);
            Assert.Equal(topic1.Title, rooms[1].Title);
            Assert.Equal(topic1.Prompts, rooms[1].DiscussionPrompts);
            Assert.Equal(TextRoomStatus.Active, rooms[1].Status);
        }

        [Fact]
        public async Task SpawnDueSchedules_DisabledSchedule_SpawnsNothing()
        {
            var admin = await _host.CreateUserAsync(AppRoles.Admin);

            await TextRoomTestFixtures.CreateScheduleAsync(
                _host,
                TextRoomTestHost.AdminActor(admin),
                TextRoomTestFixtures.ValidScheduleDto(configure: sc =>
                {
                    sc.IsEnabled = false;
                    sc.FirstSpawnAt = _host.Clock.UtcNow;
                }));

            var spawned = await _host.With<ITextRoomMaintenance, int>(m => m.SpawnDueSchedulesAsync());

            Assert.Equal(0, spawned);
            var roomCount = await _host.WithDb(db => db.TextRooms.CountAsync());
            Assert.Equal(0, roomCount);
        }

        [Fact]
        public async Task SpawnDueSchedules_OutsideCairoWindow_SkipsSpawnAndAdvancesNextSpawnAt()
        {
            var admin = await _host.CreateUserAsync(AppRoles.Admin);
            var cairo0830Utc = TextRoomTestFixtures.CairoLocalToUtc(2026, 11, 28, 8, 30);
            _host.Clock.Set(new DateTimeOffset(cairo0830Utc, TimeSpan.Zero));

            var schedule = await TextRoomTestFixtures.CreateScheduleAsync(
                _host,
                TextRoomTestHost.AdminActor(admin),
                TextRoomTestFixtures.ValidScheduleDto(configure: sc =>
                {
                    sc.SpawnEveryMinutes = 60;
                    sc.WindowStartMinuteOfDay = 9 * 60;
                    sc.WindowEndMinuteOfDay = 17 * 60;
                    sc.FirstSpawnAt = cairo0830Utc;
                }));

            var outsideCount = await _host.With<ITextRoomMaintenance, int>(m => m.SpawnDueSchedulesAsync());
            Assert.Equal(0, outsideCount);
            Assert.Equal(0, await _host.WithDb(db => db.TextRooms.CountAsync()));

            var nextSpawnAt = await _host.WithDb(db =>
                db.TextRoomSchedules.AsNoTracking()
                    .Where(s => s.Id == schedule.Id)
                    .Select(s => s.NextSpawnAt)
                    .SingleAsync());
            Assert.True(nextSpawnAt > cairo0830Utc);

            // Advancing to the updated NextSpawnAt (Cairo 09:30) falls inside 09:00-17:00.
            _host.Clock.Set(new DateTimeOffset(nextSpawnAt, TimeSpan.Zero));
            var insideCount = await _host.With<ITextRoomMaintenance, int>(m => m.SpawnDueSchedulesAsync());
            Assert.Equal(1, insideCount);
        }

        [Fact]
        public async Task SpawnDueSchedules_MidnightWrappingCairoWindow_SpawnsAt2300Cairo()
        {
            var admin = await _host.CreateUserAsync(AppRoles.Admin);
            var cairo2300Utc = TextRoomTestFixtures.CairoLocalToUtc(2026, 11, 28, 23, 0);
            _host.Clock.Set(new DateTimeOffset(cairo2300Utc, TimeSpan.Zero));

            await TextRoomTestFixtures.CreateScheduleAsync(
                _host,
                TextRoomTestHost.AdminActor(admin),
                TextRoomTestFixtures.ValidScheduleDto(configure: sc =>
                {
                    sc.SpawnEveryMinutes = 60;
                    sc.WindowStartMinuteOfDay = 22 * 60;
                    sc.WindowEndMinuteOfDay = 2 * 60;
                    sc.FirstSpawnAt = cairo2300Utc;
                }));

            var spawned = await _host.With<ITextRoomMaintenance, int>(m => m.SpawnDueSchedulesAsync());

            Assert.Equal(1, spawned);
            Assert.Equal(1, await _host.WithDb(db => db.TextRooms.CountAsync()));
        }

        [Fact]
        public async Task SpawnDueSchedules_AfterTenHourClockJump_SpawnsOnceWithoutBurstAndAdvancesNextSpawnAtToFuture()
        {
            var admin = await _host.CreateUserAsync(AppRoles.Admin);
            var start = _host.Clock.UtcNow;

            var schedule = await TextRoomTestFixtures.CreateScheduleAsync(
                _host,
                TextRoomTestHost.AdminActor(admin),
                TextRoomTestFixtures.ValidScheduleDto(configure: sc =>
                {
                    sc.SpawnEveryMinutes = 60;
                    sc.ClosePreviousOnSpawn = false;
                    sc.FirstSpawnAt = start;
                }));

            _host.Clock.Advance(TimeSpan.FromHours(10).Add(TimeSpan.FromMinutes(5)));

            var firstPass = await _host.With<ITextRoomMaintenance, int>(m => m.SpawnDueSchedulesAsync());
            var secondPass = await _host.With<ITextRoomMaintenance, int>(m => m.SpawnDueSchedulesAsync());

            Assert.Equal(1, firstPass);
            Assert.Equal(0, secondPass);
            Assert.Equal(1, await _host.WithDb(db => db.TextRooms.CountAsync(r => r.ScheduleId == schedule.Id)));

            var nextSpawnAt = await _host.WithDb(db =>
                db.TextRoomSchedules.AsNoTracking()
                    .Where(s => s.Id == schedule.Id)
                    .Select(s => s.NextSpawnAt)
                    .SingleAsync());
            Assert.True(nextSpawnAt > _host.Clock.UtcNow);
        }

        [Fact]
        public async Task PurgeExpiredMessages_DeletesOldUnreported_KeepsReportedAndYounger()
        {
            var admin = await _host.CreateUserAsync(AppRoles.Admin);
            var sender = await _host.CreateUserAsync(AppRoles.User);
            var room = await TextRoomTestFixtures.CreateRoomAsync(_host, TextRoomTestHost.AdminActor(admin));
            var now = _host.Clock.UtcNow;

            var ids = await _host.WithDb(async db =>
            {
                var oldUnreported = new TextRoomMessage
                {
                    TextRoomId = room.RoomId,
                    SenderId = sender.Id,
                    Content = "purge-me",
                    CreatedAt = now.AddHours(-73),
                    IsReported = false
                };
                var oldReported = new TextRoomMessage
                {
                    TextRoomId = room.RoomId,
                    SenderId = sender.Id,
                    Content = "keep-reported",
                    CreatedAt = now.AddHours(-73),
                    IsReported = true
                };
                var youngUnreported = new TextRoomMessage
                {
                    TextRoomId = room.RoomId,
                    SenderId = sender.Id,
                    Content = "keep-young",
                    CreatedAt = now.AddHours(-71),
                    IsReported = false
                };

                db.TextRoomMessages.AddRange(oldUnreported, oldReported, youngUnreported);
                await db.SaveChangesAsync();
                return (oldUnreported.Id, oldReported.Id, youngUnreported.Id);
            });

            var purged = await _host.With<ITextRoomMaintenance, int>(m => m.PurgeExpiredMessagesAsync());

            Assert.Equal(1, purged);
            var remainingIds = await _host.WithDb(db =>
                db.TextRoomMessages.AsNoTracking().Select(m => m.Id).ToListAsync());

            Assert.DoesNotContain(ids.Item1, remainingIds);
            Assert.Contains(ids.Item2, remainingIds);
            Assert.Contains(ids.Item3, remainingIds);
        }

        [Fact]
        public async Task PurgeExpiredMessages_RoomRetentionOverridesGlobalDefaultInBothDirections()
        {
            var admin = await _host.CreateUserAsync(AppRoles.Admin);
            var sender = await _host.CreateUserAsync(AppRoles.User);
            var adminActor = TextRoomTestHost.AdminActor(admin);

            var shortRetentionRoom = await TextRoomTestFixtures.CreateRoomAsync(
                _host,
                adminActor,
                TextRoomTestFixtures.ValidRoomDto("Short Retention", s => s.MessageRetentionHours = 2));
            var longRetentionRoom = await TextRoomTestFixtures.CreateRoomAsync(
                _host,
                adminActor,
                TextRoomTestFixtures.ValidRoomDto("Long Retention", s => s.MessageRetentionHours = 200));

            var now = _host.Clock.UtcNow;
            var ids = await _host.WithDb(async db =>
            {
                // 10h is older than room override (2h) despite being younger than the 72h global default.
                var shortRoomMsg = new TextRoomMessage
                {
                    TextRoomId = shortRetentionRoom.RoomId,
                    SenderId = sender.Id,
                    Content = "short-override-expired",
                    CreatedAt = now.AddHours(-10),
                    IsReported = false
                };
                // 100h is older than the 72h global default but within room override (200h).
                var longRoomMsg = new TextRoomMessage
                {
                    TextRoomId = longRetentionRoom.RoomId,
                    SenderId = sender.Id,
                    Content = "long-override-retained",
                    CreatedAt = now.AddHours(-100),
                    IsReported = false
                };

                db.TextRoomMessages.AddRange(shortRoomMsg, longRoomMsg);
                await db.SaveChangesAsync();
                return (shortRoomMsg.Id, longRoomMsg.Id);
            });

            var purged = await _host.With<ITextRoomMaintenance, int>(m => m.PurgeExpiredMessagesAsync());

            Assert.Equal(1, purged);
            var remainingIds = await _host.WithDb(db =>
                db.TextRoomMessages.AsNoTracking().Select(m => m.Id).ToListAsync());

            Assert.DoesNotContain(ids.Item1, remainingIds);
            Assert.Contains(ids.Item2, remainingIds);
        }

        [Fact]
        public async Task CloseRoomByStaff_ClearsPresenceAcrossFamily_SendsClosedBeforeClearing_AndHandlesLaterLeaveAndDisconnect()
        {
            var observedDuringClose = new List<(Guid RoomId, string Reason, int OnlineCount)>();
            var broadcaster = new ObservingBroadcaster(
                onRoomClosed: (roomId, reason, tracker) =>
                    observedDuringClose.Add((roomId, reason, tracker.GetOnlineCount(roomId))));

            using var host = new TextRoomTestHost(services =>
                services.Replace(ServiceDescriptor.Singleton<ITextRoomBroadcaster>(broadcaster)));
            var tracker = host.Services.GetRequiredService<ITextRoomPresenceTracker>();
            broadcaster.Tracker = tracker;

            var admin = await host.CreateUserAsync(AppRoles.Admin);
            var u1 = await host.CreateUserAsync(AppRoles.User);
            var u2 = await host.CreateUserAsync(AppRoles.User);
            var u3 = await host.CreateUserAsync(AppRoles.User);
            var staff = await host.CreateUserAsync(AppRoles.Moderator);
            var adminActor = TextRoomTestHost.AdminActor(admin);

            var primary = await TextRoomTestFixtures.CreateRoomAsync(
                host,
                adminActor,
                TextRoomTestFixtures.ValidRoomDto(configureSettings: s =>
                {
                    s.MaxParticipants = 2;
                    s.AutoOverflowEnabled = true;
                    s.MaxOverflowInstances = 2;
                }));
            var unrelated = await TextRoomTestFixtures.CreateRoomAsync(
                host, adminActor, TextRoomTestFixtures.ValidRoomDto("Unrelated Room"));

            await TextRoomTestFixtures.JoinAndGoOnlineAsync(host, primary.RoomId, u1.Id, "c-u1");
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(host, primary.RoomId, u2.Id, "c-u2-shared");
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(host, unrelated.RoomId, u2.Id, "c-u2-shared");
            var overflowId = await TextRoomTestFixtures.JoinAndGoOnlineAsync(host, primary.RoomId, u3.Id, "c-u3");
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(host, overflowId, staff.Id, "c-staff", isStaff: true);
            Assert.NotEqual(primary.RoomId, overflowId);
            Assert.Equal(4, tracker.GetGlobalOnlineUserCount());

            var presenceBeforeClose = broadcaster.PresenceRoomIds.Count;
            var close = await host.With<ITextRoomAdminService, Response<string>>(svc =>
                svc.CloseRoomAsync(primary.RoomId, "Closing family", adminActor));
            Assert.True(close.Succeeded);

            Assert.Equal(2, observedDuringClose.Count);
            Assert.Contains((primary.RoomId, "Closing family", 2), observedDuringClose);
            Assert.Contains((overflowId, "Closing family", 2), observedDuringClose);

            Assert.Equal(0, tracker.GetOnlineCount(primary.RoomId));
            Assert.Empty(tracker.GetRoomMembers(primary.RoomId));
            Assert.Equal(0, tracker.GetOnlineCount(overflowId));
            Assert.Empty(tracker.GetRoomMembers(overflowId));
            Assert.Equal(1, tracker.GetOnlineCount(unrelated.RoomId));
            Assert.True(tracker.IsOnline(unrelated.RoomId, u2.Id));
            Assert.Equal(1, tracker.GetGlobalOnlineUserCount());

            await host.With<ITextRoomService, bool>(async svc =>
            {
                await svc.LeaveAsync(primary.RoomId, u1.Id, "c-u1");
                await svc.DisconnectAsync("c-u1");
                await svc.DisconnectAsync("c-staff");
                await svc.DisconnectAsync("c-u2-shared");
                return true;
            });

            var presenceAfterClose = broadcaster.PresenceRoomIds.Skip(presenceBeforeClose).ToList();
            Assert.Equal(new[] { unrelated.RoomId }, presenceAfterClose);
            Assert.Equal(0, tracker.GetOnlineCount(primary.RoomId));
            Assert.Equal(0, tracker.GetOnlineCount(overflowId));
            Assert.Equal(0, tracker.GetOnlineCount(unrelated.RoomId));
            Assert.Equal(0, tracker.GetGlobalOnlineUserCount());
        }

        [Fact]
        public async Task CloseRoomByStaff_FailedSave_KeepsPresenceAndSendsNoRoomClosed()
        {
            var interceptor = new FailingCommandInterceptor(sql =>
                sql.TrimStart().StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase)
                && sql.Contains("TextRooms", StringComparison.OrdinalIgnoreCase));
            using var host = new TextRoomTestHost(configureDb: o => o.AddInterceptors(interceptor));
            var tracker = host.Services.GetRequiredService<ITextRoomPresenceTracker>();

            var admin = await host.CreateUserAsync(AppRoles.Admin);
            var u1 = await host.CreateUserAsync(AppRoles.User);
            var u2 = await host.CreateUserAsync(AppRoles.User);
            var u3 = await host.CreateUserAsync(AppRoles.User);
            var adminActor = TextRoomTestHost.AdminActor(admin);

            var primary = await TextRoomTestFixtures.CreateRoomAsync(
                host,
                adminActor,
                TextRoomTestFixtures.ValidRoomDto(configureSettings: s =>
                {
                    s.MaxParticipants = 2;
                    s.AutoOverflowEnabled = true;
                    s.MaxOverflowInstances = 2;
                }));

            await TextRoomTestFixtures.JoinAndGoOnlineAsync(host, primary.RoomId, u1.Id, "c1");
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(host, primary.RoomId, u2.Id, "c2");
            var overflowId = await TextRoomTestFixtures.JoinAndGoOnlineAsync(host, primary.RoomId, u3.Id, "c3");

            interceptor.Armed = true;
            var error = await Assert.ThrowsAsync<DbUpdateException>(() =>
                host.With<ITextRoomAdminService, Response<string>>(svc =>
                    svc.CloseRoomAsync(primary.RoomId, "Will fail", adminActor)));
            Assert.IsType<InvalidOperationException>(error.InnerException);
            interceptor.Armed = false;

            Assert.Equal(2, tracker.GetOnlineCount(primary.RoomId));
            Assert.Equal(1, tracker.GetOnlineCount(overflowId));
            Assert.Equal(3, tracker.GetGlobalOnlineUserCount());
            Assert.Empty(host.Broadcaster.CallsTo(nameof(ITextRoomBroadcaster.RoomClosedAsync)));
            var statuses = await host.WithDb(db =>
                db.TextRooms.AsNoTracking()
                    .Where(r => r.Id == primary.RoomId || r.Id == overflowId)
                    .Select(r => r.Status)
                    .ToListAsync());
            Assert.All(statuses, s => Assert.Equal(TextRoomStatus.Active, s));
        }

        [Fact]
        public async Task CloseRoomByStaff_RefusedRole_LeavesRoomAndPresenceUntouched()
        {
            var admin = await _host.CreateUserAsync(AppRoles.Admin);
            var moderator = await _host.CreateUserAsync(AppRoles.Moderator);
            var member = await _host.CreateUserAsync(AppRoles.User);
            var tracker = _host.Services.GetRequiredService<ITextRoomPresenceTracker>();

            var room = await TextRoomTestFixtures.CreateRoomAsync(_host, TextRoomTestHost.AdminActor(admin));
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, room.RoomId, member.Id, "c-member");

            var response = await _host.With<ITextRoomAdminService, Response<string>>(svc =>
                svc.CloseRoomAsync(room.RoomId, "Not allowed", TextRoomTestHost.ModeratorActor(moderator)));

            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Equal(1, tracker.GetOnlineCount(room.RoomId));
            Assert.Equal(1, tracker.GetGlobalOnlineUserCount());
            Assert.Empty(_host.Broadcaster.CallsTo(nameof(ITextRoomBroadcaster.RoomClosedAsync)));
            var status = await _host.WithDb(db =>
                db.TextRooms.AsNoTracking().Where(r => r.Id == room.RoomId).Select(r => r.Status).SingleAsync());
            Assert.Equal(TextRoomStatus.Active, status);
        }

        [Fact]
        public async Task SpawnDueSchedules_ClosePreviousOnSpawn_SendsClosedBeforeClearingPresence_AndFailedSaveKeepsPresence()
        {
            var observedDuringClose = new List<(Guid RoomId, string Reason, int OnlineCount)>();
            var broadcaster = new ObservingBroadcaster(
                onRoomClosed: (roomId, reason, tracker) =>
                    observedDuringClose.Add((roomId, reason, tracker.GetOnlineCount(roomId))));
            var interceptor = new FailingCommandInterceptor(sql =>
                sql.TrimStart().StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase)
                && sql.Contains("TextRooms", StringComparison.OrdinalIgnoreCase));

            using var host = new TextRoomTestHost(
                configure: services => services.Replace(ServiceDescriptor.Singleton<ITextRoomBroadcaster>(broadcaster)),
                configureDb: o => o.AddInterceptors(interceptor));
            var tracker = host.Services.GetRequiredService<ITextRoomPresenceTracker>();
            broadcaster.Tracker = tracker;

            var admin = await host.CreateUserAsync(AppRoles.Admin);
            var u1 = await host.CreateUserAsync(AppRoles.User);
            var u2 = await host.CreateUserAsync(AppRoles.User);
            var staff = await host.CreateUserAsync(AppRoles.Moderator);
            var adminActor = TextRoomTestHost.AdminActor(admin);

            var unrelated = await TextRoomTestFixtures.CreateRoomAsync(
                host, adminActor, TextRoomTestFixtures.ValidRoomDto("Unrelated"));
            var schedule = await TextRoomTestFixtures.CreateScheduleAsync(
                host,
                adminActor,
                TextRoomTestFixtures.ValidScheduleDto(
                    configureSettings: s =>
                    {
                        s.IsAlwaysOn = false;
                        s.DurationMinutes = 180;
                    },
                    configure: sc =>
                    {
                        sc.SpawnEveryMinutes = 60;
                        sc.ClosePreviousOnSpawn = true;
                        sc.FirstSpawnAt = host.Clock.UtcNow;
                    }));

            Assert.Equal(1, await host.With<ITextRoomMaintenance, int>(m => m.SpawnDueSchedulesAsync()));
            var room1 = await host.WithDb(db =>
                db.TextRooms.AsNoTracking().SingleAsync(r => r.ScheduleId == schedule.Id));

            await TextRoomTestFixtures.JoinAndGoOnlineAsync(host, room1.Id, u1.Id, "r1-u1");
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(host, room1.Id, u2.Id, "r1-u2");
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(host, unrelated.RoomId, u2.Id, "unrel-u2");
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(host, room1.Id, staff.Id, "r1-staff", isStaff: true);

            host.Clock.Advance(TimeSpan.FromMinutes(60));
            Assert.Equal(1, await host.With<ITextRoomMaintenance, int>(m => m.SpawnDueSchedulesAsync()));

            var closedCall = Assert.Single(observedDuringClose);
            Assert.Equal((room1.Id, "Replaced by scheduled room", 3), closedCall);
            Assert.Equal(0, tracker.GetOnlineCount(room1.Id));
            Assert.Empty(tracker.GetRoomMembers(room1.Id));
            Assert.Equal(1, tracker.GetOnlineCount(unrelated.RoomId));
            Assert.Equal(1, tracker.GetGlobalOnlineUserCount());

            var presenceBeforeDisconnect = broadcaster.PresenceRoomIds.Count;
            await host.With<ITextRoomService, bool>(async svc =>
            {
                await svc.DisconnectAsync("r1-u1");
                return true;
            });
            Assert.Equal(presenceBeforeDisconnect, broadcaster.PresenceRoomIds.Count);

            var room2 = await host.WithDb(db =>
                db.TextRooms.AsNoTracking().SingleAsync(r => r.ScheduleId == schedule.Id && r.Status == TextRoomStatus.Active));
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(host, room2.Id, u1.Id, "r2-u1");

            observedDuringClose.Clear();
            host.Clock.Advance(TimeSpan.FromMinutes(60));
            interceptor.Armed = true;
            var error = await Assert.ThrowsAsync<DbUpdateException>(() =>
                host.With<ITextRoomMaintenance, int>(m => m.SpawnDueSchedulesAsync()));
            Assert.IsType<InvalidOperationException>(error.InnerException);
            interceptor.Armed = false;

            Assert.Empty(observedDuringClose);
            Assert.Equal(1, tracker.GetOnlineCount(room2.Id));
            Assert.Equal(2, tracker.GetGlobalOnlineUserCount());
            var room2Status = await host.WithDb(db =>
                db.TextRooms.AsNoTracking().Where(r => r.Id == room2.Id).Select(r => r.Status).SingleAsync());
            Assert.Equal(TextRoomStatus.Active, room2Status);
        }

        [Fact]
        public async Task ProcessRoomLifecycle_ExpiredRoom_SendsClosedBeforeClearingPresenceAndClearsTracker()
        {
            var observedDuringClose = new List<(Guid RoomId, string Reason, int OnlineCount)>();
            var broadcaster = new ObservingBroadcaster(
                onRoomClosed: (roomId, reason, tracker) =>
                    observedDuringClose.Add((roomId, reason, tracker.GetOnlineCount(roomId))));

            using var host = new TextRoomTestHost(services =>
                services.Replace(ServiceDescriptor.Singleton<ITextRoomBroadcaster>(broadcaster)));
            var tracker = host.Services.GetRequiredService<ITextRoomPresenceTracker>();
            broadcaster.Tracker = tracker;

            var admin = await host.CreateUserAsync(AppRoles.Admin);
            var member = await host.CreateUserAsync(AppRoles.User);
            var room = await TextRoomTestFixtures.CreateRoomAsync(
                host,
                TextRoomTestHost.AdminActor(admin),
                TextRoomTestFixtures.ValidRoomDto(configureSettings: s =>
                {
                    s.IsAlwaysOn = false;
                    s.DurationMinutes = 30;
                }));
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(host, room.RoomId, member.Id, "exp-c1");

            host.Clock.Advance(TimeSpan.FromMinutes(30));
            Assert.Equal(1, await host.With<ITextRoomMaintenance, int>(m => m.ProcessRoomLifecycleAsync()));

            var closedCall = Assert.Single(observedDuringClose);
            Assert.Equal((room.RoomId, "Expired", 1), closedCall);
            Assert.Equal(0, tracker.GetOnlineCount(room.RoomId));
            Assert.Empty(tracker.GetRoomMembers(room.RoomId));
            Assert.Equal(0, tracker.GetGlobalOnlineUserCount());
        }

        [Fact]
        public async Task HubJoinTextRoom_CloseCompletesBetweenJoinAsyncAndAddToGroup_ReturnsClosedWithEmptyGroupAndPresence()
        {
            var admin = await _host.CreateUserAsync(AppRoles.Admin);
            var joiner = await _host.CreateUserAsync(AppRoles.User);
            var adminActor = TextRoomTestHost.AdminActor(admin);
            var tracker = _host.Services.GetRequiredService<ITextRoomPresenceTracker>();

            var room = await TextRoomTestFixtures.CreateRoomAsync(_host, adminActor);
            var groupMembers = new HashSet<(string ConnectionId, string Group)>();
            var groups = new Mock<IGroupManager>();
            groups
                .Setup(g => g.AddToGroupAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns(async (string connId, string group, CancellationToken _) =>
                {
                    var close = await _host.With<ITextRoomAdminService, Response<string>>(svc =>
                        svc.CloseRoomAsync(room.RoomId, "Closed mid-join", adminActor));
                    Assert.True(close.Succeeded);
                    groupMembers.Add((connId, group));
                });
            groups
                .Setup(g => g.RemoveFromGroupAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns((string connId, string group, CancellationToken _) =>
                {
                    groupMembers.Remove((connId, group));
                    return Task.CompletedTask;
                });

            var presenceBefore = _host.Broadcaster.CallsTo(nameof(ITextRoomBroadcaster.PresenceChangedAsync)).Count;
            await using var scope = _host.CreateScope();
            var hub = CreateTextRoomHub(
                scope.ServiceProvider.GetRequiredService<ITextRoomService>(),
                scope.ServiceProvider.GetRequiredService<ITextRoomModerationService>(),
                joiner.Id,
                "join-conn",
                groups.Object);

            var result = await hub.JoinTextRoom(room.RoomId);

            Assert.Equal(TextRoomJoinStatus.Closed, result.Status);
            Assert.Empty(groupMembers);
            Assert.Equal(0, tracker.GetOnlineCount(room.RoomId));
            Assert.Empty(tracker.GetRoomMembers(room.RoomId));
            Assert.Equal(0, tracker.GetGlobalOnlineUserCount());
            // Only the initial join-went-online call before CloseRoomAsync ran; cleanup LeaveAsync emitted nothing.
            Assert.Equal(
                presenceBefore + 1,
                _host.Broadcaster.CallsTo(nameof(ITextRoomBroadcaster.PresenceChangedAsync)).Count);
        }

        [Fact]
        public async Task HubJoinTextRoom_CloseAlreadyCommittedBeforeJoinRuns_ReturnsClosedWithoutPresenceOrGroupJoin()
        {
            var closeEnteredBroadcast = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseClose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var broadcaster = new ObservingBroadcaster(
                onRoomClosed: async (_, _, _) =>
                {
                    closeEnteredBroadcast.TrySetResult();
                    await releaseClose.Task;
                });

            using var host = new TextRoomTestHost(services =>
                services.Replace(ServiceDescriptor.Singleton<ITextRoomBroadcaster>(broadcaster)));
            var tracker = host.Services.GetRequiredService<ITextRoomPresenceTracker>();
            broadcaster.Tracker = tracker;

            var admin = await host.CreateUserAsync(AppRoles.Admin);
            var existing = await host.CreateUserAsync(AppRoles.User);
            var joiner = await host.CreateUserAsync(AppRoles.User);
            var adminActor = TextRoomTestHost.AdminActor(admin);

            var room = await TextRoomTestFixtures.CreateRoomAsync(host, adminActor);
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(host, room.RoomId, existing.Id, "existing-c");

            var closeTask = Task.Run(() => host.With<ITextRoomAdminService, Response<string>>(svc =>
                svc.CloseRoomAsync(room.RoomId, "Closing first", adminActor)));
            await closeEnteredBroadcast.Task;

            var groups = new Mock<IGroupManager>();
            await using var scope = host.CreateScope();
            var hub = CreateTextRoomHub(
                scope.ServiceProvider.GetRequiredService<ITextRoomService>(),
                scope.ServiceProvider.GetRequiredService<ITextRoomModerationService>(),
                joiner.Id,
                "late-joiner",
                groups.Object);

            var joinResult = await hub.JoinTextRoom(room.RoomId);

            Assert.Equal(TextRoomJoinStatus.Closed, joinResult.Status);
            groups.Verify(
                g => g.AddToGroupAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
                Times.Never);
            Assert.False(tracker.IsOnline(room.RoomId, joiner.Id));
            Assert.Equal(1, tracker.GetOnlineCount(room.RoomId));

            releaseClose.TrySetResult();
            Assert.True((await closeTask).Succeeded);
            Assert.Equal(0, tracker.GetOnlineCount(room.RoomId));
            Assert.Empty(tracker.GetRoomMembers(room.RoomId));
            Assert.Equal(0, tracker.GetGlobalOnlineUserCount());
        }

        [Fact]
        public async Task HubJoinTextRoom_JoinHoldsFamilyLockWhileCloseStarts_CloseWaitsAndClearsJoinedUser()
        {
            var observedDuringClose = new List<int>();
            var gateInterceptor = new JoinBeforeCloseGateInterceptor();
            var broadcaster = new ObservingBroadcaster(
                onRoomClosed: (roomId, _, tracker) => observedDuringClose.Add(tracker.GetOnlineCount(roomId)));

            using var host = new TextRoomTestHost(
                configure: services => services.Replace(ServiceDescriptor.Singleton<ITextRoomBroadcaster>(broadcaster)),
                configureDb: o => o.AddInterceptors(gateInterceptor));
            var tracker = host.Services.GetRequiredService<ITextRoomPresenceTracker>();
            broadcaster.Tracker = tracker;

            var admin = await host.CreateUserAsync(AppRoles.Admin);
            var joiner = await host.CreateUserAsync(AppRoles.User);
            var adminActor = TextRoomTestHost.AdminActor(admin);
            var room = await TextRoomTestFixtures.CreateRoomAsync(host, adminActor);

            var groups = new Mock<IGroupManager>();
            gateInterceptor.ArmJoinPause();

            var joinTask = Task.Run(async () =>
            {
                await using var scope = host.CreateScope();
                var hub = CreateTextRoomHub(
                    scope.ServiceProvider.GetRequiredService<ITextRoomService>(),
                    scope.ServiceProvider.GetRequiredService<ITextRoomModerationService>(),
                    joiner.Id,
                    "first-joiner",
                    groups.Object);
                return await hub.JoinTextRoom(room.RoomId);
            });

            await gateInterceptor.JoinPaused.Task;
            gateInterceptor.ArmCloseLookupSignal();

            var closeTask = Task.Run(() => host.With<ITextRoomAdminService, Response<string>>(svc =>
                svc.CloseRoomAsync(room.RoomId, "Close after lock", adminActor)));

            await gateInterceptor.CloseReachedLookup.Task;
            gateInterceptor.ReleaseJoin();

            var joinResult = await joinTask;
            var closeResult = await closeTask;

            Assert.True(closeResult.Succeeded);
            Assert.True(joinResult.Status is TextRoomJoinStatus.Joined or TextRoomJoinStatus.Closed);
            Assert.Equal(new[] { 1 }, observedDuringClose);
            Assert.Equal(0, tracker.GetOnlineCount(room.RoomId));
            Assert.Empty(tracker.GetRoomMembers(room.RoomId));
            Assert.Equal(0, tracker.GetGlobalOnlineUserCount());
            var status = await host.WithDb(db =>
                db.TextRooms.AsNoTracking().Where(r => r.Id == room.RoomId).Select(r => r.Status).SingleAsync());
            Assert.Equal(TextRoomStatus.Closed, status);
        }

        private static TextRoomHub CreateTextRoomHub(
            ITextRoomService textRoomService,
            ITextRoomModerationService moderationService,
            Guid userId,
            string connectionId,
            IGroupManager groups)
        {
            var claims = new List<Claim>
            {
                new(ClaimTypes.NameIdentifier, userId.ToString()),
                new(ClaimTypes.Role, AppRoles.User)
            };
            var context = new Mock<HubCallerContext>();
            context.SetupGet(c => c.ConnectionId).Returns(connectionId);
            context.SetupGet(c => c.UserIdentifier).Returns(userId.ToString());
            context.SetupGet(c => c.User).Returns(new ClaimsPrincipal(new ClaimsIdentity(claims, "Test")));

            return new TextRoomHub(textRoomService, moderationService, Mock.Of<IDirectMessageNotifier>())
            {
                Context = context.Object,
                Groups = groups
            };
        }

        private sealed class ObservingBroadcaster : ITextRoomBroadcaster
        {
            private readonly Func<Guid, string, ITextRoomPresenceTracker, Task> _onRoomClosed;
            private readonly List<Guid> _presenceRoomIds = new();
            private readonly Lock _sync = new();

            public ObservingBroadcaster(Action<Guid, string, ITextRoomPresenceTracker> onRoomClosed)
                : this((roomId, reason, tracker) =>
                {
                    onRoomClosed(roomId, reason, tracker);
                    return Task.CompletedTask;
                })
            {
            }

            public ObservingBroadcaster(Func<Guid, string, ITextRoomPresenceTracker, Task> onRoomClosed) =>
                _onRoomClosed = onRoomClosed;

            public ITextRoomPresenceTracker Tracker { get; set; } = null!;

            public IReadOnlyList<Guid> PresenceRoomIds
            {
                get
                {
                    lock (_sync)
                        return _presenceRoomIds.ToList();
                }
            }

            public Task MessageReceivedAsync(TextRoomMessageDto message, IReadOnlyList<string>? excludedConnectionIds = null) =>
                Task.CompletedTask;

            public Task MessageDeletedAsync(Guid roomId, long messageId) => Task.CompletedTask;

            public Task ConfigUpdatedAsync(TextRoomClientConfigDto config) => Task.CompletedTask;

            public Task PresenceChangedAsync(Guid roomId, int onlineCount, int totalParticipants, bool visibleToUsers)
            {
                lock (_sync)
                    _presenceRoomIds.Add(roomId);
                return Task.CompletedTask;
            }

            public Task RoomClosedAsync(Guid roomId, string reason) => _onRoomClosed(roomId, reason, Tracker);

            public Task HistoryClearedAsync(Guid roomId) => Task.CompletedTask;

            public Task UserMutedAsync(Guid roomId, Guid userId, DateTime mutedUntil, string reason) => Task.CompletedTask;

            public Task UserKickedAsync(Guid roomId, Guid userId, string reason, IReadOnlyList<string> connectionIds) =>
                Task.CompletedTask;

            public Task RoomListChangedAsync() => Task.CompletedTask;
        }

        private sealed class FailingCommandInterceptor : DbCommandInterceptor
        {
            private readonly Func<string, bool> _shouldFail;

            public FailingCommandInterceptor(Func<string, bool> shouldFail) => _shouldFail = shouldFail;

            public bool Armed { get; set; }

            public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
                DbCommand command,
                CommandEventData eventData,
                InterceptionResult<DbDataReader> result,
                CancellationToken cancellationToken = default)
            {
                if (Armed && _shouldFail(command.CommandText))
                    throw new InvalidOperationException("Simulated database failure.");

                return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
            }

            public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
                DbCommand command,
                CommandEventData eventData,
                InterceptionResult<int> result,
                CancellationToken cancellationToken = default)
            {
                if (Armed && _shouldFail(command.CommandText))
                    throw new InvalidOperationException("Simulated database failure.");

                return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
            }
        }

        private sealed class JoinBeforeCloseGateInterceptor : DbCommandInterceptor
        {
            private int _armJoinPause;
            private int _armCloseLookup;
            private readonly TaskCompletionSource _joinPaused = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource _releaseJoin = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource _closeReachedLookup = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public TaskCompletionSource JoinPaused => _joinPaused;
            public TaskCompletionSource CloseReachedLookup => _closeReachedLookup;

            public void ArmJoinPause() => Volatile.Write(ref _armJoinPause, 1);

            public void ArmCloseLookupSignal() => Volatile.Write(ref _armCloseLookup, 1);

            public void ReleaseJoin() => _releaseJoin.TrySetResult();

            public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
                DbCommand command,
                CommandEventData eventData,
                InterceptionResult<DbDataReader> result,
                CancellationToken cancellationToken = default)
            {
                if (command.CommandText.Contains("TextRoomParticipants", StringComparison.OrdinalIgnoreCase)
                    && Interlocked.Exchange(ref _armJoinPause, 0) == 1)
                {
                    _joinPaused.TrySetResult();
                    await _releaseJoin.Task.WaitAsync(cancellationToken);
                }

                return await base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
            }

            public override ValueTask<DbDataReader> ReaderExecutedAsync(
                DbCommand command,
                CommandExecutedEventData eventData,
                DbDataReader result,
                CancellationToken cancellationToken = default)
            {
                if (command.CommandText.Contains("TextRooms", StringComparison.OrdinalIgnoreCase)
                    && Interlocked.Exchange(ref _armCloseLookup, 0) == 1)
                {
                    _closeReachedLookup.TrySetResult();
                }

                return base.ReaderExecutedAsync(command, eventData, result, cancellationToken);
            }
        }
    }
}
