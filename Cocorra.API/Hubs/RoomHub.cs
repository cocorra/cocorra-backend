using Cocorra.BLL.Services.AuditLogs;
using Cocorra.BLL.Services.ChatService;
using Cocorra.BLL.Services.LiveKit;
using Cocorra.BLL.Services.RoomService;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Repository.RoomRepository;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Collections.Concurrent;
using System.Security.Claims;
using Cocorra.BLL.Services.EventTracking;
using Cocorra.DAL.Models;

namespace Cocorra.API.Hubs
{
    [Authorize]
    public class RoomHub : UserTrackingHub
    {
        private readonly IRoomRepository _roomRepo;
        private readonly IRoomService _roomService;
        private readonly IChatService _chatService;
        private readonly ILiveKitService _liveKitService;
        private readonly LiveKitSettings _liveKitSettings;
        private readonly IEventTracker _eventTracker;
        private readonly RoomLifecycleSettings _roomLifecycle;
        private readonly ILogger<RoomHub> _logger;
        private readonly IAuditLogService? _auditLog;
        private readonly IDirectMessageNotifier _dmNotifier;

        // Thread-safe mapping: ConnectionId → (UserId, RoomId)
        private static readonly ConcurrentDictionary<string, (Guid UserId, Guid RoomId)> _connections = new();

        public RoomHub(
            IRoomRepository roomRepo,
            IRoomService roomService,
            IChatService chatService,
            IDirectMessageNotifier dmNotifier,
            ILiveKitService liveKitService,
            IOptions<LiveKitSettings> liveKitSettings,
            IEventTracker eventTracker,
            IOptions<RoomLifecycleSettings> roomLifecycle,
            ILogger<RoomHub> logger,
            // Optional so direct test construction keeps compiling; SignalR's per-invocation scope injects it.
            IAuditLogService? auditLog = null)
        {
            _roomRepo = roomRepo;
            _roomService = roomService;
            _chatService = chatService;
            _liveKitService = liveKitService;
            _liveKitSettings = liveKitSettings.Value;
            _eventTracker = eventTracker;
            _roomLifecycle = roomLifecycle.Value;
            _logger = logger;
            _auditLog = auditLog;
            _dmNotifier = dmNotifier;
        }

        // ==========================================================================
        // TEMPORARY DIAGNOSTIC LOGGING — "[JOINROOM-TRACE]" / "[HUB-TRACE]".
        // Remove once the LiveKitToken delivery investigation is closed.
        // Adds no control flow: every catch below rethrows, so behaviour is
        // byte-for-byte identical to before instrumentation.
        // ==========================================================================
        private static string Now() => DateTime.UtcNow.ToString("O");

        public override async Task OnConnectedAsync()
        {
            _logger.LogInformation(
                "[HUB-TRACE] OnConnectedAsync ConnectionId={ConnectionId} IsAuthenticated={IsAuthenticated} " +
                "UserIdClaim={UserIdClaim} UserIdentifier={UserIdentifier} Transport={Transport} Ts={Ts}",
                Context.ConnectionId,
                Context.User?.Identity?.IsAuthenticated,
                Context.User?.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? "(none)",
                Context.UserIdentifier ?? "(none)",
                Context.Features.Get<Microsoft.AspNetCore.Http.Connections.Features.IHttpTransportFeature>()?.TransportType.ToString() ?? "(unknown)",
                Now());

            await base.OnConnectedAsync();
        }

        public override async Task OnDisconnectedAsync(Exception? exception)
        {
            _logger.LogInformation(exception,
                "[HUB-TRACE] OnDisconnectedAsync ConnectionId={ConnectionId} HadTrackedRoom={Tracked} " +
                "ExceptionType={ExceptionType} Ts={Ts}",
                Context.ConnectionId,
                _connections.ContainsKey(Context.ConnectionId),
                exception?.GetType().Name ?? "(none — clean close)",
                Now());

            if (_connections.TryRemove(Context.ConnectionId, out var mapping))
            {
                try
                {
                    _eventTracker.Track(EventTypes.RoomLeft, mapping.UserId, new { roomId = mapping.RoomId });
                    var room = await _roomRepo.GetByIdAsync(mapping.RoomId);

                    // The host dropping does NOT end the room. A socket drop is indistinguishable
                    // here from a lift, a tunnel or a Wi-Fi handoff, and ending on it was fatal:
                    // an Ended room refuses every rejoin, including the host's own. Instead the
                    // grace window starts and HostReconnectGraceService closes the room only if
                    // the host really is gone. A deliberate end still goes through EndRoom.
                    if (room != null && room.HostId == mapping.UserId && room.Status == RoomStatus.Live)
                    {
                        var graceStarted = await _roomService.MarkHostDisconnectedAsync(
                            mapping.RoomId, mapping.UserId);

                        // The host's own mic segment is closed and their row goes to Left, the
                        // same as any participant — JoinRoom re-activates it when they return.
                        await _roomService.LeaveRoomCleanupAsync(mapping.RoomId, mapping.UserId);

                        var roomIdStr = mapping.RoomId.ToString();
                        await Groups.RemoveFromGroupAsync(Context.ConnectionId, roomIdStr);

                        if (graceStarted)
                        {
                            // ReconnectDeadline lets the app show a countdown instead of a
                            // frozen room, and is absolute so a slow client cannot drift.
                            await Clients.Group(roomIdStr).SendAsync("HostDisconnected", new
                            {
                                RoomId = mapping.RoomId,
                                GraceSeconds = _roomLifecycle.HostReconnectGraceSeconds,
                                ReconnectDeadline = DateTime.UtcNow
                                    .AddSeconds(_roomLifecycle.HostReconnectGraceSeconds)
                            });
                        }

                        _logger.LogInformation(
                            "[HUB-TRACE] Host disconnected, room held open. RoomId={RoomId} HostId={HostId} " +
                            "GraceStarted={GraceStarted} GraceSeconds={GraceSeconds} Ts={Ts}",
                            mapping.RoomId, mapping.UserId, graceStarted,
                            _roomLifecycle.HostReconnectGraceSeconds, Now());
                    }
                    else
                    {
                        // Regular participant disconnect
                        await _roomService.LeaveRoomCleanupAsync(mapping.RoomId, mapping.UserId);

                        var roomIdString = mapping.RoomId.ToString();
                        await Groups.RemoveFromGroupAsync(Context.ConnectionId, roomIdString);
                        await Clients.Group(roomIdString).SendAsync("UserLeft", new
                        {
                            UserId = mapping.UserId
                        });
                    }
                }
                catch (Exception ex)
                {
                    // TEMPORARY DIAGNOSTIC LOGGING — still swallowed, exactly as before.
                    _logger.LogError(ex,
                        "[HUB-TRACE] OnDisconnectedAsync cleanup threw (swallowed). " +
                        "ConnectionId={ConnectionId} UserId={UserId} RoomId={RoomId} Ts={Ts}",
                        Context.ConnectionId, mapping.UserId, mapping.RoomId, Now());
                }
            }

            await base.OnDisconnectedAsync(exception);
        }

