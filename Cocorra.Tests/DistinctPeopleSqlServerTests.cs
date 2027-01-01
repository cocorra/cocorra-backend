using Cocorra.BLL.Services.Analytics;
using Cocorra.DAL.Data;
using Cocorra.DAL.Repository.AnalyticsRepository;
using Cocorra.DAL.Time;
using Cocorra.Tests.Helpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Cocorra.Tests;

/// <summary>The people counts on the engine production runs, where SQLite can hide a translation failure.</summary>
public sealed class DistinctPeopleSqlServerTests : IClassFixture<HostFirstEntrySqlServerTests.SqlServerDatabase>
{
    private static readonly DateTimeOffset Now = new(2026, 11, 11, 10, 0, 0, TimeSpan.Zero);
    private readonly HostFirstEntrySqlServerTests.SqlServerDatabase _database;

    public DistinctPeopleSqlServerTests(HostFirstEntrySqlServerTests.SqlServerDatabase database) => _database = database;

    [LocalDbFact]
    public async Task PlatformHealthAndDecisionCenter_CountEachPersonOnce()
    {
        await _database.ResetAsync();
        var week = CairoTime.WeekOf(Now.UtcDateTime).AddDays(-7);
        var monday = CairoTime.StartOfDayUtc(week.AddDays(2)).AddHours(20);
        await using var db = _database.CreateContext();
        await db.DailyPlatformMetrics.ExecuteDeleteAsync();
        var attendance = new RoomAttendance(db);
        attendance.AddMeasuredDay(week);
        var host = attendance.AddPerson();
        var regular = attendance.AddPerson();
        for (var day = 0; day < 3; day++)
            attendance.AddEntry(
                attendance.AddRoom(monday.AddDays(day), host), regular, monday.AddDays(day), spokenSeconds: day * 12.5);
        attendance.AddFullRoom(monday, guests: 1);
        await db.SaveChangesAsync();

        var overview = await new AnalyticsRepository(db).GetPlatformHealthAsync(
            CairoTime.StartOfDayUtc(week), monday.AddDays(2), compareToPreviousPeriod: false);
        await using var services = new ServiceCollection()
            .AddScoped<AppDbContext>(_ => _database.CreateContext())
            .BuildServiceProvider();
        var center = await new DecisionCenterService(services, new FixedTimeProvider(Now)).GetDecisionCenterAsync();

        Assert.Equal(2, overview.Metrics.Single(m => m.MetricKey == "M-100").Value);
        Assert.Equal(50, overview.Metrics.Single(m => m.MetricKey == "M-101").Value);
        Assert.Equal(2, center.Signals.Single(s => s.SignalKey == "weekly_participating_users").CurrentValue);
        Assert.Equal(50, center.Signals.Single(s => s.SignalKey == "speaking_conversion").CurrentValue);
        Assert.Equal(2, center.Signals.Single(s => s.SignalKey == "active_hosts").CurrentValue);
    }
}
