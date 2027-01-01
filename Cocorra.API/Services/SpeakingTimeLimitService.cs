using Cocorra.API.Hubs;
using Cocorra.BLL.Services.EventTracking;
using Cocorra.BLL.Services.LiveKit;
using Cocorra.BLL.Services.RoomService;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.RoomRepository;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;

namespace Cocorra.API.Services;

public readonly record struct SpeakingTimeUsage(
    int DefaultSpeakerDurationMinutes,
    int ExtraMinutesGranted,
    double TotalSpokenSeconds,
    DateTime? ActiveUnmutedSinceUtc);

public readonly record struct SpeakingTimeSnapshot(
    int AllowedSeconds,
    double RunningSegmentSeconds,
    double EffectiveSpokenSeconds,
    double RemainingSeconds)
{
    public bool IsExhausted => RemainingSeconds <= 0;
}

public static class SpeakingTimeCalculator
{
    public static SpeakingTimeSnapshot Evaluate(SpeakingTimeUsage usage, DateTime nowUtc)
    {
        var allowedSeconds = (usage.DefaultSpeakerDurationMinutes + usage.ExtraMinutesGranted) * 60;
        var runningSeconds = CalculateRunningSegmentSeconds(usage.ActiveUnmutedSinceUtc, nowUtc);
        var effectiveSpokenSeconds = usage.TotalSpokenSeconds + runningSeconds;
        var remainingSeconds = allowedSeconds - effectiveSpokenSeconds;

        return new SpeakingTimeSnapshot(
            allowedSeconds,
            runningSeconds,
            effectiveSpokenSeconds,
            remainingSeconds);
    }

    private static double CalculateRunningSegmentSeconds(DateTime? activeUnmutedSinceUtc, DateTime nowUtc)
    {
        if (!activeUnmutedSinceUtc.HasValue)
            return 0;

        var elapsed = (nowUtc - activeUnmutedSinceUtc.Value).TotalSeconds;
        return elapsed > 0 ? elapsed : 0;
    }
}

internal static class ExhaustedSpeakerTurnPayload
{
    public static object MicStatusChanged(Guid userId, string displayName) => new
    {
        UserId = userId,
        IsMuted = true,
        Name = displayName,
        RemainingSeconds = 0
    };

    public static void TrackMicDeactivated(
        IEventTracker eventTracker,
        Guid roomId,
        Guid userId,
        double segmentSeconds)
    {
        if (!eventTracker.HighFrequencyEventsEnabled)
            return;

        eventTracker.Track(EventTypes.MicDeactivated, userId, new
        {
            roomId,
            segmentSeconds = Math.Round(segmentSeconds, 2),
            reason = "time_exhausted",
            wasInitialHostMic = false
        });
    }
}

public class SpeakingTimeLimitService : BackgroundService
{
    public const int MaxConcurrentMediaMutes = 4;
    public static readonly TimeSpan MediaMutePartTimeout = TimeSpan.FromSeconds(4);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IHubContext<RoomHub> _hubContext;
    private readonly ILogger<SpeakingTimeLimitService> _logger;
    private readonly RoomLifecycleSettings _settings;
    private readonly TimeProvider _timeProvider;
    private int _mediaMuteRotationOffset;

    public SpeakingTimeLimitService(
        IServiceScopeFactory scopeFactory,
        IHubContext<RoomHub> hubContext,
        ILogger<SpeakingTimeLimitService> logger,
        IOptions<RoomLifecycleSettings>? settings = null,
        TimeProvider? timeProvider = null)
    {
        _scopeFactory = scopeFactory;
        _hubContext = hubContext;
        _logger = logger;
        _settings = settings?.Value ?? new RoomLifecycleSettings();
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(1, _settings.SpeakingTimeSweepIntervalSeconds));