        private Guid GetUserId()
        {
            var userIdString = Context.User?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            if (string.IsNullOrEmpty(userIdString) || !Guid.TryParse(userIdString, out Guid userId))
                throw new HubException("Unauthorized user.");
            return userId;
        }

        private static Guid ParseGuidSafe(string value, string fieldName)
        {
            if (!Guid.TryParse(value, out Guid result))
                throw new HubException($"Invalid {fieldName}.");
            return result;
        }

        private static string ResolveDisplayName(ApplicationUser? user, string fallback = "User")
        {
            if (user == null) return fallback;
            var fullName = $"{user.FirstName} {user.LastName}".Trim();
            if (!string.IsNullOrWhiteSpace(fullName)) return fullName;
            if (!string.IsNullOrWhiteSpace(user.UserName)) return user.UserName.Trim();
            if (!string.IsNullOrWhiteSpace(user.Email)) return user.Email.Trim();
            return fallback;
        }

        private string? GetActorRoles()
        {
            var roles = Context.User?.FindAll(ClaimTypes.Role)
                .Select(c => c.Value)
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .ToArray();

            return roles is { Length: > 0 } ? string.Join(",", roles) : null;
        }

        private async Task RecordHostAuditAsync(AuditEntry entry)
        {
            if (_auditLog is null)
            {
                return;
            }

            try
            {
                await _auditLog.RecordAsync(entry with
                {
                    Category = AuditCategories.Room,
                    EntityType = AuditEntityTypes.Room,
                    ActorRole = GetActorRoles()
                });
            }
            catch (Exception ex)
            {
                // AuditLogService.RecordAsync catches its own failures; this outer guard ensures
                // audit can never disrupt a live room invocation.
                _logger.LogWarning(ex,
                    "Failed to record RoomHub audit {Action} for room {RoomId} by host {HostId}.",
                    entry.Action, entry.EntityId, entry.ActorUserId);
            }
        }

        /// <summary>
        /// AN-041 — records that a core-loop operation did not complete.
        ///
        /// Funnelled through one helper on purpose. Five call sites emitting an event inline
        /// would drift: someone would pass an exception message, someone else would invent a
        /// reason string, and the closed vocabulary that makes the event queryable would be
        /// gone within two changes. The only way to emit this event is to name a
        /// <see cref="TrackedOperations"/> value and an <see cref="OperationFailureReasons"/>
        /// value, both of which are constants.
        ///
        /// Behind <c>Analytics:EnableNewEventEmission</c>: this is low-frequency by nature (a
        /// refused join is rare next to a successful one), so it belongs in the AN-017
        /// increment rather than the high-frequency one.
        /// </summary>
        private void TrackOperationFailed(
            string operation,
            string reason,
            Guid userId,
            Guid roomId,
            object? extra = null)
        {
            if (!_eventTracker.NewEventEmissionEnabled)
            {
                return;
            }

            _eventTracker.Track(EventTypes.OperationFailed, userId, new
            {
                operation,
                reason,
                roomId,
                extra
            });
        }

        /// <summary>
        /// Removes all _connections entries that belong to a specific room.
        /// Called when a room ends to prevent stale OnDisconnectedAsync cleanup.
        /// </summary>
        private static void PurgeRoomConnections(Guid roomId)
        {
            var connectionIds = _connections
                .Where(kvp => kvp.Value.RoomId == roomId)
                .Select(kvp => kvp.Key)
                .ToList();

            foreach (var connId in connectionIds)
                _connections.TryRemove(connId, out _);
        }

        /// <summary>
        /// Returns all active SignalR connection IDs for a given user.
        /// Used by AdminController to force-disconnect banned users from active rooms.
        /// </summary>
        public static IReadOnlyList<string> GetConnectionsForUser(Guid userId)
        {
            return _connections
                .Where(kvp => kvp.Value.UserId == userId)
                .Select(kvp => kvp.Key)
                .ToList();
        }

        /// <summary>
        /// Removes a user's entries from the connection tracking dictionary.
        /// Called after force-aborting their connections on ban.
        /// </summary>
        public static void PurgeUserConnections(Guid userId)
        {
            var connectionIds = _connections
                .Where(kvp => kvp.Value.UserId == userId)
                .Select(kvp => kvp.Key)
                .ToList();

            foreach (var connId in connectionIds)
                _connections.TryRemove(connId, out _);
        }

