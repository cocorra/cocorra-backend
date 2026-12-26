using System.Net;
using System.Text.Json;
using Cocorra.BLL.Services.EventTracking;
using Cocorra.BLL.Services.LiveKit;
using Cocorra.BLL.Services.NotificationService;
using Cocorra.BLL.Services.RoomService;
using Cocorra.BLL.Services.Upload;
using Cocorra.DAL.DTOS.RoomDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.RoomRepository;
using MediatR;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Cocorra.Tests;

/// <summary>
/// MBTI in a live room is for staff only: the room's host, or an Admin, Coach or Moderator.
/// An ordinary user must not receive the field from the API at all, not merely see it hidden.
/// </summary>
public class RoomMbtiVisibilityTests
{
    private readonly Mock<IRoomRepository> _roomRepo = new();
    private readonly Mock<UserManager<ApplicationUser>> _userManager = new(
        new Mock<IUserStore<ApplicationUser>>().Object, null!, null!, null!, null!, null!, null!, null!, null!);

    private readonly Guid _hostId = Guid.NewGuid();
    private readonly Guid _callerId = Guid.NewGuid();
    private readonly Guid _memberId = Guid.NewGuid();
    private readonly Room _room;
    private readonly ApplicationUser _callerUser = new() { FirstName = "Caller", MBTI = "ENFP" };
    private readonly ApplicationUser _memberUser = new() { FirstName = "Member", MBTI = "intj" };
    private readonly ApplicationUser _hostUser = new() { FirstName = "Host", MBTI = "N/A" };

    public RoomMbtiVisibilityTests()
    {
        _room = new Room { Id = Guid.NewGuid(), HostId = _hostId, Status = RoomStatus.Live, RoomTitle = "R" };

        var host = Participant(_hostId, _hostUser, onStage: true);
        var caller = Participant(_callerId, _callerUser);
        var member = Participant(_memberId, _memberUser);

        _roomRepo.Setup(r => r.GetByIdAsync(_room.Id)).ReturnsAsync(_room);
        _roomRepo.Setup(r => r.GetParticipantAsync(_room.Id, _hostId)).ReturnsAsync(host);
        _roomRepo.Setup(r => r.GetParticipantAsync(_room.Id, _callerId)).ReturnsAsync(caller);
        _roomRepo.Setup(r => r.GetParticipantAsync(_room.Id, _memberId)).ReturnsAsync(member);
        _roomRepo.Setup(r => r.GetRoomParticipantsAsync(_room.Id))
            .ReturnsAsync(new List<RoomParticipant> { host, caller, member });

        _userManager.Setup(m => m.GetRolesAsync(It.IsAny<ApplicationUser>()))
            .ReturnsAsync(new List<string> { "User" });
    }

    private RoomParticipant Participant(Guid userId, ApplicationUser user, bool onStage = false) => new()
    {
        RoomId = _room.Id,
        UserId = userId,
        User = user,
        Status = ParticipantStatus.Active,
        IsOnStage = onStage,
        JoinedAt = DateTime.UtcNow
    };

    private void CallerHasRole(string role) =>
        _userManager.Setup(m => m.GetRolesAsync(_callerUser)).ReturnsAsync(new List<string> { role });

    private RoomService CreateService()
    {
        var config = new Mock<IConfiguration>();
        config.Setup(c => c["AppSettings:BaseUrl"]).Returns("https://api.test.com");

        return new RoomService(
            _roomRepo.Object,
            new Mock<IMediator>().Object,
            new Mock<IUploadImage>().Object,
            config.Object,
            new Mock<IPushNotificationService>().Object,
            _userManager.Object,
            new Mock<ILiveKitService>().Object,
            Options.Create(new LiveKitSettings { ServerUrl = "wss://test.livekit.dev", ApiKey = "k", ApiSecret = "s" }),
            new Mock<IEventTracker>().Object,
            new Mock<ILogger<RoomService>>().Object);
    }