        _logger.LogInformation(
            "SpeakingTimeLimitService started. Swept every {IntervalSeconds}s.",
            interval.TotalSeconds);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await SweepAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "SpeakingTimeLimitService: sweep failed; will retry next interval.");
            }

            try
            {
                await Task.Delay(interval, _timeProvider, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
        }
    }

    public async Task<int> SweepAsync(CancellationToken ct = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var roomRepo = scope.ServiceProvider.GetRequiredService<IRoomRepository>();
        var eventTracker = scope.ServiceProvider.GetRequiredService<IEventTracker>();

        var endedCount = await RunTurnEndPartAsync(roomRepo, eventTracker, ct);

        if (!ct.IsCancellationRequested)
            await RunMediaMutePartAsync(roomRepo, scope.ServiceProvider, ct);

        return endedCount;
    }

    private async Task<int> RunTurnEndPartAsync(
        IRoomRepository roomRepo,
        IEventTracker eventTracker,
        CancellationToken ct)
    {
        List<ActiveSpeakerTurnRow> activeSpeakers;
        try
        {
            activeSpeakers = await roomRepo.GetActiveUnmutedStageSpeakersAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SpeakingTimeLimitService: failed to load active unmuted speakers; continuing to media mute sweep.");
            return 0;
        }

        var endedCount = 0;

        foreach (var speaker in activeSpeakers)
        {
            if (ct.IsCancellationRequested)
                break;

            var snapshot = SpeakingTimeCalculator.Evaluate(
                new SpeakingTimeUsage(
                    speaker.DefaultSpeakerDurationMinutes,
                    speaker.ExtraMinutesGranted,
                    speaker.TotalSpokenSeconds,
                    speaker.LastUnmutedAt),
                _timeProvider.GetUtcNow().UtcDateTime);

            if (!snapshot.IsExhausted)
                continue;

            if (await TryEndSpeakerTurnAsync(roomRepo, eventTracker, speaker, snapshot, ct))
                endedCount++;
        }

        return endedCount;
    }

    private async Task<bool> TryEndSpeakerTurnAsync(
        IRoomRepository roomRepo,
        IEventTracker eventTracker,
        ActiveSpeakerTurnRow speaker,
        SpeakingTimeSnapshot snapshot,
        CancellationToken ct)
    {
        var updated = await TryCommitTurnEndAsync(roomRepo, speaker, snapshot.RunningSegmentSeconds, ct);
        if (!updated)
            return false;

        // Commit already succeeded; shutdown must not skip notifying clients or recording analytics.
        await BroadcastMicMutedAsync(speaker);
        TrackMicDeactivated(eventTracker, speaker, snapshot.RunningSegmentSeconds);

        _logger.LogInformation(
            "SpeakingTimeLimitService: ended speaking turn for user {UserId} in room {RoomId} after {SpokenSeconds:F1}s.",
            speaker.UserId, speaker.RoomId, snapshot.EffectiveSpokenSeconds);

        return true;
    }

    private async Task<bool> TryCommitTurnEndAsync(
        IRoomRepository roomRepo,
        ActiveSpeakerTurnRow speaker,
        double runningSegmentSeconds,
        CancellationToken ct)
    {
        try
        {
            return await roomRepo.TryEndExhaustedSpeakerTurnAsync(
                new EndSpeakerTurnRequest(
                    speaker.RoomId,
                    speaker.UserId,
                    speaker.LastUnmutedAt,
                    speaker.ExtraMinutesGranted,
                    runningSegmentSeconds),
                ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "SpeakingTimeLimitService: failed to end turn in database for user {UserId} in room {RoomId}.",
                speaker.UserId, speaker.RoomId);
            return false;
        }
    }

    private async Task RunMediaMutePartAsync(
        IRoomRepository roomRepo,
        IServiceProvider services,
        CancellationToken stoppingToken)
    {
        List<ExhaustedMutedSpeakerRow> exhaustedSpeakers;
        try
        {
            exhaustedSpeakers = await roomRepo.GetExhaustedMutedStageSpeakersAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SpeakingTimeLimitService: failed to load exhausted muted speakers for media mute.");
            return;
        }

        if (exhaustedSpeakers.Count == 0)
            return;

        ILiveKitService liveKitService;
        try
        {
            liveKitService = services.GetRequiredService<ILiveKitService>();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SpeakingTimeLimitService: failed to resolve ILiveKitService for media mute sweep.");
            return;
        }

        var orderedTargets = OrderWithRotation(exhaustedSpeakers);
        var attempted = await MuteTargetsBoundedAsync(liveKitService, orderedTargets, stoppingToken);
        AdvanceRotation(orderedTargets.Count, attempted);
    }

    private async Task<int> MuteTargetsBoundedAsync(
        ILiveKitService liveKitService,
        IReadOnlyList<ExhaustedMutedSpeakerRow> orderedTargets,
        CancellationToken stoppingToken)
    {
        using var budgetCts = new CancellationTokenSource(MediaMutePartTimeout, _timeProvider);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, budgetCts.Token);
        var workToken = linkedCts.Token;

        var nextIndex = -1;
        var workerCount = Math.Min(MaxConcurrentMediaMutes, orderedTargets.Count);
        var workers = new Task[workerCount];

        for (var i = 0; i < workerCount; i++)
        {
            workers[i] = RunMediaMuteWorkerAsync(
                liveKitService,
                orderedTargets,
                () => Interlocked.Increment(ref nextIndex),
                workToken);
        }

        try
        {
            await Task.WhenAll(workers).WaitAsync(workToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning(
                "SpeakingTimeLimitService: media mute sweep reached its {BudgetSeconds}s limit.",
                MediaMutePartTimeout.TotalSeconds);
        }

        return Math.Min(orderedTargets.Count, Volatile.Read(ref nextIndex) + 1);
    }

    private async Task RunMediaMuteWorkerAsync(
        ILiveKitService liveKitService,
        IReadOnlyList<ExhaustedMutedSpeakerRow> orderedTargets,
        Func<int> claimNextIndex,
        CancellationToken workToken)
    {
        while (!workToken.IsCancellationRequested)
        {
            var index = claimNextIndex();
            if (index >= orderedTargets.Count)
                return;

            var target = orderedTargets[index];
            try
            {
                await liveKitService.MuteParticipantMicrophoneAsync(target.RoomId, target.UserId, workToken);
            }
            catch (OperationCanceledException) when (workToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "SpeakingTimeLimitService: failed to mute exhausted speaker {UserId} in room {RoomId} on LiveKit.",
                    target.UserId, target.RoomId);
            }
        }
    }

    private IReadOnlyList<ExhaustedMutedSpeakerRow> OrderWithRotation(List<ExhaustedMutedSpeakerRow> speakers)
    {
        if (speakers.Count <= 1)
            return speakers;

        speakers.Sort(static (a, b) =>
        {
            var byRoom = a.RoomId.CompareTo(b.RoomId);
            return byRoom != 0 ? byRoom : a.UserId.CompareTo(b.UserId);
        });

        var offset = (int)((uint)Volatile.Read(ref _mediaMuteRotationOffset) % (uint)speakers.Count);
        if (offset == 0)
            return speakers;

        var rotated = new ExhaustedMutedSpeakerRow[speakers.Count];
        var tailLength = speakers.Count - offset;
        speakers.CopyTo(offset, rotated, 0, tailLength);
        speakers.CopyTo(0, rotated, tailLength, offset);
        return rotated;
    }

    private void AdvanceRotation(int totalCount, int attemptedCount)
    {
        if (totalCount <= 1)
            return;

        var step = attemptedCount > 0 && attemptedCount < totalCount ? attemptedCount : 1;
        Interlocked.Add(ref _mediaMuteRotationOffset, step);
    }

    private async Task BroadcastMicMutedAsync(ActiveSpeakerTurnRow speaker)
    {
        try
        {
            await _hubContext.Clients.Group(speaker.RoomId.ToString()).SendAsync(
                "MicStatusChanged",
                ExhaustedSpeakerTurnPayload.MicStatusChanged(speaker.UserId, ResolveDisplayName(speaker)),
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "SpeakingTimeLimitService: failed to broadcast MicStatusChanged for user {UserId} in room {RoomId}.",
                speaker.UserId, speaker.RoomId);
        }
    }

    private void TrackMicDeactivated(
        IEventTracker eventTracker,
        ActiveSpeakerTurnRow speaker,
        double segmentSeconds)
    {
        try
        {
            ExhaustedSpeakerTurnPayload.TrackMicDeactivated(
                eventTracker, speaker.RoomId, speaker.UserId, segmentSeconds);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "SpeakingTimeLimitService: failed to track MicDeactivated for user {UserId} in room {RoomId}.",
                speaker.UserId, speaker.RoomId);
        }
    }

    private static string ResolveDisplayName(ActiveSpeakerTurnRow speaker)
    {
        var fullName = $"{speaker.FirstName} {speaker.LastName}".Trim();
        if (!string.IsNullOrWhiteSpace(fullName)) return fullName;
        if (!string.IsNullOrWhiteSpace(speaker.UserName)) return speaker.UserName.Trim();
        if (!string.IsNullOrWhiteSpace(speaker.Email)) return speaker.Email.Trim();
        return "User";
    }
}