        public async Task JoinRoom(string roomId)
        {
            // [JOINROOM-TRACE] #1 — entering JoinRoom
            _logger.LogInformation(
                "[JOINROOM-TRACE] #1 ENTER JoinRoom ConnectionId={ConnectionId} RawRoomId={RawRoomId} " +
                "IsAuthenticated={IsAuthenticated} UserIdClaim={UserIdClaim} Ts={Ts}",
                Context.ConnectionId, roomId,
                Context.User?.Identity?.IsAuthenticated,
                Context.User?.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? "(none)",
                Now());

            try
            {
            var userId = GetUserId();
            var roomGuid = ParseGuidSafe(roomId, "Room ID");

            var room = await _roomRepo.GetByIdAsync(roomGuid);
            if (room == null || room.Status != RoomStatus.Live)
            {
                // [JOINROOM-TRACE] EXIT-A — throws before any token is generated
                _logger.LogWarning(
                    "[JOINROOM-TRACE] EXIT-A ABORT: room not live. ConnectionId={ConnectionId} UserId={UserId} " +
                    "RoomId={RoomId} RoomFound={RoomFound} Status={Status} Ts={Ts}",
                    Context.ConnectionId, userId, roomGuid, room != null,
                    room?.Status.ToString() ?? "(null)", Now());

                // AN-041, site 1 of 5. Before the throw: the rejection is the fact.
                TrackOperationFailed(TrackedOperations.RoomJoin, OperationFailureReasons.RoomNotLive, userId, roomGuid);

                throw new HubException("Room is not live yet or has ended.");
            }

            var participant = await _roomRepo.GetParticipantAsync(roomGuid, userId);

            if (participant == null)
            {
                // [JOINROOM-TRACE] EXIT-B — throws before any token is generated
                _logger.LogWarning(
                    "[JOINROOM-TRACE] EXIT-B ABORT: no RoomParticipant row (client did not call POST /Room/{{id}}/Join first). " +
                    "ConnectionId={ConnectionId} UserId={UserId} RoomId={RoomId} Ts={Ts}",
                    Context.ConnectionId, userId, roomGuid, Now());

                // AN-041, site 2 of 5. The only reason in the set that indicates a client
                // sequencing bug rather than a product state — worth being able to count.
                TrackOperationFailed(TrackedOperations.RoomJoin, OperationFailureReasons.NotAParticipant, userId, roomGuid);

                throw new HubException("You are not a member of this room. Please join via the REST API first.");
            }
            if (participant.Status == ParticipantStatus.PendingApproval)
            {
                // [JOINROOM-TRACE] EXIT-C — throws before any token is generated
                _logger.LogWarning(
                    "[JOINROOM-TRACE] EXIT-C ABORT: participant PendingApproval. ConnectionId={ConnectionId} " +
                    "UserId={UserId} RoomId={RoomId} Ts={Ts}",
                    Context.ConnectionId, userId, roomGuid, Now());

                // AN-041, site 3 of 5. Nothing errored — the operation simply did not complete,
                // which is the distinction the event name has to carry.
                TrackOperationFailed(TrackedOperations.RoomJoin, OperationFailureReasons.PendingHostApproval, userId, roomGuid);

                throw new HubException("Your request is still pending approval from the host.");
            }
            if (participant.Status == ParticipantStatus.Kicked || participant.Status == ParticipantStatus.Rejected)
            {
                // [JOINROOM-TRACE] EXIT-D — throws before any token is generated
                _logger.LogWarning(
                    "[JOINROOM-TRACE] EXIT-D ABORT: participant {Status}. ConnectionId={ConnectionId} " +
                    "UserId={UserId} RoomId={RoomId} Ts={Ts}",
                    participant.Status, Context.ConnectionId, userId, roomGuid, Now());

                // AN-041, site 4 of 5. An enforcement outcome, and a funnel drop.
                TrackOperationFailed(TrackedOperations.RoomJoin, OperationFailureReasons.BlockedFromRoom, userId, roomGuid);

                throw new HubException("You are not allowed to join this room.");
            }

            _logger.LogInformation(
                "[JOINROOM-TRACE] #2 PRECHECKS PASSED ConnectionId={ConnectionId} UserId={UserId} RoomId={RoomId} " +
                "ParticipantStatus={Status} IsOnStage={IsOnStage} IsHost={IsHost} Ts={Ts}",
                Context.ConnectionId, userId, roomGuid, participant.Status, participant.IsOnStage,
                room.HostId == userId, Now());

            // AN-019: captured BEFORE the re-activation branch below overwrites Status and
            // JoinedAt. Once that runs, there is no way to tell a rejoin from a first join.
            var isRejoin = participant.Status == ParticipantStatus.Left;

            // Re-activate users who had previously left (e.g., disconnect/reconnect)
            if (participant.Status == ParticipantStatus.Left)
            {
                var isHostRejoin = room.HostId == userId;
                participant.Status = ParticipantStatus.Active;
                // AN-031: JoinedAt is NOT overwritten here any more. It is the first entry, and
                // overwriting it destroyed the only record of when this person actually arrived.
                participant.LastJoinedAt = DateTime.UtcNow;
                participant.RejoinCount++;
                participant.LeftAt = null;
                participant.IsOnStage = isHostRejoin;
                participant.IsMuted = !isHostRejoin;
                participant.IsHandRaised = false;
                await _roomRepo.UpdateParticipantAsync(participant);
                await _roomRepo.SaveChangesAsync();
            }

            // The host is back inside the grace window — cancel the countdown before anything
            // else, so a slow tail of this method cannot race the sweep into ending the room.
            if (room.HostId == userId)
            {
                var graceCancelled = await _roomService.ClearHostDisconnectedAsync(roomGuid, userId);

                // A room goes live with the countdown running, so cancelling it is a comeback
                // only for a host who was inside before.
                if (graceCancelled && isRejoin)
                {
                    await Clients.Group(roomId).SendAsync("HostReconnected", new
                    {
                        RoomId = roomGuid
                    });

                    _logger.LogInformation(
                        "[HUB-TRACE] Host reconnected within grace window, room continues. " +
                        "RoomId={RoomId} HostId={HostId} Ts={Ts}",
                        roomGuid, userId, Now());
                }
            }

            // If this user already has an old connection tracked, remove it first
            var existingConnId = _connections
                .FirstOrDefault(kvp => kvp.Value.UserId == userId && kvp.Value.RoomId == roomGuid).Key;
            if (existingConnId != null && existingConnId != Context.ConnectionId)
            {
                _connections.TryRemove(existingConnId, out _);
                await Groups.RemoveFromGroupAsync(existingConnId, roomId);
            }

            // Track connection for disconnect cleanup
            _connections[Context.ConnectionId] = (userId, roomGuid);

            await Groups.AddToGroupAsync(Context.ConnectionId, roomId);

            // AN-019: isHost and isRejoin are free at this point — room is already loaded and
            // the branch above already tested for Left. Host exclusion by property means a
            // consumer no longer has to join back to Rooms to filter the host out.
            // SchemaVersion 2 marks the richer payload so a reader can tell which shape it has.
            _eventTracker.Track(
                EventTypes.RoomJoined,
                userId,
                new
                {
                    roomId = roomGuid,
                    isHost = room.HostId == userId,
                    isRejoin,
                    entrySource = "direct"
                },
                schemaVersion: 2);

            var isHost = room.HostId == userId;
            var isOnStage = isHost || participant.IsOnStage;
            var displayName = ResolveDisplayName(participant.User, fallback: isHost ? "Host" : "User");

            await Clients.Group(roomId).SendAsync("UserJoined", new
            {
                UserId = userId,
                Name = displayName,
                IsOnStage = isOnStage,
                IsHost = isHost
            });

            // Send LiveKit token to the joining user so they can connect to the media server
            var canPublish = isHost || participant.IsOnStage;

            // [JOINROOM-TRACE] #3 — before generating the LiveKit token
            _logger.LogInformation(
                "[JOINROOM-TRACE] #3 BEFORE GenerateToken ConnectionId={ConnectionId} UserId={UserId} " +
                "RoomId={RoomId} ParticipantName={ParticipantName} CanPublish={CanPublish} Ts={Ts}",
                Context.ConnectionId, userId, roomGuid, displayName, canPublish, Now());

            var liveKitToken = _liveKitService.GenerateToken(roomGuid, userId, displayName, canPublish);

            // [JOINROOM-TRACE] #4 — after generating the LiveKit token
            _logger.LogInformation(
                "[JOINROOM-TRACE] #4 AFTER GenerateToken ConnectionId={ConnectionId} UserId={UserId} " +
                "RoomId={RoomId} TokenLength={TokenLength} ServerUrl={ServerUrl} Ts={Ts}",
                Context.ConnectionId, userId, roomGuid, liveKitToken?.Length ?? -1,
                _liveKitSettings.ServerUrl, Now());

            // [JOINROOM-TRACE] #5 — immediately before SendAsync
            _logger.LogInformation(
                "[JOINROOM-TRACE] #5 BEFORE SendAsync(\"LiveKitToken\") ConnectionId={ConnectionId} UserId={UserId} " +
                "RoomId={RoomId} TokenLength={TokenLength} ServerUrl={ServerUrl} " +
                "ConnectionAborted={Aborted} Ts={Ts}",
                Context.ConnectionId, userId, roomGuid, liveKitToken?.Length ?? -1,
                _liveKitSettings.ServerUrl, Context.ConnectionAborted.IsCancellationRequested, Now());

            try
            {
                await Clients.Caller.SendAsync("LiveKitToken", new
                {
                    Token = liveKitToken,
                    ServerUrl = _liveKitSettings.ServerUrl,
                    IceServers = _liveKitSettings.IceServers
                });
            }
            catch (Exception sendEx)
            {
                // [JOINROOM-TRACE] #6-FAIL — SendAsync threw. Rethrown; behaviour unchanged.
                _logger.LogError(sendEx,
                    "[JOINROOM-TRACE] #6-FAIL SendAsync(\"LiveKitToken\") THREW {ExceptionType}. " +
                    "ConnectionId={ConnectionId} UserId={UserId} RoomId={RoomId} " +
                    "ConnectionAborted={Aborted} Ts={Ts}",
                    sendEx.GetType().Name, Context.ConnectionId, userId, roomGuid,
                    Context.ConnectionAborted.IsCancellationRequested, Now());
                throw;
            }

            // [JOINROOM-TRACE] #6 — SendAsync completed. NOTE: this proves the frame was handed to
            // the transport, NOT that the client processed it. Compare against the Flutter log.
            _logger.LogInformation(
                "[JOINROOM-TRACE] #6 AFTER SendAsync(\"LiveKitToken\") COMPLETED OK. " +
                "ConnectionId={ConnectionId} UserId={UserId} RoomId={RoomId} TokenLength={TokenLength} " +
                "ServerUrl={ServerUrl} ConnectionAborted={Aborted} Ts={Ts}",
                Context.ConnectionId, userId, roomGuid, liveKitToken?.Length ?? -1,
                _liveKitSettings.ServerUrl, Context.ConnectionAborted.IsCancellationRequested, Now());

            // [JOINROOM-TRACE] #7 — normal end of JoinRoom
            _logger.LogInformation(
                "[JOINROOM-TRACE] #7 EXIT-OK JoinRoom ConnectionId={ConnectionId} UserId={UserId} " +
                "RoomId={RoomId} Ts={Ts}",
                Context.ConnectionId, userId, roomGuid, Now());
            }
            catch (HubException hubEx)
            {
                // Expected client-facing aborts (EXIT-A..D and GetUserId/ParseGuidSafe). Rethrown unchanged.
                _logger.LogWarning(
                    "[JOINROOM-TRACE] EXIT-HUBEX JoinRoom threw HubException: {Message} " +
                    "ConnectionId={ConnectionId} RawRoomId={RawRoomId} Ts={Ts}",
                    hubEx.Message, Context.ConnectionId, roomId, Now());
                throw;
            }
            catch (Exception ex)
            {
                // Unexpected failure anywhere in JoinRoom. Rethrown unchanged — SignalR will send the
                // client a generic invocation error (EnableDetailedErrors is not set, Program.cs:122-128).
                _logger.LogError(ex,
                    "[JOINROOM-TRACE] EXIT-EX JoinRoom threw {ExceptionType} before completing. " +
                    "ConnectionId={ConnectionId} RawRoomId={RawRoomId} Ts={Ts}",
                    ex.GetType().Name, Context.ConnectionId, roomId, Now());
                throw;
            }
        }

