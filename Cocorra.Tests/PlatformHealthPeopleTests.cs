using Cocorra.DAL.Data;
using Cocorra.DAL.DTOS.AnalyticsDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Repository.AnalyticsRepository;
using Cocorra.DAL.Time;
using Cocorra.Tests.Helpers;
using Microsoft.Extensions.DependencyInjection;

namespace Cocorra.Tests;

/// <summary>Who counts, and how often, in the people figures of the Overview (M-100 and M-101).</summary>
public sealed class PlatformHealthPeopleTests : IDisposable
{
    private static readonly DateOnly From = new(2026, 11, 2);
    private static readonly DateOnly To = From.AddDays(6);
    private readonly SqliteTestHost _host = new();

    public void Dispose() => _host.Dispose();

    [Fact]
    public async Task SomeoneWhoComesOnThreeDays_CountsOnceInEachWindow()
    {
        await SeedAsync((attendance, measure) =>
        {
            var regular = attendance.AddPerson();
            foreach (var day in new[] { -6, -4, 0, 2, 6 })
            {
                measure(From.AddDays(day));
                attendance.AddEntry(attendance.AddRoom(Noon(From.AddDays(day))), regular, Noon(From.AddDays(day)));
            }
        });

        var guests = Metric(await RunAsync(), "M-100");

        Assert.Equal(1, guests.Value);
        Assert.Equal(1, guests.PreviousValue);
        Assert.Equal(0, guests.DeltaAbsolute);
    }

    [Fact]
    public async Task ListeningOneDayAndSpeakingAnother_IsOneSpeakerOutOfOne()
    {
        await SeedAsync((attendance, measure) =>
        {
            measure(From);
            var person = attendance.AddPerson();
            attendance.AddEntry(attendance.AddRoom(Noon(From)), person, Noon(From));
            attendance.AddEntry(attendance.AddRoom(Noon(To)), person, Noon(To), spokenSeconds: 0.5);
        });

        var health = await RunAsync();

        Assert.Equal(1, Metric(health, "M-100").Value);
        Assert.Equal(100, Metric(health, "M-101").Value);
    }

    [Theory]
    [InlineData(false, 1, 0)]
    [InlineData(true, 2, 50)]
    public async Task AHost_CountsOnlyInRoomsOfOtherHosts(bool visitsAnotherHost, int guests, double speakingRate)
    {
        await SeedAsync((attendance, measure) =>
        {
            measure(From);
            var host = attendance.AddPerson();
            var ownRoom = attendance.AddRoom(Noon(From), host);
            attendance.AddEntry(ownRoom, host, Noon(From), spokenSeconds: 900);
            attendance.AddEntry(ownRoom, attendance.AddPerson(), Noon(From));
            if (visitsAnotherHost)
                attendance.AddEntry(attendance.AddRoom(Noon(To)), host, Noon(To), spokenSeconds: 5);
        });

        var health = await RunAsync();

        Assert.Equal(guests, Metric(health, "M-100").Value);
        Assert.Equal(speakingRate, Metric(health, "M-101").Value);
    }

    [Theory]
    [InlineData(ParticipantStatus.Active, 1)]
    [InlineData(ParticipantStatus.Left, 1)]
    [InlineData(ParticipantStatus.Kicked, 1)]
    [InlineData(ParticipantStatus.PendingApproval, 0)]
    [InlineData(ParticipantStatus.Rejected, 0)]
    public async Task OnlyPeopleWhoGotIn_Count(ParticipantStatus status, int expected)
    {
        await SeedAsync((attendance, measure) =>
        {
            measure(From);
            attendance.AddEntry(attendance.AddRoom(Noon(From)), attendance.AddPerson(), Noon(From), status: status);
        });

        Assert.Equal(expected, Metric(await RunAsync(), "M-100").Value);
    }

    [Theory]
    [InlineData("2026-11-02")]
    [InlineData("2026-07-06")]
    public async Task WindowEdges_AreCairoMidnights_InWinterAndSummerTime(string firstDay)
    {
        var from = DateOnly.Parse(firstDay);
        var opens = CairoTime.StartOfDayUtc(from);
        var closes = CairoTime.StartOfDayUtc(from.AddDays(7));
        await SeedAsync((attendance, measure) =>
        {
            measure(from);
            measure(from.AddDays(-1));
            foreach (var instant in new[] { opens.AddMilliseconds(-1), opens, closes.AddMilliseconds(-1), closes })
                attendance.AddFullRoom(instant, guests: 1);
        });

        var guests = Metric(await RunAsync(from), "M-100");

        Assert.Equal(2, guests.Value);
        Assert.Equal(1, guests.PreviousValue);
    }

    [Fact]
    public async Task UnmeasuredWindow_StaysUnknownEvenWhenPeopleCame()
    {
        await SeedAsync((attendance, measure) =>
        {
            measure(From.AddDays(-30));
            attendance.AddFullRoom(Noon(From), guests: 3, speakers: 1);
        });

        var health = await RunAsync();

        Assert.All(["M-100", "M-101"], key =>
        {
            Assert.False(Metric(health, key).IsMeasured);
            Assert.Null(Metric(health, key).Value);
            Assert.Contains("Backfill", Metric(health, key).NotMeasuredReason);
        });
    }

    private static DateTime Noon(DateOnly date) => CairoTime.StartOfDayUtc(date).AddHours(12);

    private static PlatformHealthMetricDto Metric(PlatformHealthDto health, string key) =>
        health.Metrics.Single(m => m.MetricKey == key);

    private async Task SeedAsync(Action<RoomAttendance, Action<DateOnly>> seed)
    {
        using var scope = _host.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var attendance = new RoomAttendance(db);
        seed(attendance, attendance.AddMeasuredDay);
        await db.SaveChangesAsync();
    }

    private async Task<PlatformHealthDto> RunAsync(DateOnly? from = null)
    {
        using var scope = _host.CreateScope();
        var first = from ?? From;
        return await new AnalyticsRepository(scope.ServiceProvider.GetRequiredService<AppDbContext>())
            .GetPlatformHealthAsync(Noon(first), Noon(first.AddDays(6)), compareToPreviousPeriod: true);
    }
}
