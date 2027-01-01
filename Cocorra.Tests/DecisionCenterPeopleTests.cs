using Cocorra.BLL.Services.Analytics;
using Cocorra.DAL.Data;
using Cocorra.DAL.DTOS.AnalyticsDto;
using Cocorra.DAL.Repository.AnalyticsRepository;
using Cocorra.DAL.Time;
using Cocorra.Tests.Helpers;
using Microsoft.Extensions.DependencyInjection;

namespace Cocorra.Tests;

/// <summary>Weekly people figures in the Decision Center: each guest, speaker and host counts once a week.</summary>
public sealed class DecisionCenterPeopleTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 11, 11, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly ThisWeek = CairoTime.WeekOf(Now.UtcDateTime);
    private static readonly DateOnly LastWeek = ThisWeek.AddDays(-7);
    private static readonly DateOnly WeekBefore = ThisWeek.AddDays(-14);
    private readonly SqliteTestHost _host = new();

    public void Dispose() => _host.Dispose();

    [Fact]
    public async Task AHostWithRoomsOnSeveralDays_IsOneHostInEachWeek()
    {
        await SeedAsync(attendance =>
        {
            var regular = attendance.AddPerson();
            foreach (var day in new[] { 0, 1, 1, 6 })
                attendance.AddRoom(Noon(LastWeek.AddDays(day)), regular);
            attendance.AddRoom(Noon(LastWeek.AddDays(2)));
            attendance.AddRoom(Noon(WeekBefore.AddDays(3)), regular);
        });

        var hosts = await SignalAsync("active_hosts");

        Assert.Equal(2, hosts.CurrentValue);
        Assert.Equal(1, hosts.PreviousValue);
        Assert.Equal(100, hosts.ChangePercent);
    }

    [Fact]
    public async Task AGuestWhoComesDailyAndSpeaksTwice_IsOneGuestAndOneSpeaker()
    {
        await SeedAsync(attendance =>
        {
            var regular = attendance.AddPerson();
            for (var day = 0; day < 7; day++)
            {
                var at = Noon(LastWeek.AddDays(day));
                attendance.AddEntry(attendance.AddRoom(at), regular, at, spokenSeconds: day < 2 ? 40 : 0);
            }

            attendance.AddFullRoom(Noon(LastWeek), guests: 3);
        });

        Assert.Equal(4, (await SignalAsync("weekly_participating_users")).CurrentValue);
        Assert.Equal(25, (await SignalAsync("speaking_conversion")).CurrentValue);
    }

    [Fact]
    public async Task WeeksChangeAtSaturdayMidnightInCairo_ForGuestsAndHosts()
    {
        var saturday = CairoTime.StartOfDayUtc(LastWeek);
        await SeedAsync(attendance =>
        {
            attendance.AddFullRoom(saturday.AddMilliseconds(-1), guests: 1);
            attendance.AddFullRoom(saturday, guests: 2);
            attendance.AddRoom(saturday);
        });

        var guests = await SignalAsync("weekly_participating_users");
        var hosts = await SignalAsync("active_hosts");

        Assert.Equal((2, 1), (guests.CurrentValue, guests.PreviousValue));
        Assert.Equal((2, 1), (hosts.CurrentValue, hosts.PreviousValue));
    }

    [Fact]
    public async Task TheUnfinishedWeek_IsNotCounted()
    {
        await SeedAsync(attendance =>
        {
            attendance.AddFullRoom(Noon(LastWeek), guests: 2);
            attendance.AddFullRoom(CairoTime.StartOfDayUtc(ThisWeek), guests: 5);
        });

        Assert.Equal(2, (await SignalAsync("weekly_participating_users")).CurrentValue);
        Assert.Equal(1, (await SignalAsync("active_hosts")).CurrentValue);
    }

    [Fact]
    public async Task AMeasuredWeekWithoutGuests_IsZeroPeopleButHasNoSpeakingRate()
    {
        await SeedAsync(attendance => attendance.AddRoom(Noon(LastWeek)));

        Assert.Equal(0, (await SignalAsync("weekly_participating_users")).CurrentValue);
        Assert.Null((await SignalAsync("speaking_conversion")).CurrentValue);
    }

    [Fact]
    public async Task AWeekTheDailyCountNeverCovered_IsNotAWeekOfHistory()
    {
        await SeedAsync(
            attendance => attendance.AddFullRoom(Noon(WeekBefore), guests: 9),
            measuredWeeks: [LastWeek]);

        var guests = await SignalAsync("weekly_participating_users");

        Assert.Equal(0, guests.CurrentValue);
        Assert.Null(guests.PreviousValue);
        Assert.Equal(1, guests.BaselineWeeks);
    }

    [Fact]
    public async Task OverviewAndDecisionCenter_AgreeOnTheSameWeek()
    {
        await SeedAsync(attendance =>
        {
            var regular = attendance.AddPerson();
            foreach (var day in new[] { 0, 3, 6 })
                attendance.AddEntry(
                    attendance.AddRoom(Noon(LastWeek.AddDays(day))), regular, Noon(LastWeek.AddDays(day)), spokenSeconds: 10);
            attendance.AddFullRoom(Noon(LastWeek.AddDays(5)), guests: 5, speakers: 1);
            attendance.AddFullRoom(Noon(WeekBefore), guests: 4, speakers: 3);
        });

        PlatformHealthDto overview;
        using (var scope = _host.CreateScope())
            overview = await new AnalyticsRepository(scope.ServiceProvider.GetRequiredService<AppDbContext>())
                .GetPlatformHealthAsync(Noon(LastWeek), Noon(LastWeek.AddDays(6)), compareToPreviousPeriod: true);

        foreach (var (signalKey, metricKey, last, before) in new[]
                 {
                     ("weekly_participating_users", "M-100", 6.0, 4.0),
                     ("speaking_conversion", "M-101", 33.33, 75.0)
                 })
        {
            var signal = await SignalAsync(signalKey);
            var metric = overview.Metrics.Single(m => m.MetricKey == metricKey);
            Assert.Equal((last, before), (signal.CurrentValue, signal.PreviousValue));
            Assert.Equal((last, before), (metric.Value, metric.PreviousValue));
        }
    }

    private static DateTime Noon(DateOnly date) => CairoTime.StartOfDayUtc(date).AddHours(12);

    private async Task SeedAsync(Action<RoomAttendance> seed, DateOnly[]? measuredWeeks = null)
    {
        using var scope = _host.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var attendance = new RoomAttendance(db);
        foreach (var week in measuredWeeks ?? [WeekBefore, LastWeek, ThisWeek])
            attendance.AddMeasuredDay(week);
        seed(attendance);
        await db.SaveChangesAsync();
    }

    private async Task<DecisionSignalDto> SignalAsync(string key)
    {
        var center = await new DecisionCenterService(_host.Services, new FixedTimeProvider(Now)).GetDecisionCenterAsync();
        return center.Signals.Single(s => s.SignalKey == key);
    }
}