        public async Task LeaveRoom(string roomId)
        {
            var userId = GetUserId();
            var roomGuid = ParseGuidSafe(roomId, "Room ID");

            await _roomService.LeaveRoomCleanupAsync(roomGuid, userId);

            _eventTracker.Track(EventTypes.RoomLeft, userId, new { roomId = roomGuid });

            _connections.TryRemove(Context.ConnectionId, out _);

            await Groups.RemoveFromGroupAsync(Context.ConnectionId, roomId);
            await Clients.Group(roomId).SendAsync("UserLeft", new
            {
                UserId = userId
            });
        }

        public async Task RaiseHand(string roomId)
        {
            var userId = GetUserId();
            var roomGuid = ParseGuidSafe(roomId, "Room ID");

            var participant = await _roomRepo.GetParticipantAsync(roomGuid, userId);
            if (participant?.Status != ParticipantStatus.Active) throw new HubException("You are not a member of this room.");

            if (participant.IsOnStage) return;

            var wasAlreadyRaised = participant.IsHandRaised;

            participant.IsHandRaised = true;
            await _roomRepo.UpdateParticipantAsync(participant);
            await _roomRepo.SaveChangesAsync();

            // AN-018 / E-01. Emitted on every call, including a repeat raise, because the
            // request is the signal: raise -> lower -> raise is two distinct asks for the stage,
            // and collapsing them would understate demand.
            if (_eventTracker.HighFrequencyEventsEnabled)
            {
                _eventTracker.Track(EventTypes.HandRaised, userId, new
                {
                    roomId = roomGuid,
                    wasAlreadyRaised
                });
            }

            await Clients.Group(roomId).SendAsync("HandRaised", new
            {
                UserId = userId,
                Name = ResolveDisplayName(participant.User)
            });
        }

