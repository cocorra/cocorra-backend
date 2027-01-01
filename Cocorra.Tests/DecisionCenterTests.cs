using Cocorra.BLL.Services.Analytics;
using Cocorra.DAL.Data;
using Cocorra.DAL.DTOS.AnalyticsDto;
using Cocorra.DAL.Models.Analytics;
using Cocorra.DAL.Time;
using Cocorra.Tests.Helpers;
using Microsoft.Extensions.DependencyInjection;

namespace Cocorra.Tests;

/// <summary>AN-039: when the Decision Center may call a change significant.</summary>
public sealed class DecisionCenterTests : IDisposable
{
    private readonly SqliteTestHost _host = new();

    public void Dispose() => _host.Dispose();

    private static readonly DateTimeOffset DecisionCenterNow = new(2026, 11, 11, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly DecisionCenterToday = CairoTime.DateOf(DecisionCenterNow.UtcDateTime);

    [Fact]
    public async Task DecisionCenter_WithoutBaseline_AssertsNothing()
    {
        var weekStart = CairoTime.StartOfWeek(DecisionCenterToday).AddDays(-7);

        using (var scope = _host.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.DailyPlatformMetrics.Add(new DailyPlatformMetrics
            {
                Date = weekStart, DistinctJoiningUsers = 40, DistinctSpeakingUsers = 10,
                DistinctActiveHosts = 3, RoomsGoneLive = 5, NewRegistrations = 20,
                VoiceVerificationsSubmitted = 10, VoiceVerificationsApproved = 8
            });
            await db.SaveChangesAsync();
        }

        var service = new DecisionCenterService(_host.Services, new FixedTimeProvider(DecisionCenterNow));
        var result = await service.GetDecisionCenterAsync();

        Assert.False(result.HasBaseline);
        Assert.NotNull(result.BaselineCaveat);

        // Unknown, not Stable. "Stable" is a finding; this is the absence of one, and a
        // dashboard that conflates them starts asserting things it cannot support.
        Assert.All(result.Signals, sig => Assert.Equal(SignalDirection.Unknown, sig.Direction));
        Assert.All(result.Signals, sig => Assert.False(sig.IsSignificant));

        // Values are still shown for reference.
        Assert.Contains(result.Signals, sig => sig.CurrentValue.HasValue);
    }

    [Fact]
    public async Task DecisionCenter_WithBaseline_FlagsOnlyMovesBeyondNormalVariation()
    {
        var thisWeek = CairoTime.StartOfWeek(DecisionCenterToday);

        using (var scope = _host.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            // Six stable prior weeks, then a collapse in the most recent complete week.
            var joiners = new[] { 100, 102, 98, 101, 99, 100, 20 };
            var attendance = new RoomAttendance(db);

            for (var i = 0; i < joiners.Length; i++)
            {
                var weekStart = thisWeek.AddDays(-7 * (joiners.Length - i));
                db.DailyPlatformMetrics.Add(new DailyPlatformMetrics
                {
                    Date = weekStart,
                    RoomsGoneLive = 10,
                    NewRegistrations = 30,
                    VoiceVerificationsSubmitted = 10,
                    VoiceVerificationsApproved = 8
                });

                var midweek = CairoTime.StartOfDayUtc(weekStart.AddDays(3));
                attendance.AddFullRoom(midweek, joiners[i], speakers: joiners[i] / 4);
                for (var host = 0; host < 4; host++)
                    attendance.AddRoom(midweek);
            }

            await db.SaveChangesAsync();
        }

        var result = await new DecisionCenterService(_host.Services, new FixedTimeProvider(DecisionCenterNow)).GetDecisionCenterAsync();

        Assert.True(result.HasBaseline);
        Assert.Null(result.BaselineCaveat);

        var wpu = result.Signals.Single(s => s.SignalKey == "weekly_participating_users");
        Assert.True(wpu.IsSignificant, "a drop from ~100 to 20 must clear the noise threshold");
        Assert.Equal(SignalDirection.Worsening, wpu.Direction);
        Assert.Equal(20, wpu.CurrentValue);
        Assert.Equal(MetricRegistry.WeeklyParticipatingUsers, wpu.MetricKey);
        Assert.False(string.IsNullOrWhiteSpace(wpu.DecisionSupported));

        // Flat signals must NOT be flagged. A detector that fires on everything is the
        // failure mode the baseline gate exists to prevent.
        var hosts = result.Signals.Single(s => s.SignalKey == "active_hosts");
        Assert.False(hosts.IsSignificant);
        Assert.Equal(SignalDirection.Stable, hosts.Direction);
        Assert.Equal(5, hosts.CurrentValue);
    }

    [Fact]
    public async Task DecisionCenter_EverySignalNamesAContractAndADecision()
    {
        var result = await new DecisionCenterService(_host.Services, new FixedTimeProvider(DecisionCenterNow)).GetDecisionCenterAsync();
        var registry = new MetricRegistry();

        // A signal nobody would act on does not belong on the page, and a signal whose
        // trust level cannot be looked up cannot be acted on responsibly.
        Assert.All(result.Signals, sig =>
        {
            Assert.NotNull(registry.GetContract(sig.MetricKey));
            Assert.False(string.IsNullOrWhiteSpace(sig.DecisionSupported));
        });
    }
}
