using System.Security.Claims;
using Cocorra.API.Hubs;
using Cocorra.BLL.Base;
using Cocorra.BLL.Services.ChatService;
using Cocorra.BLL.Services.EventTracking;
using Cocorra.BLL.Services.LiveKit;
using Cocorra.BLL.Services.RoomService;
using Cocorra.DAL.DTOS.ChatDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.RoomRepository;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Cocorra.Tests;

public class RoomHubTests
{
    private readonly Mock<IRoomRepository> _roomRepoMock = new();
    private readonly Mock<IRoomService> _roomServiceMock = new();
    private readonly Mock<IChatService> _chatServiceMock = new();
    private readonly Mock<IDirectMessageNotifier> _dmNotifierMock = new();
    private readonly Mock<ILiveKitService> _liveKitServiceMock = new();
    private readonly Mock<IEventTracker> _eventTrackerMock = new();
    private readonly Mock<IHubCallerClients> _clientsMock = new();
    private readonly Mock<IGroupManager> _groupManagerMock = new();
    private readonly Mock<ISingleClientProxy> _callerProxyMock = new();
    private readonly Mock<IClientProxy> _groupProxyMock = new();
    private readonly Mock<IClientProxy> _userProxyMock = new();
    private readonly Mock<HubCallerContext> _contextMock = new();

    private readonly LiveKitSettings _settings = new()
    {
        ServerUrl = "wss://test.livekit.dev",
        ApiKey = "key",
        ApiSecret = "secret"
    };

    public RoomHubTests()
    {
        _clientsMock.Setup(c => c.Caller).Returns(_callerProxyMock.Object);
        _clientsMock.Setup(c => c.Group(It.IsAny<string>())).Returns(_groupProxyMock.Object);
        _clientsMock.Setup(c => c.User(It.IsAny<string>())).Returns(_userProxyMock.Object);
        _contextMock.Setup(c => c.ConnectionAborted).Returns(CancellationToken.None);
    }