        public async Task LowerHand(string roomId)
        {
            var userId = GetUserId();
            var roomGuid = ParseGuidSafe(roomId, "Room ID");

            var participant = await _roomRepo.GetParticipantAsync(roomGuid, userId);
            if (participant?.Status != ParticipantStatus.Active) throw new HubException("You are not a member of this room.");

            var wasRaised = participant.IsHandRaised;

            participant.IsHandRaised = false;
            await _roomRepo.UpdateParticipantAsync(participant);
            await _roomRepo.SaveChangesAsync();

            // AN-018 / E-02. wasApproved is false here by construction: this path is the user
            // lowering their own hand, i.e. giving up waiting. The approval path clears the same
            // flag in ApproveToStage and is reported there with wasApproved = true. Same state
            // change, opposite meaning — conflating them would make abandonment invisible.
            if (_eventTracker.HighFrequencyEventsEnabled && wasRaised)
            {
                _eventTracker.Track(EventTypes.HandLowered, userId, new
                {
                    roomId = roomGuid,
                    wasApproved = false,
                    reason = "self_lowered"
                });
            }

            await Clients.Group(roomId).SendAsync("HandLowered", new
            {
                UserId = userId,
                Name = ResolveDisplayName(participant.User)
            });
        }

        public async Task ApproveToStage(string roomId, string targetUserId)
        {
            var hostId = GetUserId();
            var roomGuid = ParseGuidSafe(roomId, "Room ID");
            var targetGuid = ParseGuidSafe(targetUserId, "Target User ID");

            var room = await _roomRepo.GetByIdAsync(roomGuid);
            if (room == null || room.HostId != hostId)
                throw new HubException("Only the host can approve speakers to the stage.");

            var stageSpeakers = await _roomRepo.GetStageSpeakersAsync(roomGuid);
            if (stageSpeakers.Count >= room.StageCapacity)
            {
                // AN-041, site 5 of 5 — the highest-value one. M-400 shows hands raised that
                // never became promotions; this is what separates "the host ignored them" from
                // "the host could not act", and those have different fixes (host tooling versus
                // raising StageCapacity). Tracked against the PARTICIPANT who did not get the
                // stage, matching stage_promoted's convention rather than room_join_approved's.
                TrackOperationFailed(
                    TrackedOperations.StagePromotion,
                    OperationFailureReasons.StageAtCapacity,
                    targetGuid,
                    roomGuid,
                    new { stageCapacity = room.StageCapacity, stageOccupancy = stageSpeakers.Count });

                throw new HubException("Stage is full. Someone must leave the stage first.");
            }

            var participant = await _roomRepo.GetParticipantAsync(roomGuid, targetGuid);
            if (participant?.Status != ParticipantStatus.Active) throw new HubException("User not found in room.");

            var handWasRaised = participant.IsHandRaised;

            participant.IsOnStage = true;
            participant.IsHandRaised = false;
            participant.IsMuted = true; // Start muted on stage, user unmutes when ready

            await _roomRepo.UpdateParticipantAsync(participant);
            await _roomRepo.SaveChangesAsync();

            try { await _liveKitService.UpdateStagePermissionAsync(roomGuid, targetGuid, canPublish: true); } catch { }

            // AN-017 / E-03. Tracked against the PROMOTED PARTICIPANT, not the host: the stage
            // funnel measures what happened to the listener. room_join_approved uses the
            // opposite convention, and copying it here would silently break M-400.
            if (_eventTracker.NewEventEmissionEnabled)
            {
                _eventTracker.Track(EventTypes.StagePromoted, targetGuid, new
                {
                    roomId = roomGuid,
                    promotedByHostId = hostId,
                    stageOccupancyAfter = stageSpeakers.Count + 1,
                    viaHandRaise = handWasRaised
                });
            }

            // AN-018 / E-02, approval path. The hand went down because the ask succeeded, which
            // is the opposite outcome from the self-lowered path even though the state change is
            // identical. Without wasApproved, abandonment and success are indistinguishable.
            if (_eventTracker.HighFrequencyEventsEnabled && handWasRaised)
            {
                _eventTracker.Track(EventTypes.HandLowered, targetGuid, new
                {
                    roomId = roomGuid,
                    wasApproved = true,
                    reason = "approved_to_stage"
                });
            }

            await Clients.Group(roomId).SendAsync("StageUpdated", new
            {
                UserId = targetGuid,
                IsOnStage = true,
                Name = ResolveDisplayName(participant.User)
            });

            await RecordHostAuditAsync(new AuditEntry(
                AuditActions.RoomStageApproved,
                hostId,
                targetGuid,
                ResolveDisplayName(participant.User),
                new { title = room.RoomTitle, viaHandRaise = handWasRaised })
            {
                EntityId = roomGuid.ToString()
            });
        }

        public async Task MoveToAudience(string roomId, string targetUserId)
        {
            var hostId = GetUserId();
            var roomGuid = ParseGuidSafe(roomId, "Room ID");
            var targetGuid = ParseGuidSafe(targetUserId, "Target User ID");

            var room = await _roomRepo.GetByIdAsync(roomGuid);
            if (room == null || room.HostId != hostId)
                throw new HubException("Only the host can demote speakers.");

            var participant = await _roomRepo.GetParticipantAsync(roomGuid, targetGuid);
            if (participant == null) return;

            double? demotionSegmentSeconds = null;
            if (!participant.IsMuted && participant.LastUnmutedAt.HasValue)
            {
                var spokenSeconds = (DateTime.UtcNow - participant.LastUnmutedAt.Value).TotalSeconds;
                participant.TotalSpokenSeconds += spokenSeconds;
                participant.LastUnmutedAt = null;
                demotionSegmentSeconds = spokenSeconds;
            }

            await _roomRepo.ResetParticipantStageStateAsync(participant);
            await _roomRepo.SaveChangesAsync();

            try { await _liveKitService.UpdateStagePermissionAsync(roomGuid, targetGuid, canPublish: false); } catch { }

            // AN-018 / E-05, close site 1 of 5: the mic closed because the host demoted them.
            if (_eventTracker.HighFrequencyEventsEnabled && demotionSegmentSeconds.HasValue)
            {
                _eventTracker.Track(EventTypes.MicDeactivated, targetGuid, new
                {
                    roomId = roomGuid,
                    segmentSeconds = Math.Round(demotionSegmentSeconds.Value, 2),
                    reason = "demoted_by_host",
                    wasInitialHostMic = false
                });
            }

            // AN-017 / E-04. Tracked against the demoted participant, matching stage_promoted.
            if (_eventTracker.NewEventEmissionEnabled)
            {
                _eventTracker.Track(EventTypes.StageDemoted, targetGuid, new
                {
                    roomId = roomGuid,
                    demotedByHostId = hostId,
                    reason = "host_action"
                });
            }

            await Clients.Group(roomId).SendAsync("StageUpdated", new
            {
                UserId = targetGuid,
                IsOnStage = false,
                Name = ResolveDisplayName(participant.User)
            });

            await Clients.Group(roomId).SendAsync("MicStatusChanged", new
            {
                UserId = targetGuid,
                IsMuted = true,
                Name = ResolveDisplayName(participant.User)
            });

            await RecordHostAuditAsync(new AuditEntry(
                AuditActions.RoomMovedToAudience,
                hostId,
                targetGuid,
                ResolveDisplayName(participant.User),
                new { title = room.RoomTitle })
            {
                EntityId = roomGuid.ToString()
            });
        }

