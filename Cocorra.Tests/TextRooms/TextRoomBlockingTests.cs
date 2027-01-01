using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Cocorra.API.Controllers;
using Cocorra.API.Hubs;
using Cocorra.API.Services;
using Cocorra.BLL.Base;
using Cocorra.BLL.Services.ChatService;
using Cocorra.BLL.Services.ContentModeration;
using Cocorra.BLL.Services.TextRooms;
using Cocorra.DAL.DTOS.TextRoomDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.Tests.Helpers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Cocorra.Tests.TextRooms
{
    public class TextRoomBlockingTests : IDisposable
    {
        private readonly TextRoomTestHost _host = new();

        public void Dispose() => _host.Dispose();

        private async Task SeedBlockAsync(TextRoomTestHost host, Guid blockerId, Guid blockedId)
        {
            await host.WithDb(async db =>
            {
                db.UserBlocks.Add(new UserBlock
                {
                    BlockerId = blockerId,
                    BlockedId = blockedId,
                    CreatedAt = host.Clock.UtcNow
                });
                await db.SaveChangesAsync();
            });
        }

        private async Task RemoveBlockAsync(TextRoomTestHost host, Guid blockerId, Guid blockedId)
        {
            await host.WithDb(db => db.UserBlocks
                .Where(b => b.BlockerId == blockerId && b.BlockedId == blockedId)
                .ExecuteDeleteAsync());
        }

        private static TextRoomsController CreateController(
            ITextRoomService service, Guid userId, params string[] roles)
        {
            var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, userId.ToString()) };
            foreach (var role in roles)
                claims.Add(new Claim(ClaimTypes.Role, role));

            return new TextRoomsController(service)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test"))
                    }
                }
            };
        }

        private static TextRoomHub CreateHub(
            ITextRoomService service,
            ITextRoomModerationService moderationService,
            Guid userId,
            string connectionId,
            IGroupManager groups,
            params string[] roles)
        {
            var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, userId.ToString()) };
            foreach (var role in roles)
                claims.Add(new Claim(ClaimTypes.Role, role));

            var context = new Mock<HubCallerContext>();
            context.SetupGet(c => c.ConnectionId).Returns(connectionId);
            context.SetupGet(c => c.UserIdentifier).Returns(userId.ToString());
            context.SetupGet(c => c.User).Returns(new ClaimsPrincipal(new ClaimsIdentity(claims, "Test")));

            return new TextRoomHub(service, moderationService, Mock.Of<IDirectMessageNotifier>())
            {
                Context = context.Object,
                Groups = groups
            };
        }

        [Fact]
        public async Task History_JoinAndRest_HidesBlockedSenderForBlockerOnly_NeverHidesOwnMessages()
        {
            var admin = await _host.CreateUserAsync(AppRoles.Admin);
            var alice = await _host.CreateUserAsync(AppRoles.User, "Alice", "Viewer");
            var bob = await _host.CreateUserAsync(AppRoles.User, "Bob", "Blocked");
            var charlie = await _host.CreateUserAsync(AppRoles.User, "Charlie", "Neutral");

            var room = await TextRoomTestFixtures.CreateRoomAsync(_host, TextRoomTestHost.AdminActor(admin));
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, room.RoomId, alice.Id, "a1");
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, room.RoomId, bob.Id, "b1");
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, room.RoomId, charlie.Id, "c1");

            var mAlice = await _host.With<ITextRoomService, SendTextRoomMessageResultDto>(s =>
                s.SendMessageAsync(room.RoomId, alice.Id, "from-alice", senderIsStaff: false));
            var mBob = await _host.With<ITextRoomService, SendTextRoomMessageResultDto>(s =>
                s.SendMessageAsync(room.RoomId, bob.Id, "from-bob", senderIsStaff: false));
            var mCharlie = await _host.With<ITextRoomService, SendTextRoomMessageResultDto>(s =>
                s.SendMessageAsync(room.RoomId, charlie.Id, "from-charlie", senderIsStaff: false));

            // Alice blocks Bob; also seed a rogue self-block to verify own messages are never hidden.
            await SeedBlockAsync(_host, alice.Id, bob.Id);
            await SeedBlockAsync(_host, alice.Id, alice.Id);

            var aliceJoin = await _host.With<ITextRoomService, TextRoomJoinResultDto>(s =>
                s.JoinAsync(room.RoomId, alice.Id, viewerIsStaff: false, "a2"));
            Assert.Equal(TextRoomJoinStatus.Joined, aliceJoin.Status);
            Assert.Equal(
                new[] { mAlice.Message!.Id, mCharlie.Message!.Id },
                aliceJoin.RecentMessages.Select(m => m.Id).ToArray());

            var aliceHistory = await _host.With<ITextRoomService, Response<List<TextRoomMessageDto>>>(s =>
                s.GetMessagesAsync(room.RoomId, alice.Id, beforeId: null, limit: 50, viewerIsStaff: false));
            Assert.True(aliceHistory.Succeeded);
            Assert.Equal(
                new[] { mAlice.Message.Id, mCharlie.Message.Id },
                aliceHistory.Data!.Select(m => m.Id).ToArray());

            // Bob (the blocked user) still sees Alice's, Bob's, and Charlie's messages on join and REST.
            var bobJoin = await _host.With<ITextRoomService, TextRoomJoinResultDto>(s =>
                s.JoinAsync(room.RoomId, bob.Id, viewerIsStaff: false, "b2"));
            Assert.Equal(
                new[] { mAlice.Message.Id, mBob.Message!.Id, mCharlie.Message.Id },
                bobJoin.RecentMessages.Select(m => m.Id).ToArray());

            var bobHistory = await _host.With<ITextRoomService, Response<List<TextRoomMessageDto>>>(s =>
                s.GetMessagesAsync(room.RoomId, bob.Id, beforeId: null, limit: 50, viewerIsStaff: false));
            Assert.Equal(
                new[] { mAlice.Message.Id, mBob.Message.Id, mCharlie.Message.Id },
                bobHistory.Data!.Select(m => m.Id).ToArray());
        }

        [Fact]
        public async Task History_SqlBlockFiltering_KeepsPagesFullAndPagesWithBeforeIdWithoutGaps()
        {
            var admin = await _host.CreateUserAsync(AppRoles.Admin);
            var alice = await _host.CreateUserAsync(AppRoles.User);
            var bob = await _host.CreateUserAsync(AppRoles.User);
            var charlie = await _host.CreateUserAsync(AppRoles.User);

            var room = await TextRoomTestFixtures.CreateRoomAsync(_host, TextRoomTestHost.AdminActor(admin));
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, room.RoomId, alice.Id, "a1");
            await SeedBlockAsync(_host, alice.Id, bob.Id);

            var clearedAt = _host.Clock.UtcNow.AddSeconds(5);
            var visibleIds = new List<long>();
            await _host.WithDb(async db =>
            {
                var roomEntity = await db.TextRooms.SingleAsync(r => r.Id == room.RoomId);
                roomEntity.HistoryClearedAt = clearedAt;

                db.TextRoomMessages.Add(new TextRoomMessage
                {
                    TextRoomId = room.RoomId,
                    SenderId = charlie.Id,
                    Content = "before-clear",
                    CreatedAt = clearedAt
                });

                // Interleave 6 visible (Charlie) and 6 blocked (Bob) messages plus 1 soft-deleted message.
                for (var i = 1; i <= 6; i++)
                {
                    var visible = new TextRoomMessage
                    {
                        TextRoomId = room.RoomId,
                        SenderId = charlie.Id,
                        Content = $"visible-{i}",
                        CreatedAt = clearedAt.AddSeconds(i * 3)
                    };
                    var blocked = new TextRoomMessage
                    {
                        TextRoomId = room.RoomId,
                        SenderId = bob.Id,
                        Content = $"blocked-{i}",
                        CreatedAt = clearedAt.AddSeconds(i * 3 + 1)
                    };
                    db.TextRoomMessages.AddRange(visible, blocked);
                    await db.SaveChangesAsync();
                    visibleIds.Add(visible.Id);

                    if (i == 4)
                    {
                        db.TextRoomMessages.Add(new TextRoomMessage
                        {
                            TextRoomId = room.RoomId,
                            SenderId = charlie.Id,
                            Content = "soft-deleted",
                            IsDeleted = true,
                            DeletedAt = clearedAt.AddSeconds(i * 3 + 2),
                            CreatedAt = clearedAt.AddSeconds(i * 3 + 2)
                        });
                        await db.SaveChangesAsync();
                    }
                }
            });

            var page1 = await _host.With<ITextRoomService, Response<List<TextRoomMessageDto>>>(s =>
                s.GetMessagesAsync(room.RoomId, alice.Id, beforeId: null, limit: 3, viewerIsStaff: false));
            Assert.True(page1.Succeeded);
            Assert.Equal(visibleIds.Skip(3).Take(3).ToArray(), page1.Data!.Select(m => m.Id).ToArray());

            var page2 = await _host.With<ITextRoomService, Response<List<TextRoomMessageDto>>>(s =>
                s.GetMessagesAsync(room.RoomId, alice.Id, beforeId: page1.Data![0].Id, limit: 3, viewerIsStaff: false));
            Assert.True(page2.Succeeded);
            Assert.Equal(visibleIds.Take(3).ToArray(), page2.Data!.Select(m => m.Id).ToArray());

            var page3 = await _host.With<ITextRoomService, Response<List<TextRoomMessageDto>>>(s =>
                s.GetMessagesAsync(room.RoomId, alice.Id, beforeId: page2.Data![0].Id, limit: 3, viewerIsStaff: false));
            Assert.True(page3.Succeeded);
            Assert.Empty(page3.Data!);

            // Unblocking makes Bob's messages visible in subsequent history reads.
            await RemoveBlockAsync(_host, alice.Id, bob.Id);
            var afterUnblock = await _host.With<ITextRoomService, Response<List<TextRoomMessageDto>>>(s =>
                s.GetMessagesAsync(room.RoomId, alice.Id, beforeId: null, limit: 50, viewerIsStaff: false));
            Assert.Equal(12, afterUnblock.Data!.Count);
        }

        [Theory]
        [InlineData(AppRoles.Admin, true)]
        [InlineData(AppRoles.Moderator, true)]
        [InlineData(AppRoles.User, false)]
        [InlineData(AppRoles.Coach, false)]
        [InlineData(AppRoles.RecordReviewer, false)]
        public async Task ControllerGetMessagesAndJoin_StaffRolesSeeBlockedMessages_NonStaffRolesDoNot(
            string viewerRole, bool expectedSeesBlocked)
        {
            var admin = await _host.CreateUserAsync(AppRoles.Admin);
            var viewer = await _host.CreateUserAsync(viewerRole);
            var blockedSender = await _host.CreateUserAsync(AppRoles.User);
            var otherSender = await _host.CreateUserAsync(AppRoles.User);

            var room = await TextRoomTestFixtures.CreateRoomAsync(_host, TextRoomTestHost.AdminActor(admin));
            var viewerIsStaff = viewerRole is AppRoles.Admin or AppRoles.Moderator;
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, room.RoomId, viewer.Id, "v1", isStaff: viewerIsStaff);
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, room.RoomId, blockedSender.Id, "b1");
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, room.RoomId, otherSender.Id, "o1");

            var blockedMsg = await _host.With<ITextRoomService, SendTextRoomMessageResultDto>(s =>
                s.SendMessageAsync(room.RoomId, blockedSender.Id, "blocked-content", senderIsStaff: false));
            var otherMsg = await _host.With<ITextRoomService, SendTextRoomMessageResultDto>(s =>
                s.SendMessageAsync(room.RoomId, otherSender.Id, "visible-content", senderIsStaff: false));

            await SeedBlockAsync(_host, viewer.Id, blockedSender.Id);

            // Controller REST endpoint forwards User.IsTextRoomStaff().
            await using var scope = _host.CreateScope();
            var controller = CreateController(
                scope.ServiceProvider.GetRequiredService<ITextRoomService>(), viewer.Id, viewerRole);

            var actionResult = Assert.IsType<ObjectResult>(await controller.GetMessages(room.RoomId));
            Assert.Equal(200, actionResult.StatusCode);
            var payload = Assert.IsType<Response<List<TextRoomMessageDto>>>(actionResult.Value);
            var returnedIds = payload.Data!.Select(m => m.Id).ToList();

            Assert.Contains(otherMsg.Message!.Id, returnedIds);
            Assert.Equal(expectedSeesBlocked, returnedIds.Contains(blockedMsg.Message!.Id));

            // Hub join recent messages apply the same staff visibility rule.
            var rejoin = await _host.With<ITextRoomService, TextRoomJoinResultDto>(s =>
                s.JoinAsync(room.RoomId, viewer.Id, viewerIsStaff, "v2"));
            var joinIds = rejoin.RecentMessages.Select(m => m.Id).ToList();
            Assert.Contains(otherMsg.Message.Id, joinIds);
            Assert.Equal(expectedSeesBlocked, joinIds.Contains(blockedMsg.Message.Id));
        }

        [Theory]
        [InlineData(AppRoles.Admin, true)]
        [InlineData(AppRoles.Moderator, true)]
        [InlineData(AppRoles.User, false)]
        public async Task HubJoinTextRoom_ClaimsDriveStaffPresenceAndBlockedMessageVisibility(
            string role, bool expectedIsStaff)
        {
            var admin = await _host.CreateUserAsync(AppRoles.Admin);
            var viewer = await _host.CreateUserAsync(role);
            var blockedSender = await _host.CreateUserAsync(AppRoles.User);
            var otherSender = await _host.CreateUserAsync(AppRoles.User);
            var tracker = _host.Services.GetRequiredService<ITextRoomPresenceTracker>();

            var room = await TextRoomTestFixtures.CreateRoomAsync(_host, TextRoomTestHost.AdminActor(admin));
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, room.RoomId, blockedSender.Id, "b-conn");
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, room.RoomId, otherSender.Id, "o-conn");

            var blockedMsg = await _host.With<ITextRoomService, SendTextRoomMessageResultDto>(s =>
                s.SendMessageAsync(room.RoomId, blockedSender.Id, "from-blocked", senderIsStaff: false));
            var otherMsg = await _host.With<ITextRoomService, SendTextRoomMessageResultDto>(s =>
                s.SendMessageAsync(room.RoomId, otherSender.Id, "from-other", senderIsStaff: false));

            await SeedBlockAsync(_host, viewer.Id, blockedSender.Id);

            var groups = new Mock<IGroupManager>();
            await using var scope = _host.CreateScope();
            var hub = CreateHub(
                scope.ServiceProvider.GetRequiredService<ITextRoomService>(),
                scope.ServiceProvider.GetRequiredService<ITextRoomModerationService>(),
                viewer.Id,
                "hub-viewer-conn",
                groups.Object,
                role);

            var join = await hub.JoinTextRoom(room.RoomId);

            Assert.Equal(TextRoomJoinStatus.Joined, join.Status);
            var messageIds = join.RecentMessages.Select(m => m.Id).ToList();
            Assert.Contains(otherMsg.Message!.Id, messageIds);
            Assert.Equal(expectedIsStaff, messageIds.Contains(blockedMsg.Message!.Id));

            var member = Assert.Single(tracker.GetRoomMembers(room.RoomId), m => m.UserId == viewer.Id);
            var conn = Assert.Single(member.Connections);
            Assert.Equal("hub-viewer-conn", conn.ConnectionId);
            Assert.Equal(expectedIsStaff, conn.IsStaff);
        }

        [Fact]
        public async Task LiveSend_ExcludesOnlyOnlineNonStaffBlockersConnections_PreservesStaffSenderAndOneWayDirection()
        {
            var admin = await _host.CreateUserAsync(AppRoles.Admin);
            var sender = await _host.CreateUserAsync(AppRoles.User);
            var blocker = await _host.CreateUserAsync(AppRoles.User);
            var unblocked = await _host.CreateUserAsync(AppRoles.User);
            var staffBlocker = await _host.CreateUserAsync(AppRoles.Moderator);
            var mixedBlocker = await _host.CreateUserAsync(AppRoles.User);
            var tracker = _host.Services.GetRequiredService<ITextRoomPresenceTracker>();

            var room = await TextRoomTestFixtures.CreateRoomAsync(_host, TextRoomTestHost.AdminActor(admin));

            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, room.RoomId, sender.Id, "sender-c1");
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, room.RoomId, blocker.Id, "blocker-c1");
            tracker.AddConnection(room.RoomId, blocker.Id, "blocker-c2", isStaff: false);
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, room.RoomId, unblocked.Id, "unblocked-c1");
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, room.RoomId, staffBlocker.Id, "staff-c1", isStaff: true);
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, room.RoomId, mixedBlocker.Id, "mixed-user", isStaff: false);
            tracker.AddConnection(room.RoomId, mixedBlocker.Id, "mixed-staff", isStaff: true);

            await SeedBlockAsync(_host, blocker.Id, sender.Id);
            await SeedBlockAsync(_host, staffBlocker.Id, sender.Id);
            await SeedBlockAsync(_host, mixedBlocker.Id, sender.Id);
            await SeedBlockAsync(_host, sender.Id, sender.Id);

            var sentByBlocked = await _host.With<ITextRoomService, SendTextRoomMessageResultDto>(s =>
                s.SendMessageAsync(room.RoomId, sender.Id, "Hello room", senderIsStaff: false));
            Assert.Equal(SendTextRoomMessageStatus.Sent, sentByBlocked.Status);

            var firstBroadcast = _host.Broadcaster.CallsTo(nameof(ITextRoomBroadcaster.MessageReceivedAsync))[0];
            var excluded = Assert.IsAssignableFrom<IReadOnlyList<string>>(firstBroadcast[1]);
            Assert.Equal(
                new[] { "blocker-c1", "blocker-c2", "mixed-user" },
                excluded.OrderBy(c => c, StringComparer.Ordinal).ToArray());

            // Reverse direction: blocker sends -> blocked user notices nothing (not excluded).
            var sentByBlocker = await _host.With<ITextRoomService, SendTextRoomMessageResultDto>(s =>
                s.SendMessageAsync(room.RoomId, blocker.Id, "Blocker speaks", senderIsStaff: false));
            Assert.Equal(SendTextRoomMessageStatus.Sent, sentByBlocker.Status);

            var secondBroadcast = _host.Broadcaster.CallsTo(nameof(ITextRoomBroadcaster.MessageReceivedAsync))[1];
            var secondExcluded = Assert.IsAssignableFrom<IReadOnlyList<string>>(secondBroadcast[1]);
            Assert.Empty(secondExcluded);
        }

        [Fact]
        public async Task LiveSend_BlockAndUnblockWhileRoomIsOpen_ApplyImmediatelyToNextMessage()
        {
            var admin = await _host.CreateUserAsync(AppRoles.Admin);
            var alice = await _host.CreateUserAsync(AppRoles.User);
            var bob = await _host.CreateUserAsync(AppRoles.User);

            var room = await TextRoomTestFixtures.CreateRoomAsync(_host, TextRoomTestHost.AdminActor(admin));
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, room.RoomId, alice.Id, "alice-open");
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, room.RoomId, bob.Id, "bob-open");

            await _host.With<ITextRoomService, SendTextRoomMessageResultDto>(s =>
                s.SendMessageAsync(room.RoomId, bob.Id, "Before block", senderIsStaff: false));

            await SeedBlockAsync(_host, alice.Id, bob.Id);

            await _host.With<ITextRoomService, SendTextRoomMessageResultDto>(s =>
                s.SendMessageAsync(room.RoomId, bob.Id, "While blocked", senderIsStaff: false));

            await RemoveBlockAsync(_host, alice.Id, bob.Id);

            await _host.With<ITextRoomService, SendTextRoomMessageResultDto>(s =>
                s.SendMessageAsync(room.RoomId, bob.Id, "After unblock", senderIsStaff: false));

            var calls = _host.Broadcaster.CallsTo(nameof(ITextRoomBroadcaster.MessageReceivedAsync));
            Assert.Equal(3, calls.Count);
            Assert.Empty(Assert.IsAssignableFrom<IReadOnlyList<string>>(calls[0][1]));
            Assert.Equal(new[] { "alice-open" }, Assert.IsAssignableFrom<IReadOnlyList<string>>(calls[1][1]).ToArray());
            Assert.Empty(Assert.IsAssignableFrom<IReadOnlyList<string>>(calls[2][1]));
        }

        [Fact]
        public async Task LiveSend_Over500OnlineViewersWithBlockersAtStartAndEnd_RunsSingleQueryAndSkipsPresenceWhenEmpty()
        {
            var interceptor = new UserBlocksSqlInterceptor();
            var trackingPresence = new SpyPresenceTracker(new TextRoomPresenceTracker());

            using var host = new TextRoomTestHost(
                configure: services => services.Replace(ServiceDescriptor.Singleton<ITextRoomPresenceTracker>(trackingPresence)),
                configureDb: o => o.AddInterceptors(interceptor));

            var admin = await host.CreateUserAsync(AppRoles.Admin);
            var sender = await host.CreateUserAsync(AppRoles.User);
            var firstBlocker = await host.CreateUserAsync(AppRoles.User);
            var lastBlocker = await host.CreateUserAsync(AppRoles.User);
            var staffBlocker = await host.CreateUserAsync(AppRoles.Moderator);

            var room = await TextRoomTestFixtures.CreateRoomAsync(host, TextRoomTestHost.AdminActor(admin));
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(host, room.RoomId, sender.Id, "sender-c");

            // Register >500 online non-staff viewers with blockers at the start and the end, plus staff.
            trackingPresence.AddConnection(room.RoomId, firstBlocker.Id, "blocker-start", isStaff: false);
            for (var i = 0; i < 510; i++)
                trackingPresence.AddConnection(room.RoomId, Guid.NewGuid(), $"viewer-{i}", isStaff: false);
            trackingPresence.AddConnection(room.RoomId, lastBlocker.Id, "blocker-end", isStaff: false);
            trackingPresence.AddConnection(room.RoomId, staffBlocker.Id, "staff-blocker", isStaff: true);

            // Empty block result: exactly one query, and presence is not read at all.
            interceptor.Reset();
            trackingPresence.ResetReads();
            var withoutBlocks = await host.With<ITextRoomService, SendTextRoomMessageResultDto>(s =>
                s.SendMessageAsync(room.RoomId, sender.Id, "No blocks yet", senderIsStaff: false));

            Assert.Equal(SendTextRoomMessageStatus.Sent, withoutBlocks.Status);
            Assert.Equal(1, interceptor.UserBlocksSelectCount);
            Assert.Equal(0, trackingPresence.GetRoomMembersCalls);
            Assert.Equal(0, trackingPresence.GetNonStaffForUsersCalls);
            Assert.Equal(0, trackingPresence.GetNonStaffExceptUserCalls);

            // With blockers at start, end and staff: still exactly one block query, targeted lookup without copying room.
            await SeedBlockAsync(host, firstBlocker.Id, sender.Id);
            await SeedBlockAsync(host, lastBlocker.Id, sender.Id);
            await SeedBlockAsync(host, staffBlocker.Id, sender.Id);

            interceptor.Reset();
            trackingPresence.ResetReads();
            var withBlocks = await host.With<ITextRoomService, SendTextRoomMessageResultDto>(s =>
                s.SendMessageAsync(room.RoomId, sender.Id, "With start and end blockers", senderIsStaff: false));

            Assert.Equal(SendTextRoomMessageStatus.Sent, withBlocks.Status);
            Assert.Equal(1, interceptor.UserBlocksSelectCount);
            Assert.Equal(0, trackingPresence.GetRoomMembersCalls);
            Assert.Equal(1, trackingPresence.GetNonStaffForUsersCalls);

            var secondBroadcast = host.Broadcaster.CallsTo(nameof(ITextRoomBroadcaster.MessageReceivedAsync))[1];
            var excluded = Assert.IsAssignableFrom<IReadOnlyList<string>>(secondBroadcast[1]);
            Assert.Equal(
                new[] { "blocker-end", "blocker-start" },
                excluded.OrderBy(c => c, StringComparer.Ordinal).ToArray());
        }

        [Fact]
        public async Task LiveSend_WhenUserBlocksQueryFails_LogsFailurePersistsMessageAndReachesOnlySenderAndStaff()
        {
            var interceptor = new UserBlocksSqlInterceptor();
            var loggerProvider = new CapturingLoggerProvider();

            using var host = new TextRoomTestHost(
                configure: services => services.AddLogging(b => b.AddProvider(loggerProvider)),
                configureDb: options => options.AddInterceptors(interceptor));

            var admin = await host.CreateUserAsync(AppRoles.Admin);
            var sender = await host.CreateUserAsync(AppRoles.User);
            var blocker = await host.CreateUserAsync(AppRoles.User);
            var otherNonStaff = await host.CreateUserAsync(AppRoles.User);
            var staffViewer = await host.CreateUserAsync(AppRoles.Moderator);

            var room = await TextRoomTestFixtures.CreateRoomAsync(host, TextRoomTestHost.AdminActor(admin));
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(host, room.RoomId, sender.Id, "sender-c");
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(host, room.RoomId, blocker.Id, "blocker-c");
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(host, room.RoomId, otherNonStaff.Id, "other-c");
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(host, room.RoomId, staffViewer.Id, "staff-c", isStaff: true);
            await SeedBlockAsync(host, blocker.Id, sender.Id);

            await host.WithDb(async db =>
            {
                db.WordDictionaryEntries.Add(new WordDictionaryEntry
                {
                    Term = "badterm",
                    NormalizedTerm = "badterm",
                    MatchType = WordMatchType.WholeWord,
                    Category = WordCategory.Profanity,
                    Severity = ModerationSeverity.Medium,
                    Action = WordAction.MaskWord,
                    IsActive = true
                });
                await db.SaveChangesAsync();
            });
            await using (var scope = host.CreateScope())
                scope.ServiceProvider.GetRequiredService<IWordFilter>().InvalidateCache();

            interceptor.FailUserBlocksSelect = true;
            var sent = await host.With<ITextRoomService, SendTextRoomMessageResultDto>(s =>
                s.SendMessageAsync(room.RoomId, sender.Id, "Must still persist", senderIsStaff: false));
            var masked = await host.With<ITextRoomService, SendTextRoomMessageResultDto>(s =>
                s.SendMessageAsync(room.RoomId, sender.Id, "contains badterm here", senderIsStaff: false));
            interceptor.FailUserBlocksSelect = false;

            Assert.Equal(SendTextRoomMessageStatus.Sent, sent.Status);
            Assert.NotNull(sent.Message);
            Assert.Equal(SendTextRoomMessageStatus.Masked, masked.Status);
            Assert.NotNull(masked.Message);

            var persistedSent = await host.WithDb(db =>
                db.TextRoomMessages.AsNoTracking().SingleOrDefaultAsync(m => m.Id == sent.Message!.Id));
            Assert.NotNull(persistedSent);
            Assert.Equal("Must still persist", persistedSent!.Content);

            var broadcasts = host.Broadcaster.CallsTo(nameof(ITextRoomBroadcaster.MessageReceivedAsync));
            Assert.Equal(2, broadcasts.Count);
            foreach (var broadcast in broadcasts)
            {
                var excluded = Assert.IsAssignableFrom<IReadOnlyList<string>>(broadcast[1]);
                // Every non-staff connection except the sender's is excluded; sender and staff still receive live.
                Assert.Equal(
                    new[] { "blocker-c", "other-c" },
                    excluded.OrderBy(c => c, StringComparer.Ordinal).ToArray());
            }

            Assert.Contains(loggerProvider.Entries, entry =>
                entry.Level >= LogLevel.Warning
                && entry.Exception is InvalidOperationException
                && entry.Message.Contains("blocked", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public async Task SignalRBroadcaster_MessageReceived_UsesGroupExceptOnlyWhenExcludedNonEmptyAndSwallowsTransportError()
        {
            var roomId = Guid.NewGuid();
            var groupName = TextRoomHub.RoomGroup(roomId);
            var dto = new TextRoomMessageDto { Id = 1, RoomId = roomId, Content = "Hi" };

            var groupProxy = new Mock<IClientProxy>();
            var groupExceptProxy = new Mock<IClientProxy>();
            var clients = new Mock<IHubClients>();
            clients.Setup(c => c.Group(groupName)).Returns(groupProxy.Object);
            clients.Setup(c => c.GroupExcept(groupName, It.IsAny<IReadOnlyList<string>>())).Returns(groupExceptProxy.Object);

            var hubContext = new Mock<IHubContext<TextRoomHub>>();
            hubContext.SetupGet(h => h.Clients).Returns(clients.Object);

            var loggerProvider = new CapturingLoggerProvider();
            var logger = loggerProvider.CreateLogger(nameof(SignalRTextRoomBroadcaster));
            var typedLogger = new TypedLogger<SignalRTextRoomBroadcaster>(logger);
            var broadcaster = new SignalRTextRoomBroadcaster(hubContext.Object, typedLogger);

            await broadcaster.MessageReceivedAsync(dto, Array.Empty<string>());
            clients.Verify(c => c.Group(groupName), Times.Once);
            clients.Verify(c => c.GroupExcept(It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>()), Times.Never);

            var excluded = new[] { "conn-blocked-1", "conn-blocked-2" };
            await broadcaster.MessageReceivedAsync(dto, excluded);
            clients.Verify(
                c => c.GroupExcept(groupName, It.Is<IReadOnlyList<string>>(ids => ids.SequenceEqual(excluded))),
                Times.Once);
            groupExceptProxy.Verify(
                p => p.SendCoreAsync(
                    SignalRTextRoomBroadcaster.MessageReceived,
                    It.Is<object?[]>(args => args.Length == 1 && ReferenceEquals(args[0], dto)),
                    It.IsAny<CancellationToken>()),
                Times.Once);

            groupExceptProxy
                .Setup(p => p.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("SignalR down"));

            await broadcaster.MessageReceivedAsync(dto, excluded);
            Assert.Contains(loggerProvider.Entries, e =>
                e.Level == LogLevel.Warning && e.Exception is InvalidOperationException);
        }

        [Fact]
        public async Task PresenceTracker_TracksPerConnectionStaffFlagAndProducesSafeRoomMemberSnapshots()
        {
            var tracker = new TextRoomPresenceTracker();
            var roomId = Guid.NewGuid();
            var staffUser = Guid.NewGuid();
            var regularUser = Guid.NewGuid();

            Assert.Empty(tracker.GetRoomMembers(roomId));

            tracker.AddConnection(roomId, staffUser, "staff-c1", isStaff: true);
            tracker.AddConnection(roomId, regularUser, "user-c1", isStaff: false);
            tracker.AddConnection(roomId, regularUser, "user-c2", isStaff: true);

            var snapshot = tracker.GetRoomMembers(roomId).ToDictionary(m => m.UserId);
            Assert.Equal(2, snapshot.Count);
            Assert.Equal(new[] { new TextRoomConnection("staff-c1", true) }, snapshot[staffUser].Connections);
            Assert.Equal(
                new[] { new TextRoomConnection("user-c1", false), new TextRoomConnection("user-c2", true) },
                snapshot[regularUser].Connections.OrderBy(c => c.ConnectionId, StringComparer.Ordinal).ToArray());

            // Concurrent adds, removes and GetRoomMembers reads must not throw or corrupt indices.
            var workers = Enumerable.Range(0, 16).Select(i => Task.Run(() =>
            {
                var u = Guid.NewGuid();
                var c = $"c-{i}";
                tracker.AddConnection(roomId, u, c, isStaff: i % 2 == 0);
                _ = tracker.GetRoomMembers(roomId);
                tracker.RemoveConnectionFromRoom(roomId, c);
            }));
            await Task.WhenAll(workers);

            Assert.Equal(2, tracker.GetOnlineCount(roomId));
            Assert.Equal(2, tracker.GetRoomMembers(roomId).Count);
        }

        [Fact]
        public void PresenceTracker_RemoveRoom_ClearsRoomPreservesOtherRoomsAndHandlesRepeatUnknownAndLaterDisconnect()
        {
            var tracker = new TextRoomPresenceTracker();
            var roomA = Guid.NewGuid();
            var roomB = Guid.NewGuid();
            var unknownRoom = Guid.NewGuid();

            var user1 = Guid.NewGuid();
            var staffUser = Guid.NewGuid();
            var sharedUser = Guid.NewGuid();
            var user2 = Guid.NewGuid();

            tracker.AddConnection(roomA, user1, "u1-a1", isStaff: false);
            tracker.AddConnection(roomA, user1, "u1-a2", isStaff: false);
            tracker.AddConnection(roomA, staffUser, "staff-a1", isStaff: true);
            tracker.AddConnection(roomA, sharedUser, "shared-a1", isStaff: false);
            tracker.AddConnection(roomA, sharedUser, "both-conn", isStaff: false);

            tracker.AddConnection(roomB, sharedUser, "shared-b1", isStaff: false);
            tracker.AddConnection(roomB, sharedUser, "both-conn", isStaff: false);
            tracker.AddConnection(roomB, user2, "u2-b1", isStaff: false);

            Assert.Equal(4, tracker.GetGlobalOnlineUserCount());
            Assert.Empty(tracker.RemoveRoom(unknownRoom));
            Assert.Equal(4, tracker.GetGlobalOnlineUserCount());
            Assert.Equal(3, tracker.GetOnlineCount(roomA));
            Assert.Equal(2, tracker.GetOnlineCount(roomB));

            var removed = tracker.RemoveRoom(roomA);
            Assert.Equal(
                new[] { "both-conn", "shared-a1", "staff-a1", "u1-a1", "u1-a2" },
                removed.OrderBy(c => c, StringComparer.Ordinal).ToArray());

            Assert.Equal(0, tracker.GetOnlineCount(roomA));
            Assert.Empty(tracker.GetRoomMembers(roomA));
            Assert.False(tracker.IsOnline(roomA, user1));
            Assert.False(tracker.IsOnline(roomA, staffUser));
            Assert.False(tracker.IsOnline(roomA, sharedUser));

            Assert.Equal(2, tracker.GetOnlineCount(roomB));
            Assert.True(tracker.IsOnline(roomB, sharedUser));
            Assert.True(tracker.IsOnline(roomB, user2));
            Assert.Equal(2, tracker.GetGlobalOnlineUserCount());

            Assert.Empty(tracker.RemoveRoom(roomA));
            Assert.Equal(0, tracker.GetOnlineCount(roomA));
            Assert.Equal(2, tracker.GetOnlineCount(roomB));
            Assert.Equal(2, tracker.GetGlobalOnlineUserCount());

            Assert.Empty(tracker.RemoveConnection("u1-a1"));
            Assert.Null(tracker.RemoveConnectionFromRoom(roomA, "staff-a1"));
            Assert.Null(tracker.RemoveConnectionFromRoom(roomA, "both-conn"));
            Assert.Equal(2, tracker.GetOnlineCount(roomB));
            Assert.Equal(2, tracker.GetGlobalOnlineUserCount());

            var sharedDrop = Assert.Single(tracker.RemoveConnection("both-conn"));
            Assert.Equal(new TextRoomPresenceChange(roomB, sharedUser, UserWentOffline: false), sharedDrop);
            Assert.Equal(2, tracker.GetOnlineCount(roomB));
            Assert.Equal(2, tracker.GetGlobalOnlineUserCount());

            var sharedOffline = Assert.Single(tracker.RemoveConnection("shared-b1"));
            Assert.Equal(new TextRoomPresenceChange(roomB, sharedUser, UserWentOffline: true), sharedOffline);
            Assert.Equal(1, tracker.GetOnlineCount(roomB));
            Assert.Equal(1, tracker.GetGlobalOnlineUserCount());

            var user2Offline = Assert.Single(tracker.RemoveConnection("u2-b1"));
            Assert.Equal(new TextRoomPresenceChange(roomB, user2, UserWentOffline: true), user2Offline);
            Assert.Equal(0, tracker.GetOnlineCount(roomB));
            Assert.Equal(0, tracker.GetGlobalOnlineUserCount());
            Assert.Empty(tracker.RemoveRoom(roomB));
            Assert.Equal(0, tracker.GetGlobalOnlineUserCount());
        }

        [Fact]
        public async Task PresenceTracker_RemoveRoom_ParallelAddsAndRemovals_EndAtZero()
        {
            var tracker = new TextRoomPresenceTracker();
            var rooms = Enumerable.Range(0, 6).Select(_ => Guid.NewGuid()).ToArray();
            var users = Enumerable.Range(0, 12).Select(_ => Guid.NewGuid()).ToArray();

            var workers = Enumerable.Range(0, 32).Select(workerId => Task.Run(() =>
            {
                for (var step = 0; step < 50; step++)
                {
                    var room = rooms[(workerId + step) % rooms.Length];
                    var otherRoom = rooms[(workerId + step + 1) % rooms.Length];
                    var user = users[(workerId + step) % users.Length];
                    var connId = $"w{workerId}-s{step}";

                    tracker.AddConnection(room, user, connId, isStaff: step % 3 == 0);
                    if (step % 4 == 0)
                        tracker.AddConnection(otherRoom, user, connId, isStaff: false);

                    _ = tracker.GetOnlineCount(room);
                    _ = tracker.GetRoomMembers(room);
                    _ = tracker.GetGlobalOnlineUserCount();

                    if (step % 3 == 0)
                        tracker.RemoveRoom(room);
                    else if (step % 2 == 0)
                        tracker.RemoveConnectionFromRoom(room, connId);
                    else
                        tracker.RemoveConnection(connId);
                }
            }));

            await Task.WhenAll(workers);

            foreach (var room in rooms)
                tracker.RemoveRoom(room);

            foreach (var room in rooms)
            {
                Assert.Equal(0, tracker.GetOnlineCount(room));
                Assert.Empty(tracker.GetRoomMembers(room));
            }
            Assert.Equal(0, tracker.GetGlobalOnlineUserCount());
        }

        private sealed class SpyPresenceTracker : ITextRoomPresenceTracker
        {
            private readonly ITextRoomPresenceTracker _inner;
            private int _getRoomMembersCalls;
            private int _getNonStaffForUsersCalls;
            private int _getNonStaffExceptUserCalls;

            public SpyPresenceTracker(ITextRoomPresenceTracker inner) => _inner = inner;

            public int GetRoomMembersCalls => Volatile.Read(ref _getRoomMembersCalls);
            public int GetNonStaffForUsersCalls => Volatile.Read(ref _getNonStaffForUsersCalls);
            public int GetNonStaffExceptUserCalls => Volatile.Read(ref _getNonStaffExceptUserCalls);

            public void ResetReads()
            {
                Interlocked.Exchange(ref _getRoomMembersCalls, 0);
                Interlocked.Exchange(ref _getNonStaffForUsersCalls, 0);
                Interlocked.Exchange(ref _getNonStaffExceptUserCalls, 0);
            }

            public TextRoomPresenceAddition AddConnection(Guid roomId, Guid userId, string connectionId, bool isStaff = false) =>
                _inner.AddConnection(roomId, userId, connectionId, isStaff);

            public IReadOnlyList<TextRoomPresenceChange> RemoveConnection(string connectionId) =>
                _inner.RemoveConnection(connectionId);

            public TextRoomPresenceChange? RemoveConnectionFromRoom(Guid roomId, string connectionId) =>
                _inner.RemoveConnectionFromRoom(roomId, connectionId);

            public IReadOnlyList<string> RemoveUser(Guid roomId, Guid userId) =>
                _inner.RemoveUser(roomId, userId);

            public IReadOnlyList<string> RemoveRoom(Guid roomId) =>
                _inner.RemoveRoom(roomId);

            public int GetOnlineCount(Guid roomId) => _inner.GetOnlineCount(roomId);

            public bool IsOnline(Guid roomId, Guid userId) => _inner.IsOnline(roomId, userId);

            public IReadOnlyList<TextRoomOnlineMember> GetRoomMembers(Guid roomId)
            {
                Interlocked.Increment(ref _getRoomMembersCalls);
                return _inner.GetRoomMembers(roomId);
            }

            public IReadOnlyList<string> GetNonStaffConnectionsForUsers(
                Guid roomId, IReadOnlyCollection<Guid> userIds, Guid excludedUserId)
            {
                Interlocked.Increment(ref _getNonStaffForUsersCalls);
                return _inner.GetNonStaffConnectionsForUsers(roomId, userIds, excludedUserId);
            }

            public IReadOnlyList<string> GetNonStaffConnectionsExceptUser(Guid roomId, Guid excludedUserId)
            {
                Interlocked.Increment(ref _getNonStaffExceptUserCalls);
                return _inner.GetNonStaffConnectionsExceptUser(roomId, excludedUserId);
            }

            public int GetGlobalOnlineUserCount() => _inner.GetGlobalOnlineUserCount();
        }

        private sealed class UserBlocksSqlInterceptor : DbCommandInterceptor
        {
            private int _userBlocksSelectCount;

            public int UserBlocksSelectCount => Volatile.Read(ref _userBlocksSelectCount);

            public bool FailUserBlocksSelect { get; set; }

            public void Reset() => Interlocked.Exchange(ref _userBlocksSelectCount, 0);

            public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
                DbCommand command,
                CommandEventData eventData,
                InterceptionResult<DbDataReader> result,
                CancellationToken cancellationToken = default)
            {
                if (command.CommandText.Contains("UserBlocks", StringComparison.OrdinalIgnoreCase)
                    && command.CommandText.Contains("SELECT", StringComparison.OrdinalIgnoreCase))
                {
                    Interlocked.Increment(ref _userBlocksSelectCount);
                    if (FailUserBlocksSelect)
                        throw new InvalidOperationException("Simulated UserBlocks query failure.");
                }

                return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
            }
        }

        private sealed record CapturedLogEntry(LogLevel Level, string Message, Exception? Exception);

        private sealed class CapturingLoggerProvider : ILoggerProvider
        {
            private readonly ConcurrentQueue<CapturedLogEntry> _entries = new();

            public IReadOnlyList<CapturedLogEntry> Entries => _entries.ToList();

            public ILogger CreateLogger(string categoryName) => new CapturingLogger(_entries);

            public void Dispose() { }

            private sealed class CapturingLogger : ILogger
            {
                private readonly ConcurrentQueue<CapturedLogEntry> _entries;

                public CapturingLogger(ConcurrentQueue<CapturedLogEntry> entries) => _entries = entries;

                public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

                public bool IsEnabled(LogLevel logLevel) => true;

                public void Log<TState>(
                    LogLevel logLevel,
                    EventId eventId,
                    TState state,
                    Exception? exception,
                    Func<TState, Exception?, string> formatter)
                {
                    _entries.Enqueue(new CapturedLogEntry(logLevel, formatter(state, exception), exception));
                }
            }
        }

        private sealed class TypedLogger<T> : ILogger<T>
        {
            private readonly ILogger _inner;

            public TypedLogger(ILogger inner) => _inner = inner;

            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => _inner.BeginScope(state);

            public bool IsEnabled(LogLevel logLevel) => _inner.IsEnabled(logLevel);

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                _inner.Log(logLevel, eventId, state, exception, formatter);
        }
    }
}