    // Serialized the way the API does it (camelCase), so the assertions are about the wire.
    private static JsonElement ParticipantsJson(RoomStateDto state) =>
        JsonSerializer.SerializeToElement(state, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            .GetProperty("participants");

    private static JsonElement Row(JsonElement participants, Guid userId) =>
        participants.EnumerateArray().Single(p => p.GetProperty("userId").GetGuid() == userId);

    // ---------------------------------------------------------------- State

    [Fact]
    public async Task State_OrdinaryUser_HasNoMbtiKeyAtAll()
    {
        var result = await CreateService().GetRoomStateAsync(_room.Id, _callerId);

        Assert.True(result.Succeeded);
        foreach (var row in ParticipantsJson(result.Data!).EnumerateArray())
            Assert.False(row.TryGetProperty("mbti", out _));
    }

    [Theory]
    [InlineData("Admin")]
    [InlineData("Coach")]
    [InlineData("Moderator")]
    [InlineData("moderator")]
    public async Task State_StaffRole_GetsNormalizedMbtiForEveryone(string role)
    {
        CallerHasRole(role);

        var result = await CreateService().GetRoomStateAsync(_room.Id, _callerId);

        var participants = ParticipantsJson(result.Data!);
        Assert.Equal("INTJ", Row(participants, _memberId).GetProperty("mbti").GetString());
        Assert.Equal("ENFP", Row(participants, _callerId).GetProperty("mbti").GetString());
        // "N/A" goes out as an explicit null, not a missing key.
        Assert.Equal(JsonValueKind.Null, Row(participants, _hostId).GetProperty("mbti").ValueKind);
    }

    [Fact]
    public async Task State_RoomHost_GetsMbtiWithoutAnyStaffRole()
    {
        var result = await CreateService().GetRoomStateAsync(_room.Id, _hostId);

        Assert.Equal("INTJ", Row(ParticipantsJson(result.Data!), _memberId).GetProperty("mbti").GetString());
    }

    // ---------------------------------------------------------------- Single participant

    [Fact]
    public async Task ParticipantMbti_OrdinaryUser_IsForbidden()
    {
        var result = await CreateService().GetParticipantMbtiAsync(_room.Id, _memberId, _callerId);

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
        Assert.Null(result.Data);
    }

    [Fact]
    public async Task ParticipantMbti_Staff_GetsNormalizedValue()
    {
        CallerHasRole("Coach");

        var result = await CreateService().GetParticipantMbtiAsync(_room.Id, _memberId, _callerId);

        Assert.True(result.Succeeded);
        Assert.Equal(_memberId, result.Data!.UserId);
        Assert.Equal("INTJ", result.Data.Mbti);
    }

    [Fact]
    public async Task ParticipantMbti_Host_CanLookUpAMember()
    {
        var result = await CreateService().GetParticipantMbtiAsync(_room.Id, _memberId, _hostId);

        Assert.True(result.Succeeded);
        Assert.Equal("INTJ", result.Data!.Mbti);
    }

    [Fact]
    public async Task ParticipantMbti_TargetNotInRoom_IsNotFound()
    {
        // Otherwise staff could read any user's MBTI by id through any live room.
        CallerHasRole("Admin");
        var outsider = Guid.NewGuid();
        _roomRepo.Setup(r => r.GetParticipantAsync(_room.Id, outsider)).ReturnsAsync((RoomParticipant?)null);

        var result = await CreateService().GetParticipantMbtiAsync(_room.Id, outsider, _callerId);

        Assert.Equal(HttpStatusCode.NotFound, result.StatusCode);
    }

    [Fact]
    public async Task ParticipantMbti_TargetLeftTheRoom_IsNotFound()
    {
        CallerHasRole("Admin");
        var left = Participant(Guid.NewGuid(), new ApplicationUser { MBTI = "ISTP" });
        left.Status = ParticipantStatus.Left;
        _roomRepo.Setup(r => r.GetParticipantAsync(_room.Id, left.UserId)).ReturnsAsync(left);

        var result = await CreateService().GetParticipantMbtiAsync(_room.Id, left.UserId, _callerId);

        Assert.Equal(HttpStatusCode.NotFound, result.StatusCode);
    }

    [Fact]
    public async Task ParticipantMbti_CallerNotInRoom_IsRejected()
    {
        var stranger = Guid.NewGuid();
        _roomRepo.Setup(r => r.GetParticipantAsync(_room.Id, stranger)).ReturnsAsync((RoomParticipant?)null);

        var result = await CreateService().GetParticipantMbtiAsync(_room.Id, _memberId, stranger);

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
    }

    [Fact]
    public async Task ParticipantMbti_RoomNotLive_IsRejected()
    {
        CallerHasRole("Admin");
        _room.Status = RoomStatus.Ended;

        var result = await CreateService().GetParticipantMbtiAsync(_room.Id, _memberId, _callerId);

        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
    }

    // ---------------------------------------------------------------- Normalization

    [Theory]
    [InlineData("INTJ", "INTJ")]
    [InlineData(" enfp ", "ENFP")]
    [InlineData("INTJ-A", "INTJ")]
    [InlineData("isfp-t", "ISFP")]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("N/A", null)]
    [InlineData("XXXX", null)]
    [InlineData("INT", null)]
    [InlineData("INTJX", null)]
    public void NormalizeMbti_ReturnsFourLettersOrNull(string? raw, string? expected) =>
        Assert.Equal(expected, RoomService.NormalizeMbti(raw));
}