        private async Task TryMuteMicrophoneBestEffortAsync(Guid roomId, Guid userId, string context)
        {
            try
            {
                await _liveKitService.MuteParticipantMicrophoneAsync(roomId, userId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Failed to mute exhausted speaker {UserId} in room {RoomId} on LiveKit during {Context}.",
                    userId, roomId, context);
            }
        }

        public async Task ToggleMic(string roomId, bool muteStatus)
        {
            var userId = GetUserId();
            var roomGuid = ParseGuidSafe(roomId, "Room ID");

            var room = await _roomRepo.GetByIdAsync(roomGuid);
            if (room == null) return;

            var participant = await _roomRepo.GetParticipantAsync(roomGuid, userId);
            if (participant == null || !participant.IsOnStage) return;

            if (!muteStatus && (room.Status != RoomStatus.Live || participant.Status != ParticipantStatus.Active))
                return;

            var now = DateTime.UtcNow;
            var timeState = Services.SpeakingTimeCalculator.Evaluate(
                new Services.SpeakingTimeUsage(
                    room.DefaultSpeakerDurationMinutes,
                    participant.ExtraMinutesGranted,
                    participant.TotalSpokenSeconds,
                    participant.IsMuted ? null : participant.LastUnmutedAt),
                now);
            var remainingSeconds = timeState.RemainingSeconds;

            if (!muteStatus)
            {
                if (timeState.IsExhausted && userId != room.HostId)
                {
                    await RefuseExhaustedUnmuteAsync(roomId, participant, timeState);
                    return;
                }

                if (participant.IsMuted)
                    await UnmuteSpeakerAsync(roomId, participant, timeState, now);
                else
                    await BroadcastCurrentUnmutedStateAsync(roomId, participant);
                return;
            }

            if (participant.IsMuted == false && participant.LastUnmutedAt.HasValue)
            {
                var spokenSeconds = timeState.RunningSegmentSeconds;
                var muted = await _roomRepo.TrySelfMuteSpeakerTurnAsync(
                    new MuteSpeakerTurnRequest(roomGuid, userId, participant.LastUnmutedAt.Value, spokenSeconds));
                if (!muted)
                    return;

                // AN-018 / E-05, close site 2 of 5: the speaker muted themselves. This is the
                // only close site that mirrors mic_activated one-for-one; the other four end
                // a segment because somebody else acted.
                if (_eventTracker.HighFrequencyEventsEnabled)
                {
                    _eventTracker.Track(EventTypes.MicDeactivated, userId, new
                    {
                        roomId = roomGuid,
                        segmentSeconds = Math.Round(spokenSeconds, 2),
                        reason = "self_muted",
                        // True only for the host's auto-opened mic, which is never preceded
                        // by a mic_activated event: the room opens with it already unmuted.
                        wasInitialHostMic = userId == room.HostId
                    });
                }

                await Clients.Group(roomId).SendAsync("MicStatusChanged", new
                {
                    UserId = userId,
                    IsMuted = true,
                    Name = ResolveDisplayName(participant.User),
                    RemainingSeconds = Math.Max(0, Math.Round(remainingSeconds))
                });
                return;
            }

            participant.IsMuted = true;

            await _roomRepo.UpdateParticipantAsync(participant);
            await _roomRepo.SaveChangesAsync();

            await Clients.Group(roomId).SendAsync("MicStatusChanged", new
            {
                UserId = userId,
                IsMuted = true,
                Name = ResolveDisplayName(participant.User),
                RemainingSeconds = Math.Max(0, Math.Round(remainingSeconds))
            });
        }

        private async Task RefuseExhaustedUnmuteAsync(
            string roomId,
            RoomParticipant participant,
            Services.SpeakingTimeSnapshot timeState)
        {
            var userId = participant.UserId;
            var roomGuid = participant.RoomId;

            if (!participant.IsMuted && participant.LastUnmutedAt.HasValue)
            {
                var ended = await _roomRepo.TryEndExhaustedSpeakerTurnAsync(
                    new EndSpeakerTurnRequest(
                        roomGuid,
                        userId,
                        participant.LastUnmutedAt.Value,
                        participant.ExtraMinutesGranted,
                        timeState.RunningSegmentSeconds));

                if (ended)
                {
                    Services.ExhaustedSpeakerTurnPayload.TrackMicDeactivated(
                        _eventTracker, roomGuid, userId, timeState.RunningSegmentSeconds);
                    await Clients.Group(roomId).SendAsync(
                        "MicStatusChanged",
                        Services.ExhaustedSpeakerTurnPayload.MicStatusChanged(
                            userId, ResolveDisplayName(participant.User)));
                }
            }

            // AN-017 / E-06. Emitted BEFORE the throw: the rejection IS the fact being
            // recorded, so emitting after the domain write (the usual rule) would mean it
            // never fires at all. This is the one event in the increment where that applies.
            if (_eventTracker.NewEventEmissionEnabled)
            {
                _eventTracker.Track(EventTypes.SpeakerTimeExhausted, userId, new
                {
                    roomId = roomGuid,
                    allowedSeconds = timeState.AllowedSeconds,
                    spokenSeconds = Math.Round(timeState.EffectiveSpokenSeconds),
                    extraMinutesGranted = participant.ExtraMinutesGranted
                });
            }

            // Released mobile clients enable the LiveKit mic before calling ToggleMic, so a
            // refusal here would otherwise leave their audio track unmuted on the media server.
            await TryMuteMicrophoneBestEffortAsync(roomGuid, userId, "ToggleMic refusal");

            throw new HubException("Your time is up! The host needs to grant you more time.");
        }

        private async Task UnmuteSpeakerAsync(
            string roomId,
            RoomParticipant participant,
            Services.SpeakingTimeSnapshot timeState,
            DateTime now)
        {
            var unmuted = await _roomRepo.TryUnmuteSpeakerTurnAsync(
                new UnmuteSpeakerTurnRequest(
                    participant.RoomId,
                    participant.UserId,
                    participant.ExtraMinutesGranted,
                    participant.TotalSpokenSeconds,
                    now));
            if (!unmuted)
                return;

            _eventTracker.Track(EventTypes.MicActivated, participant.UserId, new { roomId = participant.RoomId });

            await Clients.Group(roomId).SendAsync("MicStatusChanged", new
            {
                UserId = participant.UserId,
                IsMuted = false,
                Name = ResolveDisplayName(participant.User),
                RemainingSeconds = Math.Max(0, Math.Round(timeState.RemainingSeconds))
            });
        }