    private RoomHub CreateHub(Guid? userId = null, string connectionId = "conn-123")
    {
        var hub = new RoomHub(
            _roomRepoMock.Object,
            _roomServiceMock.Object,
            _chatServiceMock.Object,
            _dmNotifierMock.Object,
            _liveKitServiceMock.Object,
            Options.Create(_settings),
            _eventTrackerMock.Object,
            Options.Create(new RoomLifecycleSettings()),
            NullLogger<RoomHub>.Instance
        );

        var uid = userId ?? Guid.NewGuid();
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, uid.ToString())
        };
        var identity = new ClaimsIdentity(claims, "TestAuth");
        var principal = new ClaimsPrincipal(identity);

        _contextMock.Setup(c => c.User).Returns(principal);
        _contextMock.Setup(c => c.ConnectionId).Returns(connectionId);
        _contextMock.Setup(c => c.UserIdentifier).Returns(uid.ToString());

        hub.Context = _contextMock.Object;
        hub.Clients = _clientsMock.Object;
        hub.Groups = _groupManagerMock.Object;

        return hub;
    }

    // ===================================================================
    // JoinRoom Tests
    // ===================================================================

    [Fact]
    public async Task JoinRoom_RoomNotLive_ThrowsHubException()
    {
        var roomId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var hub = CreateHub(userId);

        _roomRepoMock.Setup(r => r.GetByIdAsync(roomId))
            .ReturnsAsync(new Room { Id = roomId, Status = RoomStatus.Scheduled });

        await Assert.ThrowsAsync<HubException>(() => hub.JoinRoom(roomId.ToString()));
    }

    [Fact]
    public async Task JoinRoom_NotParticipant_ThrowsHubException()
    {
        var roomId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var hub = CreateHub(userId);

        _roomRepoMock.Setup(r => r.GetByIdAsync(roomId))
            .ReturnsAsync(new Room { Id = roomId, Status = RoomStatus.Live });
        _roomRepoMock.Setup(r => r.GetParticipantAsync(roomId, userId))
            .ReturnsAsync((RoomParticipant?)null);

        await Assert.ThrowsAsync<HubException>(() => hub.JoinRoom(roomId.ToString()));
    }

    [Fact]
    public async Task JoinRoom_PendingApproval_ThrowsHubException()
    {
        var roomId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var hub = CreateHub(userId);

        _roomRepoMock.Setup(r => r.GetByIdAsync(roomId))
            .ReturnsAsync(new Room { Id = roomId, Status = RoomStatus.Live });
        _roomRepoMock.Setup(r => r.GetParticipantAsync(roomId, userId))
            .ReturnsAsync(new RoomParticipant { Status = ParticipantStatus.PendingApproval });

        await Assert.ThrowsAsync<HubException>(() => hub.JoinRoom(roomId.ToString()));
    }

    [Fact]
    public async Task JoinRoom_Kicked_ThrowsHubException()
    {
        var roomId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var hub = CreateHub(userId);

        _roomRepoMock.Setup(r => r.GetByIdAsync(roomId))
            .ReturnsAsync(new Room { Id = roomId, Status = RoomStatus.Live });
        _roomRepoMock.Setup(r => r.GetParticipantAsync(roomId, userId))
            .ReturnsAsync(new RoomParticipant { Status = ParticipantStatus.Kicked });

        await Assert.ThrowsAsync<HubException>(() => hub.JoinRoom(roomId.ToString()));
    }

    [Fact]
    public async Task JoinRoom_Success_EntersGroup_BroadcastsUserJoined_AndSendsLiveKitToken()
    {
        var roomId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var hub = CreateHub(userId, "conn-user-1");

        var room = new Room { Id = roomId, Status = RoomStatus.Live, HostId = Guid.NewGuid() };
        var participant = new RoomParticipant
        {
            RoomId = roomId,
            UserId = userId,
            Status = ParticipantStatus.Active,
            User = new ApplicationUser { FirstName = "Alice", LastName = "Smith" }
        };

        _roomRepoMock.Setup(r => r.GetByIdAsync(roomId)).ReturnsAsync(room);
        _roomRepoMock.Setup(r => r.GetParticipantAsync(roomId, userId)).ReturnsAsync(participant);
        _liveKitServiceMock.Setup(l => l.GenerateToken(roomId, userId, "Alice Smith", false))
            .Returns("livekit-jwt-token");

        await hub.JoinRoom(roomId.ToString());

        // Added to SignalR group
        _groupManagerMock.Verify(g => g.AddToGroupAsync("conn-user-1", roomId.ToString(), default), Times.Once);

        // Track event
        // AN-019: room_joined now carries isHost/isRejoin/entrySource at schema version 2, so
        // host exclusion no longer requires joining back to Rooms on the read side.
        _eventTrackerMock.Verify(
            e => e.Track(
                EventTypes.RoomJoined,
                (Guid?)userId,
                It.IsAny<object>(),
                null,
                null,
                null,
                (byte)2),
            Times.Once);

        // Group broadcast UserJoined
        _groupProxyMock.Verify(g => g.SendCoreAsync("UserJoined", It.IsAny<object[]>(), default), Times.Once);

        // Caller receives LiveKitToken
        _callerProxyMock.Verify(c => c.SendCoreAsync("LiveKitToken", It.IsAny<object[]>(), default), Times.Once);
    }

    // ===================================================================
    // LeaveRoom Tests
    // ===================================================================

    [Fact]
    public async Task LeaveRoom_CleansUpAndBroadcastsUserLeft()
    {
        var roomId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var hub = CreateHub(userId, "conn-leave");

        await hub.LeaveRoom(roomId.ToString());

        _roomServiceMock.Verify(s => s.LeaveRoomCleanupAsync(roomId, userId), Times.Once);
        _eventTrackerMock.Verify(e => e.Track(EventTypes.RoomLeft, (Guid?)userId, It.IsAny<object>()), Times.Once);
        _groupManagerMock.Verify(g => g.RemoveFromGroupAsync("conn-leave", roomId.ToString(), default), Times.Once);
        _groupProxyMock.Verify(g => g.SendCoreAsync("UserLeft", It.IsAny<object[]>(), default), Times.Once);
    }

    // ===================================================================
    // RaiseHand & LowerHand Tests
    // ===================================================================

    [Fact]
    public async Task RaiseHand_Success_SetsHandRaised_AndBroadcasts()
    {
        var roomId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var hub = CreateHub(userId);

        var participant = new RoomParticipant
        {
            RoomId = roomId,
            UserId = userId,
            IsOnStage = false,
            IsHandRaised = false,
            User = new ApplicationUser { FirstName = "Bob" }
        };

        _roomRepoMock.Setup(r => r.GetParticipantAsync(roomId, userId)).ReturnsAsync(participant);

        await hub.RaiseHand(roomId.ToString());

        Assert.True(participant.IsHandRaised);
        _roomRepoMock.Verify(r => r.UpdateParticipantAsync(participant), Times.Once);
        _groupProxyMock.Verify(g => g.SendCoreAsync("HandRaised", It.IsAny<object[]>(), default), Times.Once);
    }

    [Fact]
    public async Task LowerHand_Success_ClearsHandRaised_AndBroadcasts()
    {
        var roomId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var hub = CreateHub(userId);

        var participant = new RoomParticipant
        {
            RoomId = roomId,
            UserId = userId,
            IsHandRaised = true,
            User = new ApplicationUser { FirstName = "Bob" }
        };

        _roomRepoMock.Setup(r => r.GetParticipantAsync(roomId, userId)).ReturnsAsync(participant);

        await hub.LowerHand(roomId.ToString());

        Assert.False(participant.IsHandRaised);
        _roomRepoMock.Verify(r => r.UpdateParticipantAsync(participant), Times.Once);
        _groupProxyMock.Verify(g => g.SendCoreAsync("HandLowered", It.IsAny<object[]>(), default), Times.Once);
    }

    // ===================================================================
    // Stage Management: ApproveToStage, MoveToAudience, GrantExtraTime
    // ===================================================================

    [Fact]
    public async Task ApproveToStage_NonHost_ThrowsHubException()
    {
        var roomId = Guid.NewGuid();
        var hostId = Guid.NewGuid();
        var nonHostId = Guid.NewGuid();
        var targetUserId = Guid.NewGuid();
        var hub = CreateHub(nonHostId);

        _roomRepoMock.Setup(r => r.GetByIdAsync(roomId))
            .ReturnsAsync(new Room { Id = roomId, HostId = hostId, StageCapacity = 5 });

        await Assert.ThrowsAsync<HubException>(() => hub.ApproveToStage(roomId.ToString(), targetUserId.ToString()));
    }

    [Fact]
    public async Task ApproveToStage_FullStage_ThrowsHubException()
    {
        var roomId = Guid.NewGuid();
        var hostId = Guid.NewGuid();
        var targetUserId = Guid.NewGuid();
        var hub = CreateHub(hostId);

        _roomRepoMock.Setup(r => r.GetByIdAsync(roomId))
            .ReturnsAsync(new Room { Id = roomId, HostId = hostId, StageCapacity = 2 });
        _roomRepoMock.Setup(r => r.GetStageSpeakersAsync(roomId))
            .ReturnsAsync(new List<RoomParticipant> { new(), new() });

        await Assert.ThrowsAsync<HubException>(() => hub.ApproveToStage(roomId.ToString(), targetUserId.ToString()));
    }

    [Fact]
    public async Task ApproveToStage_Success_PromotesUserAndBroadcasts()
    {
        var roomId = Guid.NewGuid();
        var hostId = Guid.NewGuid();
        var targetUserId = Guid.NewGuid();
        var hub = CreateHub(hostId);

        var participant = new RoomParticipant
        {
            RoomId = roomId,
            UserId = targetUserId,
            IsOnStage = false,
            IsHandRaised = true,
            User = new ApplicationUser { FirstName = "Speaker" }
        };

        _roomRepoMock.Setup(r => r.GetByIdAsync(roomId))
            .ReturnsAsync(new Room { Id = roomId, HostId = hostId, StageCapacity = 5 });
        _roomRepoMock.Setup(r => r.GetStageSpeakersAsync(roomId))
            .ReturnsAsync(new List<RoomParticipant>());
        _roomRepoMock.Setup(r => r.GetParticipantAsync(roomId, targetUserId))
            .ReturnsAsync(participant);

        await hub.ApproveToStage(roomId.ToString(), targetUserId.ToString());

        Assert.True(participant.IsOnStage);
        Assert.False(participant.IsHandRaised);
        Assert.True(participant.IsMuted);
        _liveKitServiceMock.Verify(l => l.UpdateStagePermissionAsync(roomId, targetUserId, true), Times.Once);
        _groupProxyMock.Verify(g => g.SendCoreAsync("StageUpdated", It.IsAny<object[]>(), default), Times.Once);
    }

    [Fact]
    public async Task MoveToAudience_Success_DemotesSpeakerAndUpdatesMic()
    {
        var roomId = Guid.NewGuid();
        var hostId = Guid.NewGuid();
        var targetUserId = Guid.NewGuid();
        var hub = CreateHub(hostId);

        var participant = new RoomParticipant
        {
            RoomId = roomId,
            UserId = targetUserId,
            IsOnStage = true,
            IsMuted = false,
            LastUnmutedAt = DateTime.UtcNow.AddMinutes(-2),
            TotalSpokenSeconds = 0,
            User = new ApplicationUser { FirstName = "Speaker" }
        };

        _roomRepoMock.Setup(r => r.GetByIdAsync(roomId))
            .ReturnsAsync(new Room { Id = roomId, HostId = hostId });
        _roomRepoMock.Setup(r => r.GetParticipantAsync(roomId, targetUserId))
            .ReturnsAsync(participant);
        _roomRepoMock.Setup(r => r.ResetParticipantStageStateAsync(participant))
            .Callback<RoomParticipant>(p =>
            {
                p.IsOnStage = false;
                p.IsMuted = true;
                p.IsHandRaised = false;
                p.LastUnmutedAt = null;
            })
            .Returns(Task.CompletedTask);

        await hub.MoveToAudience(roomId.ToString(), targetUserId.ToString());

        Assert.False(participant.IsOnStage);
        Assert.True(participant.IsMuted);
        Assert.True(participant.TotalSpokenSeconds > 0);
        _roomRepoMock.Verify(r => r.ResetParticipantStageStateAsync(participant), Times.Once);
        _roomRepoMock.Verify(r => r.SaveChangesAsync(), Times.Once);
        _liveKitServiceMock.Verify(l => l.UpdateStagePermissionAsync(roomId, targetUserId, false), Times.Once);
        _groupProxyMock.Verify(g => g.SendCoreAsync("StageUpdated", It.IsAny<object[]>(), default), Times.Once);
        _groupProxyMock.Verify(g => g.SendCoreAsync("MicStatusChanged", It.IsAny<object[]>(), default), Times.Once);
    }

    // ===================================================================
    // ToggleMic Tests
    // ===================================================================

    [Theory]
    [InlineData(RoomStatus.Scheduled, ParticipantStatus.Active)]
    [InlineData(RoomStatus.Ended, ParticipantStatus.Active)]
    [InlineData(RoomStatus.Cancelled, ParticipantStatus.Active)]
    [InlineData(RoomStatus.Live, ParticipantStatus.Left)]
    [InlineData(RoomStatus.Live, ParticipantStatus.Kicked)]
    [InlineData(RoomStatus.Live, ParticipantStatus.PendingApproval)]
    public async Task ToggleMic_Unmute_NonLiveRoomOrInactiveParticipant_ReturnsWithoutWritingOrBroadcasting(
        RoomStatus roomStatus,
        ParticipantStatus participantStatus)
    {
        var roomId = Guid.NewGuid();
        var hostId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var hub = CreateHub(userId);

        var room = new Room { Id = roomId, HostId = hostId, Status = roomStatus, DefaultSpeakerDurationMinutes = 5 };
        var participant = new RoomParticipant
        {
            RoomId = roomId,
            UserId = userId,
            Status = participantStatus,
            IsOnStage = true,
            IsMuted = true,
            TotalSpokenSeconds = 0
        };

        _roomRepoMock.Setup(r => r.GetByIdAsync(roomId)).ReturnsAsync(room);
        _roomRepoMock.Setup(r => r.GetParticipantAsync(roomId, userId)).ReturnsAsync(participant);

        await hub.ToggleMic(roomId.ToString(), false);

        _roomRepoMock.Verify(r => r.TryUnmuteSpeakerTurnAsync(It.IsAny<UnmuteSpeakerTurnRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        _roomRepoMock.Verify(r => r.GetFreshSpeakerTurnStateAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        _roomRepoMock.Verify(r => r.SaveChangesAsync(), Times.Never);
        _eventTrackerMock.Verify(e => e.Track(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<object?>()), Times.Never);
        _groupProxyMock.Verify(g => g.SendCoreAsync("MicStatusChanged", It.IsAny<object[]>(), default), Times.Never);
    }

    [Fact]
    public async Task ToggleMic_UnmuteWhenTimeUp_ThrowsHubException()
    {
        var roomId = Guid.NewGuid();
        var hostId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var hub = CreateHub(userId);

        var room = new Room { Id = roomId, HostId = hostId, Status = RoomStatus.Live, DefaultSpeakerDurationMinutes = 5 };
        var participant = new RoomParticipant
        {
            RoomId = roomId,
            UserId = userId,
            IsOnStage = true,
            IsMuted = true,
            TotalSpokenSeconds = 300 // 5 minutes used up
        };

        _roomRepoMock.Setup(r => r.GetByIdAsync(roomId)).ReturnsAsync(room);
        _roomRepoMock.Setup(r => r.GetParticipantAsync(roomId, userId)).ReturnsAsync(participant);

        await Assert.ThrowsAsync<HubException>(() => hub.ToggleMic(roomId.ToString(), false));
    }

    [Fact]
    public async Task ToggleMic_UnmuteWhenTimeUp_MutesMediaServerBeforeThrowingAndLeavesStateUnchanged()
    {
        var roomId = Guid.NewGuid();
        var hostId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var hub = CreateHub(userId);
        _eventTrackerMock.SetupGet(e => e.NewEventEmissionEnabled).Returns(true);

        var room = new Room { Id = roomId, HostId = hostId, Status = RoomStatus.Live, DefaultSpeakerDurationMinutes = 5 };
        var participant = new RoomParticipant
        {
            RoomId = roomId,
            UserId = userId,
            IsOnStage = true,
            IsMuted = true,
            TotalSpokenSeconds = 300
        };

        object? exhaustedPayload = null;
        _eventTrackerMock
            .Setup(e => e.Track(EventTypes.SpeakerTimeExhausted, (Guid?)userId, It.IsAny<object?>()))
            .Callback<string, Guid?, object?>((_, _, payload) => exhaustedPayload = payload);

        _roomRepoMock.Setup(r => r.GetByIdAsync(roomId)).ReturnsAsync(room);
        _roomRepoMock.Setup(r => r.GetParticipantAsync(roomId, userId)).ReturnsAsync(participant);

        var ex = await Assert.ThrowsAsync<HubException>(() => hub.ToggleMic(roomId.ToString(), false));

        Assert.Equal("Your time is up! The host needs to grant you more time.", ex.Message);
        Assert.True(participant.IsMuted);
        Assert.Null(participant.LastUnmutedAt);
        Assert.NotNull(exhaustedPayload);
        Assert.Equal(300d, (double)exhaustedPayload!.GetType().GetProperty("spokenSeconds")!.GetValue(exhaustedPayload)!);
        Assert.Equal(300, (int)exhaustedPayload.GetType().GetProperty("allowedSeconds")!.GetValue(exhaustedPayload)!);
        _liveKitServiceMock.Verify(l => l.MuteParticipantMicrophoneAsync(roomId, userId, It.IsAny<CancellationToken>()), Times.Once);
        _roomRepoMock.Verify(r => r.TryEndExhaustedSpeakerTurnAsync(It.IsAny<EndSpeakerTurnRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        _roomRepoMock.Verify(r => r.UpdateParticipantAsync(It.IsAny<RoomParticipant>()), Times.Never);
        _roomRepoMock.Verify(r => r.SaveChangesAsync(), Times.Never);
        _groupProxyMock.Verify(g => g.SendCoreAsync("MicStatusChanged", It.IsAny<object[]>(), default), Times.Never);
    }

    [Fact]
    public async Task ToggleMic_UnmuteWhenTimeUp_MediaServerFailureStillThrowsSameHubException()
    {
        var roomId = Guid.NewGuid();
        var hostId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var hub = CreateHub(userId);

        var room = new Room { Id = roomId, HostId = hostId, Status = RoomStatus.Live, DefaultSpeakerDurationMinutes = 5 };
        var participant = new RoomParticipant
        {
            RoomId = roomId,
            UserId = userId,
            IsOnStage = true,
            IsMuted = true,
            TotalSpokenSeconds = 300
        };

        _roomRepoMock.Setup(r => r.GetByIdAsync(roomId)).ReturnsAsync(room);
        _roomRepoMock.Setup(r => r.GetParticipantAsync(roomId, userId)).ReturnsAsync(participant);
        _liveKitServiceMock
            .Setup(l => l.MuteParticipantMicrophoneAsync(roomId, userId, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("LiveKit unreachable"));

        var ex = await Assert.ThrowsAsync<HubException>(() => hub.ToggleMic(roomId.ToString(), false));

        Assert.Equal("Your time is up! The host needs to grant you more time.", ex.Message);
        Assert.True(participant.IsMuted);
        _roomRepoMock.Verify(r => r.UpdateParticipantAsync(It.IsAny<RoomParticipant>()), Times.Never);
        _roomRepoMock.Verify(r => r.SaveChangesAsync(), Times.Never);
    }

    [Fact]
    public async Task ToggleMic_UnmuteWhenRunningSegmentExhaustsTime_EndsTurnBroadcastsMutesMediaServerAndThrows()
    {
        var roomId = Guid.NewGuid();
        var hostId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var hub = CreateHub(userId);
        _eventTrackerMock.SetupGet(e => e.NewEventEmissionEnabled).Returns(true);
        _eventTrackerMock.SetupGet(e => e.HighFrequencyEventsEnabled).Returns(true);

        var unmutedAt = DateTime.UtcNow.AddSeconds(-105);
        var room = new Room { Id = roomId, HostId = hostId, Status = RoomStatus.Live, DefaultSpeakerDurationMinutes = 5 };
        var participant = new RoomParticipant
        {
            RoomId = roomId,
            UserId = userId,
            IsOnStage = true,
            IsMuted = false,
            TotalSpokenSeconds = 200,
            LastUnmutedAt = unmutedAt,
            User = new ApplicationUser { FirstName = "Speaker" }
        };

        object? exhaustedPayload = null;
        object? deactivatedPayload = null;
        object? broadcastPayload = null;
        EndSpeakerTurnRequest? capturedEndRequest = null;

        _eventTrackerMock
            .Setup(e => e.Track(EventTypes.SpeakerTimeExhausted, (Guid?)userId, It.IsAny<object?>()))
            .Callback<string, Guid?, object?>((_, _, payload) => exhaustedPayload = payload);
        _eventTrackerMock
            .Setup(e => e.Track(EventTypes.MicDeactivated, (Guid?)userId, It.IsAny<object?>()))
            .Callback<string, Guid?, object?>((_, _, payload) => deactivatedPayload = payload);
        _groupProxyMock
            .Setup(g => g.SendCoreAsync("MicStatusChanged", It.IsAny<object[]>(), default))
            .Callback<string, object[], CancellationToken>((_, args, _) => broadcastPayload = args[0])
            .Returns(Task.CompletedTask);

        _roomRepoMock.Setup(r => r.GetByIdAsync(roomId)).ReturnsAsync(room);
        _roomRepoMock.Setup(r => r.GetParticipantAsync(roomId, userId)).ReturnsAsync(participant);
        _roomRepoMock
            .Setup(r => r.TryEndExhaustedSpeakerTurnAsync(It.IsAny<EndSpeakerTurnRequest>(), It.IsAny<CancellationToken>()))
            .Callback<EndSpeakerTurnRequest, CancellationToken>((req, _) => capturedEndRequest = req)
            .ReturnsAsync(true);

        var ex = await Assert.ThrowsAsync<HubException>(() => hub.ToggleMic(roomId.ToString(), false));

        Assert.Equal("Your time is up! The host needs to grant you more time.", ex.Message);
        Assert.NotNull(capturedEndRequest);
        Assert.Equal(unmutedAt, capturedEndRequest!.ExpectedLastUnmutedAt);
        Assert.NotNull(deactivatedPayload);
        Assert.Equal("time_exhausted", deactivatedPayload!.GetType().GetProperty("reason")!.GetValue(deactivatedPayload));
        Assert.NotNull(broadcastPayload);
        Assert.True((bool)broadcastPayload!.GetType().GetProperty("IsMuted")!.GetValue(broadcastPayload)!);
        Assert.Equal(0, (int)broadcastPayload.GetType().GetProperty("RemainingSeconds")!.GetValue(broadcastPayload)!);
        Assert.NotNull(exhaustedPayload);
        var spokenSeconds = (double)exhaustedPayload!.GetType().GetProperty("spokenSeconds")!.GetValue(exhaustedPayload)!;
        Assert.InRange(spokenSeconds, 304, 315);
        _liveKitServiceMock.Verify(l => l.MuteParticipantMicrophoneAsync(roomId, userId, It.IsAny<CancellationToken>()), Times.Once);
        _roomRepoMock.Verify(r => r.UpdateParticipantAsync(It.IsAny<RoomParticipant>()), Times.Never);
    }

    [Fact]
    public async Task ToggleMic_HostPastSpeakerLimit_StillUnmutesWithoutMediaMute()
    {
        var roomId = Guid.NewGuid();
        var hostId = Guid.NewGuid();
        var hub = CreateHub(hostId);

        var room = new Room { Id = roomId, HostId = hostId, Status = RoomStatus.Live, DefaultSpeakerDurationMinutes = 5 };
        var participant = new RoomParticipant
        {
            RoomId = roomId,
            UserId = hostId,
            IsOnStage = true,
            IsMuted = true,
            TotalSpokenSeconds = 900,
            User = new ApplicationUser { FirstName = "Host" }
        };

        UnmuteSpeakerTurnRequest? capturedRequest = null;
        _roomRepoMock
            .Setup(r => r.TryUnmuteSpeakerTurnAsync(It.IsAny<UnmuteSpeakerTurnRequest>(), It.IsAny<CancellationToken>()))
            .Callback<UnmuteSpeakerTurnRequest, CancellationToken>((req, _) => capturedRequest = req)
            .ReturnsAsync(true);

        object? broadcastPayload = null;
        _groupProxyMock
            .Setup(g => g.SendCoreAsync("MicStatusChanged", It.IsAny<object[]>(), default))
            .Callback<string, object[], CancellationToken>((_, args, _) => broadcastPayload = args[0])
            .Returns(Task.CompletedTask);

        _roomRepoMock.Setup(r => r.GetByIdAsync(roomId)).ReturnsAsync(room);
        _roomRepoMock.Setup(r => r.GetParticipantAsync(roomId, hostId)).ReturnsAsync(participant);

        await hub.ToggleMic(roomId.ToString(), false);

        Assert.NotNull(capturedRequest);
        Assert.Equal(roomId, capturedRequest!.RoomId);
        Assert.Equal(hostId, capturedRequest.UserId);
        Assert.Equal(900d, capturedRequest.ExpectedTotalSpokenSeconds);
        Assert.NotNull(broadcastPayload);
        Assert.Equal(0d, (double)broadcastPayload!.GetType().GetProperty("RemainingSeconds")!.GetValue(broadcastPayload)!);
        _liveKitServiceMock.Verify(l => l.MuteParticipantMicrophoneAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ToggleMic_UnmuteSuccess_CommitsConditionalUpdate_AndTracksMicActivated()
    {
        var roomId = Guid.NewGuid();
        var hostId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var hub = CreateHub(userId);

        var room = new Room { Id = roomId, HostId = hostId, Status = RoomStatus.Live, DefaultSpeakerDurationMinutes = 5 };
        var participant = new RoomParticipant
        {
            RoomId = roomId,
            UserId = userId,
            IsOnStage = true,
            IsMuted = true,
            TotalSpokenSeconds = 60,
            User = new ApplicationUser { FirstName = "Speaker" }
        };

        UnmuteSpeakerTurnRequest? capturedRequest = null;
        _roomRepoMock
            .Setup(r => r.TryUnmuteSpeakerTurnAsync(It.IsAny<UnmuteSpeakerTurnRequest>(), It.IsAny<CancellationToken>()))
            .Callback<UnmuteSpeakerTurnRequest, CancellationToken>((req, _) => capturedRequest = req)
            .ReturnsAsync(true);

        object? broadcastPayload = null;
        _groupProxyMock
            .Setup(g => g.SendCoreAsync("MicStatusChanged", It.IsAny<object[]>(), default))
            .Callback<string, object[], CancellationToken>((_, args, _) => broadcastPayload = args[0])
            .Returns(Task.CompletedTask);

        _roomRepoMock.Setup(r => r.GetByIdAsync(roomId)).ReturnsAsync(room);
        _roomRepoMock.Setup(r => r.GetParticipantAsync(roomId, userId)).ReturnsAsync(participant);

        await hub.ToggleMic(roomId.ToString(), false);

        Assert.NotNull(capturedRequest);
        Assert.Equal(roomId, capturedRequest!.RoomId);
        Assert.Equal(userId, capturedRequest.UserId);
        Assert.Equal(0, capturedRequest.MinimumExtraMinutesGranted);
        Assert.Equal(60d, capturedRequest.ExpectedTotalSpokenSeconds);
        _eventTrackerMock.Verify(e => e.Track(EventTypes.MicActivated, (Guid?)userId, It.IsAny<object>()), Times.Once);
        Assert.NotNull(broadcastPayload);
        Assert.Equal(240d, (double)broadcastPayload!.GetType().GetProperty("RemainingSeconds")!.GetValue(broadcastPayload)!);
        Assert.False((bool)broadcastPayload.GetType().GetProperty("IsMuted")!.GetValue(broadcastPayload)!);
    }

    [Fact]
    public async Task ToggleMic_SelfMute_CommitsAtomicTurnEndAndBroadcastsRemainingSeconds()
    {
        var roomId = Guid.NewGuid();
        var hostId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var hub = CreateHub(userId);
        _eventTrackerMock.SetupGet(e => e.HighFrequencyEventsEnabled).Returns(true);

        var unmutedAt = DateTime.UtcNow.AddSeconds(-40);
        var room = new Room { Id = roomId, HostId = hostId, DefaultSpeakerDurationMinutes = 5 };
        var participant = new RoomParticipant
        {
            RoomId = roomId,
            UserId = userId,
            IsOnStage = true,
            IsMuted = false,
            TotalSpokenSeconds = 60,
            LastUnmutedAt = unmutedAt,
            User = new ApplicationUser { FirstName = "Speaker" }
        };

        MuteSpeakerTurnRequest? capturedRequest = null;
        _roomRepoMock
            .Setup(r => r.TrySelfMuteSpeakerTurnAsync(It.IsAny<MuteSpeakerTurnRequest>(), It.IsAny<CancellationToken>()))
            .Callback<MuteSpeakerTurnRequest, CancellationToken>((req, _) => capturedRequest = req)
            .ReturnsAsync(true);

        object? broadcastPayload = null;
        _groupProxyMock
            .Setup(g => g.SendCoreAsync("MicStatusChanged", It.IsAny<object[]>(), default))
            .Callback<string, object[], CancellationToken>((_, args, _) => broadcastPayload = args[0])
            .Returns(Task.CompletedTask);

        _roomRepoMock.Setup(r => r.GetByIdAsync(roomId)).ReturnsAsync(room);
        _roomRepoMock.Setup(r => r.GetParticipantAsync(roomId, userId)).ReturnsAsync(participant);

        await hub.ToggleMic(roomId.ToString(), true);

        Assert.NotNull(capturedRequest);
        Assert.Equal(roomId, capturedRequest!.RoomId);
        Assert.Equal(userId, capturedRequest.UserId);
        Assert.Equal(unmutedAt, capturedRequest.ExpectedLastUnmutedAt);
        Assert.InRange(capturedRequest.SpokenSecondsToAdd, 39, 45);
        _eventTrackerMock.Verify(e => e.Track(EventTypes.MicDeactivated, (Guid?)userId, It.IsAny<object>()), Times.Once);
        Assert.NotNull(broadcastPayload);
        Assert.True((bool)broadcastPayload!.GetType().GetProperty("IsMuted")!.GetValue(broadcastPayload)!);
        var remaining = (double)broadcastPayload.GetType().GetProperty("RemainingSeconds")!.GetValue(broadcastPayload)!;
        Assert.InRange(remaining, 195, 201);
    }

    // ===================================================================
    // GrantExtraTime Tests
    // ===================================================================

    [Fact]
    public async Task GrantExtraTime_Success_AddsMinutesAndBroadcasts()
    {
        var roomId = Guid.NewGuid();
        var hostId = Guid.NewGuid();
        var targetUserId = Guid.NewGuid();
        var hub = CreateHub(hostId);

        var participant = new RoomParticipant
        {
            RoomId = roomId,
            UserId = targetUserId,
            IsOnStage = true,
            ExtraMinutesGranted = 0,
            User = new ApplicationUser { FirstName = "Speaker" }
        };

        GrantExtraTimeRequest? capturedRequest = null;
        _roomRepoMock.Setup(r => r.GetByIdAsync(roomId))
            .ReturnsAsync(new Room { Id = roomId, HostId = hostId });
        _roomRepoMock.Setup(r => r.GetParticipantAsync(roomId, targetUserId))
            .ReturnsAsync(participant);
        _roomRepoMock.Setup(r => r.TryGrantExtraTimeAsync(It.IsAny<GrantExtraTimeRequest>(), It.IsAny<CancellationToken>()))
            .Callback<GrantExtraTimeRequest, CancellationToken>((req, _) => capturedRequest = req)
            .ReturnsAsync(5);

        await hub.GrantExtraTime(roomId.ToString(), targetUserId.ToString(), 5);

        Assert.NotNull(capturedRequest);
        Assert.Equal(5, capturedRequest!.MinutesToAdd);
        Assert.True(capturedRequest.ExpectedIsMuted);
        _liveKitServiceMock.Verify(l => l.MuteParticipantMicrophoneAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        _groupProxyMock.Verify(g => g.SendCoreAsync("ExtraTimeGranted", It.IsAny<object[]>(), default), Times.Once);
    }

    [Fact]
    public async Task GrantExtraTime_WhenMutedAndExhausted_MutesMediaServerBeforeSavingEvenIfMuteFails()
    {
        var roomId = Guid.NewGuid();
        var hostId = Guid.NewGuid();
        var targetUserId = Guid.NewGuid();
        var hub = CreateHub(hostId);

        var participant = new RoomParticipant
        {
            RoomId = roomId,
            UserId = targetUserId,
            IsOnStage = true,
            IsMuted = true,
            TotalSpokenSeconds = 300,
            ExtraMinutesGranted = 0,
            User = new ApplicationUser { FirstName = "Speaker" }
        };

        var order = new List<string>();
        _roomRepoMock.Setup(r => r.GetByIdAsync(roomId))
            .ReturnsAsync(new Room { Id = roomId, HostId = hostId, DefaultSpeakerDurationMinutes = 5 });
        _roomRepoMock.Setup(r => r.GetParticipantAsync(roomId, targetUserId))
            .ReturnsAsync(participant);
        _liveKitServiceMock
            .Setup(l => l.MuteParticipantMicrophoneAsync(roomId, targetUserId, It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("mute"))
            .ThrowsAsync(new TimeoutException("LiveKit timed out"));
        _roomRepoMock.Setup(r => r.TryGrantExtraTimeAsync(It.IsAny<GrantExtraTimeRequest>(), It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("save"))
            .ReturnsAsync(5);

        await hub.GrantExtraTime(roomId.ToString(), targetUserId.ToString(), 5);

        Assert.Equal(new[] { "mute", "save" }, order);
        _groupProxyMock.Verify(g => g.SendCoreAsync("ExtraTimeGranted", It.IsAny<object[]>(), default), Times.Once);
    }

    [Fact]
    public async Task GrantExtraTime_InvalidMinutes_ThrowsHubException()
    {
        var roomId = Guid.NewGuid();
        var hostId = Guid.NewGuid();
        var targetUserId = Guid.NewGuid();
        var hub = CreateHub(hostId);

        _roomRepoMock.Setup(r => r.GetByIdAsync(roomId))
            .ReturnsAsync(new Room { Id = roomId, HostId = hostId });

        await Assert.ThrowsAsync<HubException>(() => hub.GrantExtraTime(roomId.ToString(), targetUserId.ToString(), 0));
        await Assert.ThrowsAsync<HubException>(() => hub.GrantExtraTime(roomId.ToString(), targetUserId.ToString(), 35));
    }

    // ===================================================================
    // KickUser & EndRoom Tests
    // ===================================================================

    [Fact]
    public async Task KickUser_HostCannotKickSelf_ThrowsHubException()
    {
        var roomId = Guid.NewGuid();
        var hostId = Guid.NewGuid();
        var hub = CreateHub(hostId);

        await Assert.ThrowsAsync<HubException>(() => hub.KickUser(roomId.ToString(), hostId.ToString()));
    }

    [Fact]
    public async Task KickUser_Success_SetsStatusKickedAndBroadcasts()
    {
        var roomId = Guid.NewGuid();
        var hostId = Guid.NewGuid();
        var targetUserId = Guid.NewGuid();
        var hub = CreateHub(hostId);

        var participant = new RoomParticipant
        {
            RoomId = roomId,
            UserId = targetUserId,
            Status = ParticipantStatus.Active,
            User = new ApplicationUser { FirstName = "Troll" }
        };

        _roomRepoMock.Setup(r => r.GetByIdAsync(roomId))
            .ReturnsAsync(new Room { Id = roomId, HostId = hostId });
        _roomRepoMock.Setup(r => r.GetParticipantAsync(roomId, targetUserId))
            .ReturnsAsync(participant);

        await hub.KickUser(roomId.ToString(), targetUserId.ToString());

        Assert.Equal(ParticipantStatus.Kicked, participant.Status);
        _groupProxyMock.Verify(g => g.SendCoreAsync("UserKicked", It.IsAny<object[]>(), default), Times.Once);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task KickUser_TracksParticipantKickedWithPreResetStageState(bool initialIsOnStage)
    {
        var roomId = Guid.NewGuid();
        var hostId = Guid.NewGuid();
        var targetUserId = Guid.NewGuid();
        var hub = CreateHub(hostId);
        _eventTrackerMock.SetupGet(e => e.NewEventEmissionEnabled).Returns(true);

        var participant = new RoomParticipant
        {
            RoomId = roomId,
            UserId = targetUserId,
            Status = ParticipantStatus.Active,
            IsOnStage = initialIsOnStage,
            IsMuted = !initialIsOnStage,
            User = new ApplicationUser { FirstName = "Member" }
        };

        object? kickedPayload = null;
        _eventTrackerMock
            .Setup(e => e.Track(EventTypes.ParticipantKicked, (Guid?)targetUserId, It.IsAny<object?>()))
            .Callback<string, Guid?, object?>((_, _, payload) => kickedPayload = payload);

        _roomRepoMock.Setup(r => r.GetByIdAsync(roomId))
            .ReturnsAsync(new Room { Id = roomId, HostId = hostId });
        _roomRepoMock.Setup(r => r.GetParticipantAsync(roomId, targetUserId))
            .ReturnsAsync(participant);
        _roomRepoMock.Setup(r => r.ResetParticipantStageStateAsync(participant))
            .Callback<RoomParticipant>(p =>
            {
                p.IsOnStage = false;
                p.IsMuted = true;
                p.IsHandRaised = false;
                p.LastUnmutedAt = null;
            })
            .Returns(Task.CompletedTask);

        await hub.KickUser(roomId.ToString(), targetUserId.ToString());

        Assert.Equal(ParticipantStatus.Kicked, participant.Status);
        Assert.False(participant.IsOnStage);
        Assert.NotNull(kickedPayload);
        var payloadType = kickedPayload!.GetType();
        Assert.Equal(roomId, (Guid)payloadType.GetProperty("roomId")!.GetValue(kickedPayload)!);
        Assert.Equal(hostId, (Guid)payloadType.GetProperty("kickedByHostId")!.GetValue(kickedPayload)!);
        Assert.Equal(initialIsOnStage, (bool)payloadType.GetProperty("wasOnStage")!.GetValue(kickedPayload)!);
        _roomRepoMock.Verify(r => r.ResetParticipantStageStateAsync(participant), Times.Once);
        _roomRepoMock.Verify(r => r.SaveChangesAsync(), Times.Once);
        _eventTrackerMock.Verify(e => e.Track(EventTypes.ParticipantKicked, (Guid?)targetUserId, It.IsAny<object?>()), Times.Once);
    }

    [Fact]
    public async Task EndRoom_Success_CallsServiceAndBroadcastsRoomEnded()
    {
        var roomId = Guid.NewGuid();
        var hostId = Guid.NewGuid();
        var hub = CreateHub(hostId);

        _roomServiceMock.Setup(s => s.EndRoomAsync(roomId, hostId))
            .ReturnsAsync(new Response<string> { Succeeded = true });

        await hub.EndRoom(roomId.ToString());

        _roomServiceMock.Verify(s => s.EndRoomAsync(roomId, hostId), Times.Once);
        _groupProxyMock.Verify(g => g.SendCoreAsync("RoomEnded", It.IsAny<object[]>(), default), Times.Once);
    }

    // ===================================================================
    // Room Chat Tests: Group & Private
    // ===================================================================

    [Fact]
    public async Task SendRoomGroupMessage_ActiveMember_BroadcastsReceiveRoomMessage()
    {
        var roomId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var hub = CreateHub(userId);

        var participant = new RoomParticipant
        {
            RoomId = roomId,
            UserId = userId,
            Status = ParticipantStatus.Active,
            User = new ApplicationUser { FirstName = "Alice", LastName = "Smith" }
        };

        _roomRepoMock.Setup(r => r.GetParticipantAsync(roomId, userId)).ReturnsAsync(participant);

        await hub.SendRoomGroupMessage(roomId.ToString(), "Hello everyone!");

        _groupProxyMock.Verify(g => g.SendCoreAsync("ReceiveRoomMessage", It.IsAny<object[]>(), default), Times.Once);
    }

    [Fact]
    public async Task SendRoomGroupMessage_EmptyMessage_SendsErrorToCaller()
    {
        var roomId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var hub = CreateHub(userId);

        await hub.SendRoomGroupMessage(roomId.ToString(), "   ");

        _callerProxyMock.Verify(c => c.SendCoreAsync("SendMessageError", It.IsAny<object[]>(), default), Times.Once);
    }

    [Fact]
    public async Task SendRoomPrivateMessage_Success_SavesWithRoomOriginAndDeliversOnBothHubs()
    {
        var userId = Guid.NewGuid();
        var targetUserId = Guid.NewGuid();
        var roomId = Guid.NewGuid();
        var hub = CreateHub(userId, connectionId: "conn-dm");
        await JoinLiveRoomAsync(hub, roomId, userId);

        var messageDto = new MessageDto
        {
            Id = Guid.NewGuid(),
            SenderId = userId,
            ReceiverId = targetUserId,
            Content = "Secret msg"
        };

        _chatServiceMock.Setup(s => s.SaveMessageAsync(userId, targetUserId, "Secret msg", new MessageOrigin(roomId, null)))
            .ReturnsAsync(new Response<MessageDto>
            {
                Succeeded = true,
                StatusCode = System.Net.HttpStatusCode.OK,
                Data = messageDto
            });

        await hub.SendRoomPrivateMessage(targetUserId, "Secret msg");

        _dmNotifierMock.Verify(n => n.DeliverAsync(messageDto), Times.Once);
    }

    [Fact]
    public async Task SendRoomPrivateMessage_RejectedBySave_IsNotDelivered()
    {
        var userId = Guid.NewGuid();
        var targetUserId = Guid.NewGuid();
        var hub = CreateHub(userId);

        _chatServiceMock.Setup(s => s.SaveMessageAsync(userId, targetUserId, "hi", It.IsAny<MessageOrigin>()))
            .ReturnsAsync(new Response<MessageDto> { Succeeded = false, Message = "You cannot send a message due to a block." });

        await hub.SendRoomPrivateMessage(targetUserId, "hi");

        _dmNotifierMock.Verify(n => n.DeliverAsync(It.IsAny<MessageDto>()), Times.Never);
        _callerProxyMock.Verify(c => c.SendCoreAsync("SendMessageError", It.IsAny<object[]>(), default), Times.Once);
    }

    // ===================================================================
    // Host first entry grace Tests
    // ===================================================================

    [Fact]
    public async Task JoinRoom_HostFirstEntry_ClearsStampWithoutBroadcastingHostReconnected()
    {
        var roomId = Guid.NewGuid();
        var hostId = Guid.NewGuid();
        var hub = CreateHub(hostId, "conn-host-first-entry");
        var room = new Room
        {
            Id = roomId,
            Status = RoomStatus.Live,
            HostId = hostId,
            HostDisconnectedAt = DateTime.UtcNow.AddSeconds(120)
        };
        var participant = new RoomParticipant
        {
            RoomId = roomId,
            UserId = hostId,
            Status = ParticipantStatus.Active,
            IsOnStage = true,
            User = new ApplicationUser { FirstName = "Host", LastName = "One" }
        };
        _roomRepoMock.Setup(r => r.GetByIdAsync(roomId)).ReturnsAsync(room);
        _roomRepoMock.Setup(r => r.GetParticipantAsync(roomId, hostId)).ReturnsAsync(participant);
        _roomServiceMock
            .Setup(s => s.ClearHostDisconnectedAsync(roomId, hostId))
            .Callback(() => room.HostDisconnectedAt = null)
            .ReturnsAsync(true);

        await hub.JoinRoom(roomId.ToString());

        Assert.Null(room.HostDisconnectedAt);
        _groupProxyMock.Verify(
            g => g.SendCoreAsync("HostReconnected", It.IsAny<object[]>(), default),
            Times.Never);
    }

    [Fact]
    public async Task JoinRoom_HostRejoinAfterDrop_BroadcastsHostReconnectedOnce()
    {
        var roomId = Guid.NewGuid();
        var hostId = Guid.NewGuid();
        var hub = CreateHub(hostId, "conn-host-rejoin");
        var room = new Room
        {
            Id = roomId,
            Status = RoomStatus.Live,
            HostId = hostId,
            HostDisconnectedAt = DateTime.UtcNow.AddSeconds(-20)
        };
        var participant = new RoomParticipant
        {
            RoomId = roomId,
            UserId = hostId,
            Status = ParticipantStatus.Left,
            User = new ApplicationUser { FirstName = "Host", LastName = "One" }
        };
        _roomRepoMock.Setup(r => r.GetByIdAsync(roomId)).ReturnsAsync(room);
        _roomRepoMock.Setup(r => r.GetParticipantAsync(roomId, hostId)).ReturnsAsync(participant);
        _roomServiceMock
            .Setup(s => s.ClearHostDisconnectedAsync(roomId, hostId))
            .Callback(() => room.HostDisconnectedAt = null)
            .ReturnsAsync(true);

        await hub.JoinRoom(roomId.ToString());

        Assert.Null(room.HostDisconnectedAt);
        _groupProxyMock.Verify(
            g => g.SendCoreAsync("HostReconnected", It.IsAny<object[]>(), default),
            Times.Once);
    }

    [Fact]
    public async Task JoinRoom_ListenerWhileHostStampSet_LeavesStampAndDoesNotClearHostGrace()
    {
        var roomId = Guid.NewGuid();
        var hostId = Guid.NewGuid();
        var listenerId = Guid.NewGuid();
        var stamp = DateTime.UtcNow.AddSeconds(120);
        var hub = CreateHub(listenerId, "conn-listener-host-stamp");
        var room = new Room
        {
            Id = roomId,
            Status = RoomStatus.Live,
            HostId = hostId,
            HostDisconnectedAt = stamp
        };
        var participant = new RoomParticipant
        {
            RoomId = roomId,
            UserId = listenerId,
            Status = ParticipantStatus.Active,
            User = new ApplicationUser { FirstName = "Listener", LastName = "One" }
        };
        _roomRepoMock.Setup(r => r.GetByIdAsync(roomId)).ReturnsAsync(room);
        _roomRepoMock.Setup(r => r.GetParticipantAsync(roomId, listenerId)).ReturnsAsync(participant);

        await hub.JoinRoom(roomId.ToString());

        Assert.Equal(stamp, room.HostDisconnectedAt);
        _roomServiceMock.Verify(
            s => s.ClearHostDisconnectedAsync(It.IsAny<Guid>(), It.IsAny<Guid>()),
            Times.Never);
    }

    private async Task JoinLiveRoomAsync(RoomHub hub, Guid roomId, Guid userId)
    {
        _roomRepoMock.Setup(r => r.GetByIdAsync(roomId))
            .ReturnsAsync(new Room { Id = roomId, Status = RoomStatus.Live, HostId = Guid.NewGuid() });
        _roomRepoMock.Setup(r => r.GetParticipantAsync(roomId, userId))
            .ReturnsAsync(new RoomParticipant
            {
                RoomId = roomId,
                UserId = userId,
                Status = ParticipantStatus.Active,
                User = new ApplicationUser { FirstName = "Alice", LastName = "Smith" }
            });
        _liveKitServiceMock.Setup(l => l.GenerateToken(roomId, userId, It.IsAny<string>(), It.IsAny<bool>()))
            .Returns("livekit-jwt-token");

        await hub.JoinRoom(roomId.ToString());
    }
}
