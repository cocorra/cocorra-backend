using Cocorra.DAL.Enums;

namespace Cocorra.Tests;

public partial class SpeakingTimeLimitTests
{
    [Fact]
    public async Task Sweep_UnnamedSpeaker_IsAnnouncedWithoutHerEmail()
    {
        var host = await SeedUserAsync("Host", "One");
        var speaker = await SeedUserAsync("", "");
        var room = await SeedRoomAsync(host.Id, RoomStatus.Live, defaultSpeakerDurationMinutes: 5);
        await SeedParticipantAsync(
            room.Id, speaker.Id, totalSpokenSeconds: 300, lastUnmutedAt: _clock.GetUtcNow().UtcDateTime.AddSeconds(-5));

        Assert.Equal(1, await CreateService().SweepAsync());

        var announced = Assert.Single(BroadcastsFor(room.Id));
        Assert.Equal("MicStatusChanged", announced.Method);
        Assert.Equal(string.Empty, ReadProp<string>(announced.Payload, "Name"));
    }
}