        private async Task BroadcastCurrentUnmutedStateAsync(string roomId, RoomParticipant participant)
        {
            var fresh = await _roomRepo.GetFreshSpeakerTurnStateAsync(participant.RoomId, participant.UserId);
            if (fresh is null
                || fresh.RoomStatus != RoomStatus.Live
                || fresh.ParticipantStatus != ParticipantStatus.Active
                || !fresh.IsOnStage
                || fresh.IsMuted)
            {
                return;
            }

            var freshTimeState = Services.SpeakingTimeCalculator.Evaluate(
                new Services.SpeakingTimeUsage(
                    fresh.DefaultSpeakerDurationMinutes,
                    fresh.ExtraMinutesGranted,
                    fresh.TotalSpokenSeconds,
                    fresh.LastUnmutedAt),
                DateTime.UtcNow);

            await Clients.Group(roomId).SendAsync("MicStatusChanged", new
            {
                UserId = participant.UserId,
                IsMuted = false,
                Name = ResolveDisplayName(participant.User),
                RemainingSeconds = Math.Max(0, Math.Round(freshTimeState.RemainingSeconds))
            });
        }

        public async Task GrantExtraTime(string roomId, string targetUserId, int minutes)
        {
            var hostId = GetUserId();
            var roomGuid = ParseGuidSafe(roomId, "Room ID");
            var targetGuid = ParseGuidSafe(targetUserId, "Target User ID");

            var room = await _roomRepo.GetByIdAsync(roomGuid);
            if (room == null || room.HostId != hostId)
                throw new HubException("Only the host can grant extra time.");

            if (minutes < 1 || minutes > 30)
                throw new HubException("Extra time must be between 1 and 30 minutes.");

            var participant = await _roomRepo.GetParticipantAsync(roomGuid, targetGuid);
            if (participant == null || participant.Status != ParticipantStatus.Active || !participant.IsOnStage)
                return;

            var displayName = ResolveDisplayName(participant.User);
            var storedTotalExtraMinutes = await GrantExtraTimeWithRetryAsync(room, participant, minutes);
            if (!storedTotalExtraMinutes.HasValue)
                return;

            // AN-017 / E-09. Emitted after the write succeeds. A host granting extra time is a
            // signal the default speaker duration is too short — currently invisible.
            if (_eventTracker.NewEventEmissionEnabled)
            {
                _eventTracker.Track(EventTypes.SpeakerTimeExtended, targetGuid, new
                {
                    roomId = roomGuid,
                    grantedByHostId = hostId,
                    addedMinutes = minutes,
                    totalExtraMinutes = storedTotalExtraMinutes.Value
                });
            }

            await Clients.Group(roomId).SendAsync("ExtraTimeGranted", new
            {
                UserId = targetGuid,
                AddedMinutes = minutes,
                Name = displayName
            });

            await RecordHostAuditAsync(new AuditEntry(
                AuditActions.RoomExtraTimeGranted,
                hostId,
                targetGuid,
                displayName,
                new { title = room.RoomTitle, addedMinutes = minutes, totalExtraMinutes = storedTotalExtraMinutes.Value })
            {
                EntityId = roomGuid.ToString()
            });
        }

        private async Task<int?> GrantExtraTimeWithRetryAsync(Room room, RoomParticipant initialParticipant, int minutes)
        {
            const int maxAttempts = 3;
            var targetGuid = initialParticipant.UserId;
            var isMuted = initialParticipant.IsMuted;
            var extraMinutesGranted = initialParticipant.ExtraMinutesGranted;
            var totalSpokenSeconds = initialParticipant.TotalSpokenSeconds;

            for (var attempt = 0; attempt < maxAttempts; attempt++)
            {
                if (attempt > 0)
                {
                    var fresh = await _roomRepo.GetFreshSpeakerTurnStateAsync(room.Id, targetGuid);
                    if (fresh is null || fresh.ParticipantStatus != ParticipantStatus.Active || !fresh.IsOnStage)
                        return null;

                    isMuted = fresh.IsMuted;
                    extraMinutesGranted = fresh.ExtraMinutesGranted;
                    totalSpokenSeconds = fresh.TotalSpokenSeconds;
                }

                if (targetGuid != room.HostId && isMuted)
                    await SilenceExhaustedSpeakerBeforeGrantAsync(room, targetGuid, extraMinutesGranted, totalSpokenSeconds);

                var storedTotal = await _roomRepo.TryGrantExtraTimeAsync(
                    new GrantExtraTimeRequest(room.Id, targetGuid, minutes, isMuted));
                if (storedTotal.HasValue)
                    return storedTotal.Value;
            }

            throw new HubException("Could not grant extra time because the speaker state kept changing. Please try again.");
        }

        private async Task SilenceExhaustedSpeakerBeforeGrantAsync(
            Room room,
            Guid targetUserId,
            int extraMinutesGranted,
            double totalSpokenSeconds)
        {
            var budgetBeforeGrant = Services.SpeakingTimeCalculator.Evaluate(
                new Services.SpeakingTimeUsage(
                    room.DefaultSpeakerDurationMinutes,
                    extraMinutesGranted,
                    totalSpokenSeconds,
                    ActiveUnmutedSinceUtc: null),
                DateTime.UtcNow);

            // Once extra time is saved the stateless mute sweep stops selecting this speaker,
            // so clear any earlier missed media-server mute before lifting the limit.
            if (budgetBeforeGrant.IsExhausted)
                await TryMuteMicrophoneBestEffortAsync(room.Id, targetUserId, "GrantExtraTime");
        }

