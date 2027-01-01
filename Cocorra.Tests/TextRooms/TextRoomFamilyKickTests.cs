using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Cocorra.API.Hubs;
using Cocorra.API.Services;
using Cocorra.BLL.Base;
using Cocorra.BLL.Services.AuditLogs;
using Cocorra.BLL.Services.ChatService;
using Cocorra.BLL.Services.ContentModeration;
using Cocorra.BLL.Services.TextRooms;
using Cocorra.DAL.DTOS.ChatDto;
using Cocorra.DAL.DTOS.ReportDto;
using Cocorra.DAL.DTOS.TextRoomDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.Tests.Helpers;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Cocorra.Tests.TextRooms
{
    public class TextRoomFamilyKickTests : IDisposable
    {
        private readonly TextRoomTestHost _host = new();

        public void Dispose() => _host.Dispose();

        private async Task<(Guid PrimaryId, Guid OverflowId)> CreateFamilyWithOverflowAsync(
            StaffActor adminActor, int maxParticipants = 2, int maxOverflows = 3)
        {
            var filler1 = await _host.CreateUserAsync(AppRoles.User);
            var filler2 = await _host.CreateUserAsync(AppRoles.User);
            var filler3 = await _host.CreateUserAsync(AppRoles.User);

            var primary = await TextRoomTestFixtures.CreateRoomAsync(
                _host,
                adminActor,
                TextRoomTestFixtures.ValidRoomDto(configureSettings: s =>
                {
                    s.MaxParticipants = 2;
                    s.AutoOverflowEnabled = true;
                    s.MaxOverflowInstances = maxOverflows;
                    s.AllowPrivateChatFromRoom = true;
                }));

            var f1Conn = TextRoomTestFixtures.NewConnectionId();
            var f2Conn = TextRoomTestFixtures.NewConnectionId();
            var f3Conn = TextRoomTestFixtures.NewConnectionId();
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, primary.RoomId, filler1.Id, f1Conn);
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, primary.RoomId, filler2.Id, f2Conn);
            var overflowId = await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, primary.RoomId, filler3.Id, f3Conn);
            Assert.NotEqual(primary.RoomId, overflowId);

            await _host.With<ITextRoomService, bool>(async svc =>
            {
                await svc.LeaveAsync(primary.RoomId, filler1.Id, f1Conn);
                await svc.LeaveAsync(primary.RoomId, filler2.Id, f2Conn);
                await svc.LeaveAsync(overflowId, filler3.Id, f3Conn);
                return true;
            });

            if (maxParticipants > 2)
            {
                var updated = await _host.With<ITextRoomAdminService, Response<TextRoomStaffViewDto>>(svc =>
                    svc.UpdateRoomAsync(
                        primary.RoomId,
                        TextRoomTestFixtures.ValidRoomDto(configureSettings: s =>
                        {
                            s.MaxParticipants = maxParticipants;
                            s.AutoOverflowEnabled = true;
                            s.MaxOverflowInstances = maxOverflows;
                            s.AllowPrivateChatFromRoom = true;
                        }),
                        adminActor));
                Assert.True(updated.Succeeded);
            }

            return (primary.RoomId, overflowId);
        }

        private static TextRoomHub CreateHub(
            ITextRoomService textRoomService,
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

            return new TextRoomHub(textRoomService, moderationService, Mock.Of<IDirectMessageNotifier>())
            {
                Context = context.Object,
                Groups = groups
            };
        }

        [Fact]
        public async Task Join_KickedInPrimaryOrOverflow_RefusedAcrossFamilyBeforeCapacityAndWithoutSpawningOverflow()
        {
            var admin = await _host.CreateUserAsync(AppRoles.Admin);
            var adminActor = TextRoomTestHost.AdminActor(admin);
            var kickedInPrimary = await _host.CreateUserAsync(AppRoles.User);
            var kickedInOverflow = await _host.CreateUserAsync(AppRoles.User);
            var seat1 = await _host.CreateUserAsync(AppRoles.User);
            var seat2 = await _host.CreateUserAsync(AppRoles.User);

            var (primaryId, overflowId) = await CreateFamilyWithOverflowAsync(adminActor, maxParticipants: 2, maxOverflows: 3);

            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, primaryId, kickedInPrimary.Id, "kp-1");
            var kick1 = await _host.With<ITextRoomModerationService, Response<string>>(svc =>
                svc.KickUserAsync(primaryId, kickedInPrimary.Id, "Rule violation", adminActor));
            Assert.True(kick1.Succeeded);

            // Kicked from primary cannot directly join overflow #2; no participant row created there.
            var overflowJoin = await _host.With<ITextRoomService, TextRoomJoinResultDto>(svc =>
                svc.JoinAsync(overflowId, kickedInPrimary.Id, viewerIsStaff: false, TextRoomTestFixtures.NewConnectionId()));
            Assert.Equal(TextRoomJoinStatus.Kicked, overflowJoin.Status);
            Assert.False(await _host.WithDb(db =>
                db.TextRoomParticipants.AnyAsync(p => p.TextRoomId == overflowId && p.UserId == kickedInPrimary.Id)));

            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, overflowId, kickedInOverflow.Id, "ko-1");
            var kick2 = await _host.With<ITextRoomModerationService, Response<string>>(svc =>
                svc.KickUserAsync(overflowId, kickedInOverflow.Id, "Spamming overflow", adminActor));
            Assert.True(kick2.Succeeded);

            // Fill both primary and overflow so an un-kicked user would spawn overflow #3.
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, primaryId, seat1.Id, "s1");
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, primaryId, seat2.Id, "s2");
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, overflowId, seat1.Id, "s1-ov");
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, overflowId, seat2.Id, "s2-ov");

            var familyCountBefore = await _host.WithDb(db =>
                db.TextRooms.CountAsync(r => r.Id == primaryId || r.ParentRoomId == primaryId));

            var primaryJoinAfterOverflowKick = await _host.With<ITextRoomService, TextRoomJoinResultDto>(svc =>
                svc.JoinAsync(primaryId, kickedInOverflow.Id, viewerIsStaff: false, TextRoomTestFixtures.NewConnectionId()));

            Assert.Equal(TextRoomJoinStatus.Kicked, primaryJoinAfterOverflowKick.Status);
            Assert.Null(primaryJoinAfterOverflowKick.RoomId);

            var familyCountAfter = await _host.WithDb(db =>
                db.TextRooms.CountAsync(r => r.Id == primaryId || r.ParentRoomId == primaryId));
            Assert.Equal(familyCountBefore, familyCountAfter);

            // IsKicked remains only on the row where the kick occurred.
            var participantRows = await _host.WithDb(db =>
                db.TextRoomParticipants.AsNoTracking()
                    .Where(p => p.UserId == kickedInOverflow.Id)
                    .ToListAsync());
            var onlyRow = Assert.Single(participantRows);
            Assert.Equal(overflowId, onlyRow.TextRoomId);
            Assert.True(onlyRow.IsKicked);
        }

        [Fact]
        public async Task FamilyKick_RefusesHistorySendPrivateMessageAndReportAcrossAllRoomsInFamily()
        {
            var admin = await _host.CreateUserAsync(AppRoles.Admin);
            var adminActor = TextRoomTestHost.AdminActor(admin);
            var kickedUser = await _host.CreateUserAsync(AppRoles.User);
            var peer = await _host.CreateUserAsync(AppRoles.User);
            var tracker = _host.Services.GetRequiredService<ITextRoomPresenceTracker>();

            var (primaryId, overflowId) = await CreateFamilyWithOverflowAsync(adminActor, maxParticipants: 10);

            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, primaryId, kickedUser.Id, "ku-primary");
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, overflowId, kickedUser.Id, "ku-overflow");
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, primaryId, peer.Id, "peer-primary");

            var peerMessage = await _host.With<ITextRoomService, SendTextRoomMessageResultDto>(svc =>
                svc.SendMessageAsync(primaryId, peer.Id, "Hello primary", senderIsStaff: false));
            Assert.Equal(SendTextRoomMessageStatus.Sent, peerMessage.Status);

            var kickedUserMessage = await _host.With<ITextRoomService, SendTextRoomMessageResultDto>(svc =>
                svc.SendMessageAsync(primaryId, kickedUser.Id, "Before kick", senderIsStaff: false));
            Assert.Equal(SendTextRoomMessageStatus.Sent, kickedUserMessage.Status);

            // Kick in overflow #2; primary participant row keeps IsKicked = false.
            var kick = await _host.With<ITextRoomModerationService, Response<string>>(svc =>
                svc.KickUserAsync(overflowId, kickedUser.Id, "Disruptive conduct", adminActor));
            Assert.True(kick.Succeeded);

            var primaryParticipant = await _host.WithDb(db =>
                db.TextRoomParticipants.AsNoTracking()
                    .SingleAsync(p => p.TextRoomId == primaryId && p.UserId == kickedUser.Id));
            Assert.False(primaryParticipant.IsKicked);

            // History in primary is refused.
            var history = await _host.With<ITextRoomService, Response<List<TextRoomMessageDto>>>(svc =>
                svc.GetMessagesAsync(primaryId, kickedUser.Id, beforeId: null, limit: 20));
            Assert.Equal(HttpStatusCode.Forbidden, history.StatusCode);

            // Sending in primary is refused even if presence were somehow still registered.
            tracker.AddConnection(primaryId, kickedUser.Id, "stale-conn");
            var messageCountBefore = await _host.WithDb(db => db.TextRoomMessages.CountAsync());
            var send = await _host.With<ITextRoomService, SendTextRoomMessageResultDto>(svc =>
                svc.SendMessageAsync(primaryId, kickedUser.Id, "Trying to sneak in", senderIsStaff: false));
            Assert.Equal(SendTextRoomMessageStatus.NotMember, send.Status);
            Assert.Equal(messageCountBefore, await _host.WithDb(db => db.TextRoomMessages.CountAsync()));

            // Private messages in primary refused in both directions (kicked sender and kicked target).
            var pmFromKicked = await _host.With<ITextRoomService, Response<MessageDto>>(svc =>
                svc.SendPrivateMessageAsync(primaryId, kickedUser.Id, peer.Id, "Hey peer"));
            var pmToKicked = await _host.With<ITextRoomService, Response<MessageDto>>(svc =>
                svc.SendPrivateMessageAsync(primaryId, peer.Id, kickedUser.Id, "Hey kicked"));
            Assert.Equal(HttpStatusCode.Forbidden, pmFromKicked.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, pmToKicked.StatusCode);
            _host.Chat.Verify(
                c => c.SaveMessageAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<MessageOrigin>()),
                Times.Never);

            // Reporting a message in primary is refused for the user kicked in overflow #2.
            var reportByKicked = await _host.With<ITextRoomReportService, Response<TextRoomReportResultDto>>(svc =>
                svc.ReportMessageAsync(
                    kickedUser.Id,
                    peerMessage.Message!.Id,
                    new ReportTextRoomMessageDto { Category = ReportCategory.Harassment }));
            Assert.Equal(HttpStatusCode.Forbidden, reportByKicked.StatusCode);
            Assert.Equal(0, await _host.WithDb(db => db.Reports.CountAsync()));

            // An active peer can still report a message sent by the kicked user.
            var reportByPeer = await _host.With<ITextRoomReportService, Response<TextRoomReportResultDto>>(svc =>
                svc.ReportMessageAsync(
                    peer.Id,
                    kickedUserMessage.Message!.Id,
                    new ReportTextRoomMessageDto { Category = ReportCategory.Harassment }));
            Assert.True(reportByPeer.Succeeded);
        }

        [Fact]
        public async Task SendPrivateMessage_SenderInMultipleFamilyRoomsAndTargetOutsideRequestedRoom_ReturnsForbidden()
        {
            var admin = await _host.CreateUserAsync(AppRoles.Admin);
            var adminActor = TextRoomTestHost.AdminActor(admin);
            var multiRoomUser = await _host.CreateUserAsync(AppRoles.User);
            var overflowOnlyUser = await _host.CreateUserAsync(AppRoles.User);

            var (primaryId, overflowId) = await CreateFamilyWithOverflowAsync(adminActor, maxParticipants: 10);

            // multiRoomUser holds two participant rows in the family; overflowOnlyUser is not in primary.
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, primaryId, multiRoomUser.Id, "m-p");
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, overflowId, multiRoomUser.Id, "m-o");
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, overflowId, overflowOnlyUser.Id, "o-only");

            var refused = await _host.With<ITextRoomService, Response<MessageDto>>(svc =>
                svc.SendPrivateMessageAsync(primaryId, multiRoomUser.Id, overflowOnlyUser.Id, "Cross-room DM"));

            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            _host.Chat.Verify(
                c => c.SaveMessageAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<MessageOrigin>()),
                Times.Never);
        }

        [Fact]
        public async Task KickUser_DropsPresenceAcrossWholeFamily_NotifiesEachOnlineAndKickedRoom_PublishesChangedRooms_AuditsOnce_LeavesOtherFamilyUntouched()
        {
            var admin = await _host.CreateUserAsync(AppRoles.Admin);
            var adminActor = TextRoomTestHost.AdminActor(admin);
            var target = await _host.CreateUserAsync(AppRoles.User);
            var peer = await _host.CreateUserAsync(AppRoles.User);
            var tracker = _host.Services.GetRequiredService<ITextRoomPresenceTracker>();

            var (primaryId, overflow2Id) = await CreateFamilyWithOverflowAsync(adminActor, maxParticipants: 10);

            // Seed a third room in the same family where target is NOT online.
            var overflow3Id = Guid.NewGuid();
            await _host.WithDb(async db =>
            {
                var primary = await db.TextRooms.AsNoTracking().SingleAsync(r => r.Id == primaryId);
                db.TextRooms.Add(new TextRoom
                {
                    Id = overflow3Id,
                    Title = primary.Title,
                    Status = TextRoomStatus.Active,
                    Settings = primary.Settings.Clone(),
                    OpensAt = primary.OpensAt,
                    ParentRoomId = primaryId,
                    OverflowIndex = 3,
                    CreatedAt = _host.Clock.UtcNow
                });
                await db.SaveChangesAsync();
            });

            // Another unrelated family.
            var otherFamily = await TextRoomTestFixtures.CreateRoomAsync(_host, adminActor);

            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, primaryId, target.Id, "p-conn-1");
            tracker.AddConnection(primaryId, target.Id, "p-conn-2");
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, overflow2Id, target.Id, "ov2-conn");
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, otherFamily.RoomId, target.Id, "other-conn");
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, otherFamily.RoomId, peer.Id, "other-peer");

            var presenceBeforeKick = _host.Broadcaster.CallsTo(nameof(ITextRoomBroadcaster.PresenceChangedAsync)).Count;

            var kick = await _host.With<ITextRoomModerationService, Response<string>>(svc =>
                svc.KickUserAsync(primaryId, target.Id, "Harassment across rooms", adminActor));
            Assert.True(kick.Succeeded);

            // Presence dropped in primary and overflow #2, untouched in unrelated family.
            Assert.False(tracker.IsOnline(primaryId, target.Id));
            Assert.False(tracker.IsOnline(overflow2Id, target.Id));
            Assert.False(tracker.IsOnline(overflow3Id, target.Id));
            Assert.True(tracker.IsOnline(otherFamily.RoomId, target.Id));

            // UserKickedAsync called once for primary and once for overflow #2, never for overflow #3 or other family.
            var kickCalls = _host.Broadcaster.CallsTo(nameof(ITextRoomBroadcaster.UserKickedAsync));
            Assert.Equal(2, kickCalls.Count);

            var byRoom = kickCalls.ToDictionary(c => (Guid)c[0]!, c => (IReadOnlyList<string>)c[3]!);
            Assert.Equal(new[] { "p-conn-1", "p-conn-2" }, byRoom[primaryId].OrderBy(x => x).ToArray());
            Assert.Equal(new[] { "ov2-conn" }, byRoom[overflow2Id].ToArray());
            Assert.DoesNotContain(overflow3Id, byRoom.Keys);
            Assert.DoesNotContain(otherFamily.RoomId, byRoom.Keys);

            // Presence published only for rooms whose presence changed (primary and overflow #2).
            var newPresenceRoomIds = _host.Broadcaster
                .CallsTo(nameof(ITextRoomBroadcaster.PresenceChangedAsync))
                .Skip(presenceBeforeKick)
                .Select(c => (Guid)c[0]!)
                .OrderBy(id => id)
                .ToArray();
            Assert.Equal(new[] { primaryId, overflow2Id }.OrderBy(id => id).ToArray(), newPresenceRoomIds);

            // Exactly one audit entry for the removal.
            var audit = Assert.Single(_host.Audit.ByAction(AuditActions.TextRoomUserKicked));
            Assert.Equal(primaryId.ToString(), audit.EntityId);
            Assert.Equal(target.Id, audit.TargetUserId);

            // Other family remains fully usable.
            var sendInOther = await _host.With<ITextRoomService, SendTextRoomMessageResultDto>(svc =>
                svc.SendMessageAsync(otherFamily.RoomId, target.Id, "Still allowed here", senderIsStaff: false));
            Assert.Equal(SendTextRoomMessageStatus.Sent, sendInOther.Status);
            var historyInOther = await _host.With<ITextRoomService, Response<List<TextRoomMessageDto>>>(svc =>
                svc.GetMessagesAsync(otherFamily.RoomId, target.Id, beforeId: null, limit: 20));
            Assert.True(historyInOther.Succeeded);
        }

        [Fact]
        public async Task KickUser_OfflineInKickedRoomButOnlineInOverflow_NotifiesBothRoomsAndPublishesPresenceOnlyForOverflow()
        {
            var admin = await _host.CreateUserAsync(AppRoles.Admin);
            var adminActor = TextRoomTestHost.AdminActor(admin);
            var target = await _host.CreateUserAsync(AppRoles.User);
            var tracker = _host.Services.GetRequiredService<ITextRoomPresenceTracker>();

            var (primaryId, overflowId) = await CreateFamilyWithOverflowAsync(adminActor, maxParticipants: 10);

            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, primaryId, target.Id, "p-conn");
            await _host.With<ITextRoomService, bool>(async svc =>
            {
                await svc.LeaveAsync(primaryId, target.Id, "p-conn");
                return true;
            });
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, overflowId, target.Id, "ov-conn");

            var presenceBefore = _host.Broadcaster.CallsTo(nameof(ITextRoomBroadcaster.PresenceChangedAsync)).Count;

            var kick = await _host.With<ITextRoomModerationService, Response<string>>(svc =>
                svc.KickUserAsync(primaryId, target.Id, "Delayed sanction", adminActor));
            Assert.True(kick.Succeeded);

            Assert.False(tracker.IsOnline(overflowId, target.Id));

            var kickCalls = _host.Broadcaster.CallsTo(nameof(ITextRoomBroadcaster.UserKickedAsync));
            Assert.Equal(2, kickCalls.Count);
            var byRoom = kickCalls.ToDictionary(c => (Guid)c[0]!, c => (IReadOnlyList<string>)c[3]!);
            Assert.Empty(byRoom[primaryId]);
            Assert.Equal(new[] { "ov-conn" }, byRoom[overflowId].ToArray());

            var publishedRoomIds = _host.Broadcaster
                .CallsTo(nameof(ITextRoomBroadcaster.PresenceChangedAsync))
                .Skip(presenceBefore)
                .Select(c => (Guid)c[0]!)
                .ToArray();
            Assert.Equal(new[] { overflowId }, publishedRoomIds);

            Assert.Single(_host.Audit.ByAction(AuditActions.TextRoomUserKicked));
        }

        [Fact]
        public async Task KickUser_RefusedByRoleOrMissingParticipantOrDatabaseFailure_LeavesFamilyPresenceAndStateUntouched()
        {
            var admin = await _host.CreateUserAsync(AppRoles.Admin);
            var moderator = await _host.CreateUserAsync(AppRoles.Moderator);
            var coach = await _host.CreateUserAsync(AppRoles.Coach);
            var overflowOnly = await _host.CreateUserAsync(AppRoles.User);
            var adminActor = TextRoomTestHost.AdminActor(admin);
            var modActor = TextRoomTestHost.ModeratorActor(moderator);
            var tracker = _host.Services.GetRequiredService<ITextRoomPresenceTracker>();

            var (primaryId, overflowId) = await CreateFamilyWithOverflowAsync(adminActor, maxParticipants: 10);

            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, primaryId, coach.Id, "coach-p");
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, overflowId, coach.Id, "coach-o");
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, overflowId, overflowOnly.Id, "ov-only");

            // Moderator cannot kick Coach.
            var forbidden = await _host.With<ITextRoomModerationService, Response<string>>(svc =>
                svc.KickUserAsync(primaryId, coach.Id, "Unauthorized kick", modActor));
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
            Assert.True(tracker.IsOnline(primaryId, coach.Id));
            Assert.True(tracker.IsOnline(overflowId, coach.Id));
            Assert.False(await _host.WithDb(db =>
                db.TextRoomParticipants.AnyAsync(p => p.UserId == coach.Id && p.IsKicked)));

            // Kick on primary fails NotFound when user only has a participant row in overflow.
            var notFound = await _host.With<ITextRoomModerationService, Response<string>>(svc =>
                svc.KickUserAsync(primaryId, overflowOnly.Id, "Wrong room", adminActor));
            Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);
            Assert.True(tracker.IsOnline(overflowId, overflowOnly.Id));
            Assert.Empty(_host.Broadcaster.CallsTo(nameof(ITextRoomBroadcaster.UserKickedAsync)));
            Assert.Empty(_host.Audit.ByAction(AuditActions.TextRoomUserKicked));

            // Database save failure during kick leaves presence, audit and broadcaster untouched.
            var interceptor = new FailingCommandInterceptor(sql =>
                sql.Contains("UPDATE", StringComparison.OrdinalIgnoreCase)
                && sql.Contains("TextRoomParticipants", StringComparison.OrdinalIgnoreCase));

            using var failingHost = new TextRoomTestHost(configureDb: options => options.AddInterceptors(interceptor));

            var fAdmin = await failingHost.CreateUserAsync(AppRoles.Admin);
            var fTarget = await failingHost.CreateUserAsync(AppRoles.User);
            var fActor = TextRoomTestHost.AdminActor(fAdmin);
            var fRoom = await TextRoomTestFixtures.CreateRoomAsync(failingHost, fActor);
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(failingHost, fRoom.RoomId, fTarget.Id, "f-conn");

            interceptor.Armed = true;
            await Assert.ThrowsAsync<DbUpdateException>(() =>
                failingHost.With<ITextRoomModerationService, Response<string>>(svc =>
                    svc.KickUserAsync(fRoom.RoomId, fTarget.Id, "DB fails mid-kick", fActor)));
            interceptor.Armed = false;

            var fTracker = failingHost.Services.GetRequiredService<ITextRoomPresenceTracker>();
            Assert.True(fTracker.IsOnline(fRoom.RoomId, fTarget.Id));
            Assert.False(await failingHost.WithDb(db =>
                db.TextRoomParticipants.AnyAsync(p => p.TextRoomId == fRoom.RoomId && p.UserId == fTarget.Id && p.IsKicked)));
            Assert.Empty(failingHost.Broadcaster.CallsTo(nameof(ITextRoomBroadcaster.UserKickedAsync)));
            Assert.Empty(failingHost.Audit.ByAction(AuditActions.TextRoomUserKicked));
        }

        [Fact]
        public async Task FamilyLock_JoinAndKickOnOverflowWaitForPrimaryGate_AndUnknownRoomCreatesNoGate()
        {
            var lookupCounter = new LookupSignalInterceptor(expectedCount: 2);
            using var host = new TextRoomTestHost(configureDb: o => o.AddInterceptors(lookupCounter));

            var admin = await host.CreateUserAsync(AppRoles.Admin);
            var adminActor = TextRoomTestHost.AdminActor(admin);
            var joiner = await host.CreateUserAsync(AppRoles.User);
            var target = await host.CreateUserAsync(AppRoles.User);

            var filler1 = await host.CreateUserAsync(AppRoles.User);
            var filler2 = await host.CreateUserAsync(AppRoles.User);
            var primary = await TextRoomTestFixtures.CreateRoomAsync(
                host,
                adminActor,
                TextRoomTestFixtures.ValidRoomDto(configureSettings: s =>
                {
                    s.MaxParticipants = 2;
                    s.AutoOverflowEnabled = true;
                    s.MaxOverflowInstances = 2;
                }));
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(host, primary.RoomId, filler1.Id, "f1");
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(host, primary.RoomId, filler2.Id, "f2");
            var overflowId = await TextRoomTestFixtures.JoinAndGoOnlineAsync(host, primary.RoomId, target.Id, "t-ov");
            Assert.NotEqual(primary.RoomId, overflowId);

            var familyLocks = host.Services.GetRequiredService<TextRoomFamilyLockProvider>();
            var gatesAfterSetup = familyLocks.GateCount;
            Assert.Equal(1, gatesAfterSetup);

            var primaryGate = familyLocks.ForFamily(primary.RoomId);
            await primaryGate.WaitAsync();
            var released = false;
            try
            {
                lookupCounter.Arm();

                var joinTask = Task.Run(() => host.With<ITextRoomService, TextRoomJoinResultDto>(svc =>
                    svc.JoinAsync(overflowId, joiner.Id, viewerIsStaff: false, "j-ov")));
                var kickTask = Task.Run(() => host.With<ITextRoomModerationService, Response<string>>(svc =>
                    svc.KickUserAsync(overflowId, target.Id, "Waiting on primary gate", adminActor)));

                await lookupCounter.Reached.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(joinTask.IsCompleted);
                Assert.False(kickTask.IsCompleted);

                primaryGate.Release();
                released = true;

                await Task.WhenAll(joinTask, kickTask).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(TextRoomJoinStatus.Joined, (await joinTask).Status);
                Assert.True((await kickTask).Succeeded);
            }
            finally
            {
                if (!released)
                    primaryGate.Release();
            }

            // Overflow operations used the primary gate and did not create a gate for overflowId.
            Assert.Equal(gatesAfterSetup, familyLocks.GateCount);

            // Unknown room IDs create no gate on either join or kick.
            var unknownJoin = await host.With<ITextRoomService, TextRoomJoinResultDto>(svc =>
                svc.JoinAsync(Guid.NewGuid(), joiner.Id, viewerIsStaff: false, "u-join"));
            var unknownKick = await host.With<ITextRoomModerationService, Response<string>>(svc =>
                svc.KickUserAsync(Guid.NewGuid(), target.Id, "Unknown room", adminActor));

            Assert.Equal(TextRoomJoinStatus.NotFound, unknownJoin.Status);
            Assert.Equal(HttpStatusCode.NotFound, unknownKick.StatusCode);
            Assert.Equal(gatesAfterSetup, familyLocks.GateCount);
        }

        [Fact]
        public async Task HubLeaveTextRoom_RemovesFromGroupBeforeLeaveAsync_AndStillRemovesWhenLeaveAsyncThrows()
        {
            var roomId = Guid.NewGuid();
            var userId = Guid.NewGuid();
            var groupName = TextRoomHub.RoomGroup(roomId);
            var order = new List<string>();

            var groups = new Mock<IGroupManager>();
            groups
                .Setup(g => g.RemoveFromGroupAsync("leave-conn", groupName, It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    order.Add("remove-group");
                    return Task.CompletedTask;
                });

            var service = new Mock<ITextRoomService>();
            service
                .Setup(s => s.LeaveAsync(roomId, userId, "leave-conn"))
                .Returns(() =>
                {
                    order.Add("leave-service");
                    return Task.CompletedTask;
                });

            var hub = CreateHub(
                service.Object, Mock.Of<ITextRoomModerationService>(), userId, "leave-conn", groups.Object, AppRoles.User);
            await hub.LeaveTextRoom(roomId);
            Assert.Equal(new[] { "remove-group", "leave-service" }, order);

            order.Clear();
            service
                .Setup(s => s.LeaveAsync(roomId, userId, "leave-conn"))
                .ThrowsAsync(new InvalidOperationException("DB down on leave"));

            await Assert.ThrowsAsync<InvalidOperationException>(() => hub.LeaveTextRoom(roomId));
            Assert.Equal(new[] { "remove-group" }, order);
        }

        [Fact]
        public async Task HubJoinTextRoom_WhenAddToGroupOrKickCheckThrowsOrReportsKicked_RunsBothCleanupsAndRethrowsOriginal()
        {
            var roomId = Guid.NewGuid();
            var userId = Guid.NewGuid();
            var groupName = TextRoomHub.RoomGroup(roomId);
            var joinedOutcome = new TextRoomJoinResultDto { Status = TextRoomJoinStatus.Joined, RoomId = roomId };

            // Case 1: AddToGroupAsync throws and RemoveFromGroupAsync also throws -> LeaveAsync still runs, original rethrown.
            {
                var groups = new Mock<IGroupManager>();
                var originalEx = new InvalidOperationException("AddToGroup failed");
                groups
                    .Setup(g => g.AddToGroupAsync("c1", groupName, It.IsAny<CancellationToken>()))
                    .ThrowsAsync(originalEx);
                groups
                    .Setup(g => g.RemoveFromGroupAsync("c1", groupName, It.IsAny<CancellationToken>()))
                    .ThrowsAsync(new TimeoutException("Cleanup remove failed"));

                var service = new Mock<ITextRoomService>();
                service.Setup(s => s.JoinAsync(roomId, userId, false, "c1")).ReturnsAsync(joinedOutcome);

                var hub = CreateHub(service.Object, Mock.Of<ITextRoomModerationService>(), userId, "c1", groups.Object, AppRoles.User);
                var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => hub.JoinTextRoom(roomId));

                Assert.Same(originalEx, thrown);
                groups.Verify(g => g.RemoveFromGroupAsync("c1", groupName, It.IsAny<CancellationToken>()), Times.Once);
                service.Verify(s => s.LeaveAsync(roomId, userId, "c1"), Times.Once);
            }

            // Case 2: IsKickedFromFamilyAsync throws and LeaveAsync also throws -> RemoveFromGroupAsync ran, original rethrown.
            {
                var groups = new Mock<IGroupManager>();
                var originalEx = new InvalidOperationException("Kick check failed");
                var service = new Mock<ITextRoomService>();
                service.Setup(s => s.JoinAsync(roomId, userId, false, "c2")).ReturnsAsync(joinedOutcome);
                service.Setup(s => s.IsKickedFromFamilyAsync(roomId, userId)).ThrowsAsync(originalEx);
                service.Setup(s => s.LeaveAsync(roomId, userId, "c2")).ThrowsAsync(new TimeoutException("Cleanup leave failed"));

                var hub = CreateHub(service.Object, Mock.Of<ITextRoomModerationService>(), userId, "c2", groups.Object, AppRoles.User);
                var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() => hub.JoinTextRoom(roomId));

                Assert.Same(originalEx, thrown);
                groups.Verify(g => g.RemoveFromGroupAsync("c2", groupName, It.IsAny<CancellationToken>()), Times.Once);
                service.Verify(s => s.LeaveAsync(roomId, userId, "c2"), Times.Once);
            }

            // Case 3: IsKickedFromFamilyAsync returns true -> both RemoveFromGroupAsync and LeaveAsync run, presence cleared.
            {
                var admin = await _host.CreateUserAsync(AppRoles.Admin);
                var user = await _host.CreateUserAsync(AppRoles.User);
                var room = await TextRoomTestFixtures.CreateRoomAsync(_host, TextRoomTestHost.AdminActor(admin));
                var tracker = _host.Services.GetRequiredService<ITextRoomPresenceTracker>();
                var realGroup = TextRoomHub.RoomGroup(room.RoomId);

                var groups = new Mock<IGroupManager>();
                groups
                    .Setup(g => g.AddToGroupAsync("c3", realGroup, It.IsAny<CancellationToken>()))
                    .Returns(async () =>
                    {
                        // Flip IsKicked directly in DB without calling KickUserAsync so LeaveAsync must clear presence.
                        await _host.WithDb(db => db.TextRoomParticipants
                            .Where(p => p.TextRoomId == room.RoomId && p.UserId == user.Id)
                            .ExecuteUpdateAsync(s => s.SetProperty(p => p.IsKicked, true)));
                    });
                groups
                    .Setup(g => g.RemoveFromGroupAsync("c3", realGroup, It.IsAny<CancellationToken>()))
                    .ThrowsAsync(new InvalidOperationException("Remove failed during kicked cleanup"));

                await using var scope = _host.CreateScope();
                var hub = CreateHub(
                    scope.ServiceProvider.GetRequiredService<ITextRoomService>(),
                    scope.ServiceProvider.GetRequiredService<ITextRoomModerationService>(),
                    user.Id,
                    "c3",
                    groups.Object,
                    AppRoles.User);

                var result = await hub.JoinTextRoom(room.RoomId);

                Assert.Equal(TextRoomJoinStatus.Kicked, result.Status);
                groups.Verify(g => g.RemoveFromGroupAsync("c3", realGroup, It.IsAny<CancellationToken>()), Times.Once);
                Assert.False(tracker.IsOnline(room.RoomId, user.Id));
            }
        }

        [Fact]
        public async Task JoinAsync_BuildResultFails_ReleasesSeatForNewConnection_KeepsSecondAndRepeatedConnections()
        {
            var interceptor = new FailingCommandInterceptor(sql =>
                sql.Contains("SELECT", StringComparison.OrdinalIgnoreCase)
                && sql.Contains("TextRoomMessages", StringComparison.OrdinalIgnoreCase));

            using var host = new TextRoomTestHost(configureDb: o => o.AddInterceptors(interceptor));

            var admin = await host.CreateUserAsync(AppRoles.Admin);
            var occupant = await host.CreateUserAsync(AppRoles.User);
            var u1 = await host.CreateUserAsync(AppRoles.User);
            var u2 = await host.CreateUserAsync(AppRoles.User);
            var tracker = host.Services.GetRequiredService<ITextRoomPresenceTracker>();

            var room = await TextRoomTestFixtures.CreateRoomAsync(
                host,
                TextRoomTestHost.AdminActor(admin),
                TextRoomTestFixtures.ValidRoomDto(configureSettings: s =>
                {
                    s.MaxParticipants = 2;
                    s.AutoOverflowEnabled = false;
                }));

            await TextRoomTestFixtures.JoinAndGoOnlineAsync(host, room.RoomId, occupant.Id, "occ-1");

            // First connection of u1 fails while building history -> seat is freed so u2 can join.
            interceptor.Armed = true;
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                host.With<ITextRoomService, TextRoomJoinResultDto>(svc =>
                    svc.JoinAsync(room.RoomId, u1.Id, viewerIsStaff: false, "u1-c1")));
            interceptor.Armed = false;

            Assert.False(tracker.IsOnline(room.RoomId, u1.Id));
            Assert.Equal(1, tracker.GetOnlineCount(room.RoomId));

            var u2Join = await host.With<ITextRoomService, TextRoomJoinResultDto>(svc =>
                svc.JoinAsync(room.RoomId, u2.Id, viewerIsStaff: false, "u2-c1"));
            Assert.Equal(TextRoomJoinStatus.Joined, u2Join.Status);
            Assert.Equal(2, tracker.GetOnlineCount(room.RoomId));

            // Second connection of u2 fails -> u2-c2 is removed, but u2-c1 keeps u2 online.
            interceptor.Armed = true;
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                host.With<ITextRoomService, TextRoomJoinResultDto>(svc =>
                    svc.JoinAsync(room.RoomId, u2.Id, viewerIsStaff: false, "u2-c2")));
            interceptor.Armed = false;

            Assert.True(tracker.IsOnline(room.RoomId, u2.Id));
            var removeSecond = tracker.RemoveConnectionFromRoom(room.RoomId, "u2-c2");
            Assert.Null(removeSecond);

            // Repeated join of the same connection u2-c1 fails -> u2-c1 stays in presence.
            interceptor.Armed = true;
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                host.With<ITextRoomService, TextRoomJoinResultDto>(svc =>
                    svc.JoinAsync(room.RoomId, u2.Id, viewerIsStaff: false, "u2-c1")));
            interceptor.Armed = false;

            Assert.True(tracker.IsOnline(room.RoomId, u2.Id));
        }

        [Fact]
        public async Task JoinAsync_FailingBroadcastsAfterSuccessfulJoin_AreLoggedAndDoNotFailJoin()
        {
            var failBroadcasts = false;
            var broadcasterMock = new Mock<ITextRoomBroadcaster>();
            broadcasterMock
                .Setup(b => b.RoomListChangedAsync())
                .Returns(() => failBroadcasts
                    ? Task.FromException(new InvalidOperationException("Room list broadcast failed"))
                    : Task.CompletedTask);
            broadcasterMock
                .Setup(b => b.PresenceChangedAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>()))
                .Returns(() => failBroadcasts
                    ? Task.FromException(new InvalidOperationException("Presence broadcast failed"))
                    : Task.CompletedTask);

            var logMessages = new List<(LogLevel Level, Exception? Exception)>();
            var loggerProvider = new ActionLoggerProvider((level, _, ex) => logMessages.Add((level, ex)));

            using var host = new TextRoomTestHost(services =>
            {
                services.Replace(ServiceDescriptor.Singleton(broadcasterMock.Object));
                services.AddLogging(b => b.AddProvider(loggerProvider));
            });

            var admin = await host.CreateUserAsync(AppRoles.Admin);
            var u1 = await host.CreateUserAsync(AppRoles.User);
            var u2 = await host.CreateUserAsync(AppRoles.User);
            var u3 = await host.CreateUserAsync(AppRoles.User);

            var primary = await TextRoomTestFixtures.CreateRoomAsync(
                host,
                TextRoomTestHost.AdminActor(admin),
                TextRoomTestFixtures.ValidRoomDto(configureSettings: s =>
                {
                    s.MaxParticipants = 2;
                    s.AutoOverflowEnabled = true;
                    s.MaxOverflowInstances = 2;
                }));

            await TextRoomTestFixtures.JoinAndGoOnlineAsync(host, primary.RoomId, u1.Id, "c1");
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(host, primary.RoomId, u2.Id, "c2");

            logMessages.Clear();
            failBroadcasts = true;
            var overflowJoin = await host.With<ITextRoomService, TextRoomJoinResultDto>(svc =>
                svc.JoinAsync(primary.RoomId, u3.Id, viewerIsStaff: false, "c3"));
            failBroadcasts = false;

            Assert.Equal(TextRoomJoinStatus.Redirected, overflowJoin.Status);
            Assert.NotNull(overflowJoin.RoomId);
            Assert.Contains(logMessages, m => m.Level == LogLevel.Warning && m.Exception?.Message == "Room list broadcast failed");
            Assert.Contains(logMessages, m => m.Level == LogLevel.Warning && m.Exception?.Message == "Presence broadcast failed");
        }

        [Fact]
        public async Task JoinAsync_SecondFamilyJoinIsNotBlockedWhileFirstLoadsHistory()
        {
            var gateInterceptor = new FirstHistoryQueryGateInterceptor();
            using var host = new TextRoomTestHost(configureDb: o => o.AddInterceptors(gateInterceptor));

            var admin = await host.CreateUserAsync(AppRoles.Admin);
            var adminActor = TextRoomTestHost.AdminActor(admin);
            var f1 = await host.CreateUserAsync(AppRoles.User);
            var f2 = await host.CreateUserAsync(AppRoles.User);
            var f3 = await host.CreateUserAsync(AppRoles.User);
            var firstJoiner = await host.CreateUserAsync(AppRoles.User);
            var secondJoiner = await host.CreateUserAsync(AppRoles.User);

            var primary = await TextRoomTestFixtures.CreateRoomAsync(
                host,
                adminActor,
                TextRoomTestFixtures.ValidRoomDto(configureSettings: s =>
                {
                    s.MaxParticipants = 2;
                    s.AutoOverflowEnabled = true;
                    s.MaxOverflowInstances = 2;
                }));
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(host, primary.RoomId, f1.Id, "f1");
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(host, primary.RoomId, f2.Id, "f2");
            var overflowId = await TextRoomTestFixtures.JoinAndGoOnlineAsync(host, primary.RoomId, f3.Id, "f3");
            await host.With<ITextRoomService, bool>(async svc =>
            {
                await svc.LeaveAsync(primary.RoomId, f1.Id, "f1");
                await svc.LeaveAsync(primary.RoomId, f2.Id, "f2");
                await svc.LeaveAsync(overflowId, f3.Id, "f3");
                return true;
            });

            gateInterceptor.ArmOnce();

            var firstJoinTask = Task.Run(() => host.With<ITextRoomService, TextRoomJoinResultDto>(svc =>
                svc.JoinAsync(primary.RoomId, firstJoiner.Id, viewerIsStaff: false, "first-c")));

            await gateInterceptor.EnteredHistoryQuery.WaitAsync(TimeSpan.FromSeconds(5));

            var secondJoinResult = await host.With<ITextRoomService, TextRoomJoinResultDto>(svc =>
                svc.JoinAsync(overflowId, secondJoiner.Id, viewerIsStaff: false, "second-c"))
                .WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(TextRoomJoinStatus.Joined, secondJoinResult.Status);
            Assert.False(firstJoinTask.IsCompleted);

            gateInterceptor.Release();
            var firstJoinResult = await firstJoinTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(TextRoomJoinStatus.Joined, firstJoinResult.Status);
        }

        [Fact]
        public async Task KickUser_FamilyRoomIdQueryFails_SavesNothingKeepsOnlineAndAllowsRetry()
        {
            var interceptor = new FailingCommandInterceptor(sql =>
                sql.Contains("SELECT", StringComparison.OrdinalIgnoreCase)
                && sql.Contains("TextRooms", StringComparison.OrdinalIgnoreCase)
                && sql.Contains("OverflowIndex", StringComparison.OrdinalIgnoreCase));

            using var host = new TextRoomTestHost(configureDb: o => o.AddInterceptors(interceptor));

            var admin = await host.CreateUserAsync(AppRoles.Admin);
            var adminActor = TextRoomTestHost.AdminActor(admin);
            var target = await host.CreateUserAsync(AppRoles.User);
            var filler1 = await host.CreateUserAsync(AppRoles.User);
            var filler2 = await host.CreateUserAsync(AppRoles.User);
            var tracker = host.Services.GetRequiredService<ITextRoomPresenceTracker>();

            var primary = await TextRoomTestFixtures.CreateRoomAsync(
                host,
                adminActor,
                TextRoomTestFixtures.ValidRoomDto(configureSettings: s =>
                {
                    s.MaxParticipants = 2;
                    s.AutoOverflowEnabled = true;
                    s.MaxOverflowInstances = 2;
                }));
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(host, primary.RoomId, filler1.Id, "f1");
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(host, primary.RoomId, filler2.Id, "f2");
            var overflowId = await TextRoomTestFixtures.JoinAndGoOnlineAsync(host, primary.RoomId, target.Id, "t-ov");
            await host.With<ITextRoomService, bool>(async svc =>
            {
                await svc.LeaveAsync(primary.RoomId, filler1.Id, "f1");
                return true;
            });
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(host, primary.RoomId, target.Id, "t-p");

            interceptor.Armed = true;
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                host.With<ITextRoomModerationService, Response<string>>(svc =>
                    svc.KickUserAsync(primary.RoomId, target.Id, "Room id lookup fails", adminActor)));
            interceptor.Armed = false;

            Assert.False(await host.WithDb(db =>
                db.TextRoomParticipants.AnyAsync(p => p.UserId == target.Id && p.IsKicked)));
            Assert.True(tracker.IsOnline(primary.RoomId, target.Id));
            Assert.True(tracker.IsOnline(overflowId, target.Id));
            Assert.Empty(host.Broadcaster.CallsTo(nameof(ITextRoomBroadcaster.UserKickedAsync)));
            Assert.Empty(host.Audit.ByAction(AuditActions.TextRoomUserKicked));

            // Retry succeeds cleanly.
            var retry = await host.With<ITextRoomModerationService, Response<string>>(svc =>
                svc.KickUserAsync(primary.RoomId, target.Id, "Retry after transient error", adminActor));
            Assert.True(retry.Succeeded);
            Assert.True(await host.WithDb(db =>
                db.TextRoomParticipants.AnyAsync(p => p.TextRoomId == primary.RoomId && p.UserId == target.Id && p.IsKicked)));
            Assert.False(tracker.IsOnline(primary.RoomId, target.Id));
            Assert.False(tracker.IsOnline(overflowId, target.Id));
            Assert.Single(host.Audit.ByAction(AuditActions.TextRoomUserKicked));
        }

        [Fact]
        public async Task KickUser_BroadcastRunsBeforeAudit_AndOneFailingRoomDoesNotStopOtherRoomsOrFailKick()
        {
            var timeline = new List<string>();
            var primaryId = Guid.Empty;
            var overflowId = Guid.Empty;
            var armed = false;

            var broadcasterMock = new Mock<ITextRoomBroadcaster>();
            broadcasterMock
                .Setup(b => b.UserKickedAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>()))
                .Returns((Guid rId, Guid _, string _, IReadOnlyList<string> _) =>
                {
                    if (!armed)
                        return Task.CompletedTask;

                    if (rId == primaryId)
                    {
                        timeline.Add("kick:primary");
                        return Task.FromException(new InvalidOperationException("Primary kick broadcast failed"));
                    }

                    timeline.Add("kick:overflow");
                    return Task.CompletedTask;
                });
            broadcasterMock
                .Setup(b => b.PresenceChangedAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<bool>()))
                .Returns((Guid rId, int _, int _, bool _) =>
                {
                    if (!armed)
                        return Task.CompletedTask;

                    if (rId == primaryId)
                    {
                        timeline.Add("presence:primary");
                        return Task.FromException(new InvalidOperationException("Primary presence broadcast failed"));
                    }

                    if (rId == overflowId)
                        timeline.Add("presence:overflow");
                    return Task.CompletedTask;
                });

            var auditMock = new Mock<IAuditLogService>();
            auditMock
                .Setup(a => a.RecordAsync(It.IsAny<AuditEntry>()))
                .Returns((AuditEntry entry) =>
                {
                    if (entry.Action == AuditActions.TextRoomUserKicked)
                        timeline.Add("audit:kick");
                    return Task.CompletedTask;
                });

            using var host = new TextRoomTestHost(services =>
            {
                services.Replace(ServiceDescriptor.Singleton(broadcasterMock.Object));
                services.Replace(ServiceDescriptor.Singleton(auditMock.Object));
            });

            var admin = await host.CreateUserAsync(AppRoles.Admin);
            var adminActor = TextRoomTestHost.AdminActor(admin);
            var target = await host.CreateUserAsync(AppRoles.User);
            var f1 = await host.CreateUserAsync(AppRoles.User);
            var f2 = await host.CreateUserAsync(AppRoles.User);

            var primary = await TextRoomTestFixtures.CreateRoomAsync(
                host,
                adminActor,
                TextRoomTestFixtures.ValidRoomDto(configureSettings: s =>
                {
                    s.MaxParticipants = 2;
                    s.AutoOverflowEnabled = true;
                    s.MaxOverflowInstances = 2;
                }));
            primaryId = primary.RoomId;
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(host, primaryId, f1.Id, "f1");
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(host, primaryId, f2.Id, "f2");
            overflowId = await TextRoomTestFixtures.JoinAndGoOnlineAsync(host, primaryId, target.Id, "t-ov");
            await host.With<ITextRoomService, bool>(async svc =>
            {
                await svc.LeaveAsync(primaryId, f1.Id, "f1");
                return true;
            });
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(host, primaryId, target.Id, "t-p");

            timeline.Clear();
            armed = true;
            var kick = await host.With<ITextRoomModerationService, Response<string>>(svc =>
                svc.KickUserAsync(primaryId, target.Id, "Partial broadcast failure", adminActor));
            armed = false;

            Assert.True(kick.Succeeded);
            Assert.Equal(
                new[] { "kick:primary", "kick:overflow", "presence:primary", "presence:overflow", "audit:kick" },
                timeline);
        }

        [Fact]
        public async Task HubJoinTextRoom_KickOccursBetweenLockReleaseAndAddToGroup_RemovesFromGroupAndReturnsKicked()
        {
            var admin = await _host.CreateUserAsync(AppRoles.Admin);
            var adminActor = TextRoomTestHost.AdminActor(admin);
            var target = await _host.CreateUserAsync(AppRoles.User);
            var seat1 = await _host.CreateUserAsync(AppRoles.User);
            var seat2 = await _host.CreateUserAsync(AppRoles.User);
            var tracker = _host.Services.GetRequiredService<ITextRoomPresenceTracker>();

            var (primaryId, overflowId) = await CreateFamilyWithOverflowAsync(adminActor, maxParticipants: 2);

            // Target has a participant row in primary (offline), then primary fills up so joining primary redirects to overflow.
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, primaryId, target.Id, "old-conn");
            await _host.With<ITextRoomService, bool>(async svc =>
            {
                await svc.LeaveAsync(primaryId, target.Id, "old-conn");
                return true;
            });
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, primaryId, seat1.Id, "s1");
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, primaryId, seat2.Id, "s2");

            var groupMembership = new HashSet<(string ConnectionId, string Group)>();
            var groupEvents = new List<string>();
            var groups = new Mock<IGroupManager>();
            groups
                .Setup(g => g.AddToGroupAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns(async (string connId, string group, CancellationToken _) =>
                {
                    // Simulate a kick completing after JoinAsync released the family lock and before AddToGroupAsync completes.
                    var kick = await _host.With<ITextRoomModerationService, Response<string>>(svc =>
                        svc.KickUserAsync(primaryId, target.Id, "Mid-join kick", adminActor));
                    Assert.True(kick.Succeeded);

                    groupMembership.Add((connId, group));
                    groupEvents.Add($"add:{group}");
                });
            groups
                .Setup(g => g.RemoveFromGroupAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns((string connId, string group, CancellationToken _) =>
                {
                    groupMembership.Remove((connId, group));
                    groupEvents.Add($"remove:{group}");
                    return Task.CompletedTask;
                });

            await using var scope = _host.CreateScope();
            var hub = CreateHub(
                scope.ServiceProvider.GetRequiredService<ITextRoomService>(),
                scope.ServiceProvider.GetRequiredService<ITextRoomModerationService>(),
                target.Id,
                "racing-conn",
                groups.Object,
                AppRoles.User);

            var result = await hub.JoinTextRoom(primaryId);

            Assert.Equal(TextRoomJoinStatus.Kicked, result.Status);
            Assert.Null(result.RoomId);
            Assert.Null(result.Config);
            Assert.Empty(result.RecentMessages);

            var expectedGroup = TextRoomHub.RoomGroup(overflowId);
            Assert.Equal(new[] { $"add:{expectedGroup}", $"remove:{expectedGroup}" }, groupEvents);
            Assert.Empty(groupMembership);
            Assert.False(tracker.IsOnline(primaryId, target.Id));
            Assert.False(tracker.IsOnline(overflowId, target.Id));
        }

        [Fact]
        public async Task HubJoinTextRoom_NonKickedUser_StaysInGroupAndReceivesJoinedOutcome()
        {
            var admin = await _host.CreateUserAsync(AppRoles.Admin);
            var member = await _host.CreateUserAsync(AppRoles.User);
            var room = await TextRoomTestFixtures.CreateRoomAsync(_host, TextRoomTestHost.AdminActor(admin));

            var groups = new Mock<IGroupManager>();
            await using var scope = _host.CreateScope();
            var hub = CreateHub(
                scope.ServiceProvider.GetRequiredService<ITextRoomService>(),
                scope.ServiceProvider.GetRequiredService<ITextRoomModerationService>(),
                member.Id,
                "healthy-conn",
                groups.Object,
                AppRoles.User);

            var result = await hub.JoinTextRoom(room.RoomId);

            Assert.Equal(TextRoomJoinStatus.Joined, result.Status);
            Assert.Equal(room.RoomId, result.RoomId);
            groups.Verify(
                g => g.AddToGroupAsync("healthy-conn", TextRoomHub.RoomGroup(room.RoomId), It.IsAny<CancellationToken>()),
                Times.Once);
            groups.Verify(
                g => g.RemoveFromGroupAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
                Times.Never);
        }

        [Fact]
        public async Task KickedStaffMember_RefusedAcrossFamily_PreservingNoStaffKickExemption()
        {
            var admin = await _host.CreateUserAsync(AppRoles.Admin);
            var moderator = await _host.CreateUserAsync(AppRoles.Moderator);
            var peer = await _host.CreateUserAsync(AppRoles.User);
            var adminActor = TextRoomTestHost.AdminActor(admin);

            var (primaryId, overflowId) = await CreateFamilyWithOverflowAsync(adminActor, maxParticipants: 10);

            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, primaryId, moderator.Id, "mod-p", isStaff: true);
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, overflowId, moderator.Id, "mod-o", isStaff: true);
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, primaryId, peer.Id, "peer-p");
            var peerMsg = await _host.With<ITextRoomService, SendTextRoomMessageResultDto>(svc =>
                svc.SendMessageAsync(primaryId, peer.Id, "Peer line", senderIsStaff: false));

            var kick = await _host.With<ITextRoomModerationService, Response<string>>(svc =>
                svc.KickUserAsync(overflowId, moderator.Id, "Admin removed moderator", adminActor));
            Assert.True(kick.Succeeded);

            var join = await _host.With<ITextRoomService, TextRoomJoinResultDto>(svc =>
                svc.JoinAsync(primaryId, moderator.Id, viewerIsStaff: true, TextRoomTestFixtures.NewConnectionId()));
            var history = await _host.With<ITextRoomService, Response<List<TextRoomMessageDto>>>(svc =>
                svc.GetMessagesAsync(primaryId, moderator.Id, beforeId: null, limit: 20));
            var send = await _host.With<ITextRoomService, SendTextRoomMessageResultDto>(svc =>
                svc.SendMessageAsync(primaryId, moderator.Id, "Staff retry", senderIsStaff: true));
            var pm = await _host.With<ITextRoomService, Response<MessageDto>>(svc =>
                svc.SendPrivateMessageAsync(primaryId, moderator.Id, peer.Id, "Staff DM"));
            var report = await _host.With<ITextRoomReportService, Response<TextRoomReportResultDto>>(svc =>
                svc.ReportMessageAsync(
                    moderator.Id,
                    peerMsg.Message!.Id,
                    new ReportTextRoomMessageDto { Category = ReportCategory.Spam }));

            Assert.Equal(TextRoomJoinStatus.Kicked, join.Status);
            Assert.Equal(HttpStatusCode.Forbidden, history.StatusCode);
            Assert.Equal(SendTextRoomMessageStatus.NotMember, send.Status);
            Assert.Equal(HttpStatusCode.Forbidden, pm.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, report.StatusCode);
        }

        [Fact]
        public async Task ClosingOverflowOrClearingHistory_DoesNotLiftFamilyRemoval()
        {
            var admin = await _host.CreateUserAsync(AppRoles.Admin);
            var adminActor = TextRoomTestHost.AdminActor(admin);
            var target = await _host.CreateUserAsync(AppRoles.User);
            var peer = await _host.CreateUserAsync(AppRoles.User);

            var primary = await TextRoomTestFixtures.CreateRoomAsync(
                _host,
                adminActor,
                TextRoomTestFixtures.ValidRoomDto(
                    configureSettings: s =>
                    {
                        s.IsAlwaysOn = true;
                        s.DurationMinutes = null;
                        s.RotateTopicEveryMinutes = 60;
                        s.ClearHistoryOnRotate = true;
                        s.MaxParticipants = 2;
                        s.AutoOverflowEnabled = true;
                        s.MaxOverflowInstances = 2;
                    },
                    configure: d => d.TopicPool = new List<TextRoomTopicDto>
                    {
                        TextRoomTestFixtures.Topic("Topic Next")
                    }));

            var filler1 = await _host.CreateUserAsync(AppRoles.User);
            var filler2 = await _host.CreateUserAsync(AppRoles.User);
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, primary.RoomId, filler1.Id, "f1");
            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, primary.RoomId, filler2.Id, "f2");
            var overflowId = await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, primary.RoomId, target.Id, "t-ov");
            Assert.NotEqual(primary.RoomId, overflowId);

            await TextRoomTestFixtures.JoinAndGoOnlineAsync(_host, primary.RoomId, peer.Id, "peer-p", isStaff: true);
            var msg = await _host.With<ITextRoomService, SendTextRoomMessageResultDto>(svc =>
                svc.SendMessageAsync(primary.RoomId, peer.Id, "Room message", senderIsStaff: true));

            var kick = await _host.With<ITextRoomModerationService, Response<string>>(svc =>
                svc.KickUserAsync(overflowId, target.Id, "Kicked before close and clear", adminActor));
            Assert.True(kick.Succeeded);

            // Close the overflow room where the kick happened and rotate/clear history on the primary room.
            await _host.WithDb(db => db.TextRooms
                .Where(r => r.Id == overflowId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.Status, TextRoomStatus.Closed)
                    .SetProperty(r => r.ClosedAt, _host.Clock.UtcNow)));

            _host.Clock.Advance(TimeSpan.FromMinutes(60));
            var rotated = await _host.With<ITextRoomMaintenance, int>(m => m.RotateDueTopicsAsync());
            Assert.Equal(1, rotated);

            var joinPrimary = await _host.With<ITextRoomService, TextRoomJoinResultDto>(svc =>
                svc.JoinAsync(primary.RoomId, target.Id, viewerIsStaff: false, TextRoomTestFixtures.NewConnectionId()));
            var historyOverflow = await _host.With<ITextRoomService, Response<List<TextRoomMessageDto>>>(svc =>
                svc.GetMessagesAsync(overflowId, target.Id, beforeId: null, limit: 20));
            var reportPrimary = await _host.With<ITextRoomReportService, Response<TextRoomReportResultDto>>(svc =>
                svc.ReportMessageAsync(
                    target.Id,
                    msg.Message!.Id,
                    new ReportTextRoomMessageDto { Category = ReportCategory.Other }));

            Assert.Equal(TextRoomJoinStatus.Kicked, joinPrimary.Status);
            Assert.Equal(HttpStatusCode.Forbidden, historyOverflow.StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, reportPrimary.StatusCode);
        }

        [Fact]
        public async Task SignalRBroadcaster_UserKicked_ContinuesRemovingConnectionsWhenSendOrOneRemovalThrows()
        {
            var roomId = Guid.NewGuid();
            var userId = Guid.NewGuid();
            var failingClient = new Mock<IClientProxy>();
            failingClient
                .Setup(c => c.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("SignalR user push failed"));

            var clients = new Mock<IHubClients>();
            clients.Setup(c => c.User(userId.ToString())).Returns(failingClient.Object);

            var removed = new List<string>();
            var groups = new Mock<IGroupManager>();
            groups
                .Setup(g => g.RemoveFromGroupAsync("conn-bad", TextRoomHub.RoomGroup(roomId), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("First group remove failed"));
            groups
                .Setup(g => g.RemoveFromGroupAsync("conn-ok", TextRoomHub.RoomGroup(roomId), It.IsAny<CancellationToken>()))
                .Returns(() =>
                {
                    removed.Add("conn-ok");
                    return Task.CompletedTask;
                });

            var hubContext = new Mock<IHubContext<TextRoomHub>>();
            hubContext.SetupGet(h => h.Clients).Returns(clients.Object);
            hubContext.SetupGet(h => h.Groups).Returns(groups.Object);

            var broadcaster = new SignalRTextRoomBroadcaster(hubContext.Object, NullLogger<SignalRTextRoomBroadcaster>.Instance);

            await broadcaster.UserKickedAsync(roomId, userId, "Removed", new[] { "conn-bad", "conn-ok" });

            Assert.Equal(new[] { "conn-ok" }, removed);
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

        private sealed class LookupSignalInterceptor : DbCommandInterceptor
        {
            private readonly int _expectedCount;
            private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _armed;
            private int _count;

            public LookupSignalInterceptor(int expectedCount) => _expectedCount = expectedCount;

            public Task Reached => _reached.Task;

            public void Arm() => Volatile.Write(ref _armed, 1);

            public override ValueTask<DbDataReader> ReaderExecutedAsync(
                DbCommand command,
                CommandExecutedEventData eventData,
                DbDataReader result,
                CancellationToken cancellationToken = default)
            {
                if (Volatile.Read(ref _armed) == 1
                    && command.CommandText.Contains("TextRooms", StringComparison.OrdinalIgnoreCase)
                    && Interlocked.Increment(ref _count) >= _expectedCount)
                {
                    _reached.TrySetResult();
                }

                return base.ReaderExecutedAsync(command, eventData, result, cancellationToken);
            }
        }

        private sealed class FirstHistoryQueryGateInterceptor : DbCommandInterceptor
        {
            private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _armOnce;

            public Task EnteredHistoryQuery => _entered.Task;

            public void ArmOnce() => Volatile.Write(ref _armOnce, 1);

            public void Release() => _release.TrySetResult();

            public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
                DbCommand command,
                CommandEventData eventData,
                InterceptionResult<DbDataReader> result,
                CancellationToken cancellationToken = default)
            {
                if (command.CommandText.Contains("TextRoomMessages", StringComparison.OrdinalIgnoreCase)
                    && Interlocked.Exchange(ref _armOnce, 0) == 1)
                {
                    _entered.TrySetResult();
                    await _release.Task.WaitAsync(cancellationToken);
                }

                return await base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
            }
        }

        private sealed class ActionLoggerProvider : ILoggerProvider
        {
            private readonly Action<LogLevel, string, Exception?> _onLog;

            public ActionLoggerProvider(Action<LogLevel, string, Exception?> onLog) => _onLog = onLog;

            public ILogger CreateLogger(string categoryName) => new ActionLogger(_onLog);

            public void Dispose() { }

            private sealed class ActionLogger : ILogger
            {
                private readonly Action<LogLevel, string, Exception?> _onLog;

                public ActionLogger(Action<LogLevel, string, Exception?> onLog) => _onLog = onLog;

                public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

                public bool IsEnabled(LogLevel logLevel) => true;

                public void Log<TState>(
                    LogLevel logLevel,
                    EventId eventId,
                    TState state,
                    Exception? exception,
                    Func<TState, Exception?, string> formatter) =>
                    _onLog(logLevel, formatter(state, exception), exception);
            }
        }
    }
}