        public async Task KickUser(string roomId, string targetUserId)
        {
            var hostId = GetUserId();
            var roomGuid = ParseGuidSafe(roomId, "Room ID");
            var targetGuid = ParseGuidSafe(targetUserId, "Target User ID");

            if (hostId == targetGuid)
                throw new HubException("The host cannot kick themselves.");

            var room = await _roomRepo.GetByIdAsync(roomGuid);
            if (room == null || room.HostId != hostId)
                throw new HubException("Only the host can kick users.");

            var participant = await _roomRepo.GetParticipantAsync(roomGuid, targetGuid);
            if (participant == null) return;

            var wasOnStage = participant.IsOnStage;

            // Finalize spoken time if they were unmuted on stage
            double? kickSegmentSeconds = null;
            if (!participant.IsMuted && participant.LastUnmutedAt.HasValue)
            {
                var spokenSeconds = (DateTime.UtcNow - participant.LastUnmutedAt.Value).TotalSeconds;
                participant.TotalSpokenSeconds += spokenSeconds;
                participant.LastUnmutedAt = null;
                kickSegmentSeconds = spokenSeconds;
            }

            // AN-018 / E-05, close site 3 of 5: the mic closed because the host removed them.
            if (_eventTracker.HighFrequencyEventsEnabled && kickSegmentSeconds.HasValue)
            {
                _eventTracker.Track(EventTypes.MicDeactivated, targetGuid, new
                {
                    roomId = roomGuid,
                    segmentSeconds = Math.Round(kickSegmentSeconds.Value, 2),
                    reason = "kicked",
                    wasInitialHostMic = false
                });
            }

            participant.Status = ParticipantStatus.Kicked;
            participant.LeftAt = DateTime.UtcNow; // AN-031: a kick is an exit too

            await _roomRepo.ResetParticipantStageStateAsync(participant);
            await _roomRepo.SaveChangesAsync();

            // Remove kicked user's connection from the group and purge tracking
            var kickedConnId = _connections
                .FirstOrDefault(kvp => kvp.Value.UserId == targetGuid && kvp.Value.RoomId == roomGuid).Key;
            if (kickedConnId != null)
            {
                _connections.TryRemove(kickedConnId, out _);
                await Groups.RemoveFromGroupAsync(kickedConnId, roomId);
            }

            // AN-017 / E-08. A moderation outcome with no other durable record: without this
            // event a kick leaves only a ParticipantStatus flag with no timestamp or actor.
            if (_eventTracker.NewEventEmissionEnabled)
            {
                _eventTracker.Track(EventTypes.ParticipantKicked, targetGuid, new
                {
                    roomId = roomGuid,
                    kickedByHostId = hostId,
                    wasOnStage
                });
            }

            // Disconnect them from the media server too. Marking the row Kicked and telling
            // the group only stops them going through our hub again — it does nothing to the
            // audio connection they already hold, so without this a kicked user keeps
            // listening to the room they were just removed from.
            try
            {
                await _liveKitService.RemoveParticipantAsync(roomGuid, targetGuid);
            }
            catch (Exception ex)
            {
                // The kick itself is committed; surfacing this would tell the host it failed.
                _logger.LogError(ex,
                    "Kicked user {TargetUserId} from room {RoomId} but could not disconnect them " +
                    "from LiveKit. They may still be receiving audio.", targetGuid, roomGuid);
            }

            await Clients.Group(roomId).SendAsync("UserKicked", new
            {
                UserId = targetGuid,
                Name = ResolveDisplayName(participant.User)
            });

            await RecordHostAuditAsync(new AuditEntry(
                AuditActions.RoomUserKicked,
                hostId,
                targetGuid,
                ResolveDisplayName(participant.User),
                new { title = room.RoomTitle })
            {
                EntityId = roomGuid.ToString()
            });
        }

        public async Task EndRoom(string roomId)
        {
            var hostId = GetUserId();
            var roomGuid = ParseGuidSafe(roomId, "Room ID");

            var result = await _roomService.EndRoomAsync(roomGuid, hostId);

            if (!result.Succeeded)
                throw new HubException(result.Message);

            await Clients.Group(roomId).SendAsync("RoomEnded", new
            {
                RoomId = roomGuid,
                Message = "The host has ended this room."
            });

            // Purge all stale connection mappings for this room
            PurgeRoomConnections(roomGuid);
        }

        // ============================================================
        // Room Chat: Group (Ephemeral) & Private (Persistent)
        // ============================================================

        /// <summary>
        /// Sends an ephemeral group message to all participants in the room.
        /// NOT persisted to the database. Does NOT check UserBlock — all room
        /// members see group messages regardless of block status.
        /// </summary>
        public async Task SendRoomGroupMessage(string roomId, string content)
        {
            try
            {
                var userId = GetUserId();
                var roomGuid = ParseGuidSafe(roomId, "Room ID");

                if (string.IsNullOrWhiteSpace(content))
                {
                    await Clients.Caller.SendAsync("SendMessageError", new { Error = "Message cannot be empty." });
                    return;
                }

                // Verify the sender is an active participant in this room
                var participant = await _roomRepo.GetParticipantAsync(roomGuid, userId);
                if (participant == null || participant.Status != ParticipantStatus.Active)
                {
                    await Clients.Caller.SendAsync("SendMessageError", new { Error = "You are not an active member of this room." });
                    return;
                }

                var senderName = (participant.User?.FirstName + " " + participant.User?.LastName).Trim();

                await Clients.Group(roomId).SendAsync("ReceiveRoomMessage", new
                {
                    SenderId = userId,
                    SenderName = string.IsNullOrEmpty(senderName) ? "Unknown" : senderName,
                    ProfilePicturePath = participant.User?.ProfilePicturePath ?? "",
                    Content = content.Trim(),
                    Timestamp = DateTime.UtcNow
                });
            }
            catch (HubException)
            {
                throw; // Re-throw auth/parse errors from GetUserId/ParseGuidSafe
            }
            catch (Exception)
            {
                await Clients.Caller.SendAsync("SendMessageError", new { Error = "An unexpected error occurred. Please try again." });
            }
        }

        /// <summary>
        /// Sends a persistent private message to a specific user from within a room.
        /// Saved to the database via ChatService, tagged with the room it came from, and
        /// delivered on both hubs so the thread continues in the chat screen after the room.
        /// ENFORCES the UserBlock system — if either party has blocked the other, the message
        /// is rejected.
        /// </summary>
        public async Task SendRoomPrivateMessage(Guid targetUserId, string content)
        {
            try
            {
                var userId = GetUserId();

                if (string.IsNullOrWhiteSpace(content))
                {
                    await Clients.Caller.SendAsync("SendMessageError", new { Error = "Message cannot be empty." });
                    return;
                }

                Guid? originRoomId = _connections.TryGetValue(Context.ConnectionId, out var mapping)
                    ? mapping.RoomId
                    : null;

                var result = await _chatService.SaveMessageAsync(
                    userId, targetUserId, content, new MessageOrigin(RoomId: originRoomId));

                if (!result.Succeeded)
                {
                    await Clients.Caller.SendAsync("SendMessageError", new { Error = result.Message });
                    return;
                }

                await _dmNotifier.DeliverAsync(result.Data!);
            }
            catch (HubException)
            {
                throw; // Re-throw auth errors from GetUserId
            }
            catch (Exception)
            {
                await Clients.Caller.SendAsync("SendMessageError", new { Error = "An unexpected error occurred. Please try again." });
            }
        }
    }
}