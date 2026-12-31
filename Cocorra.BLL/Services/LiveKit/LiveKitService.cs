using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
using Livekit.Server.Sdk.Dotnet;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Cocorra.BLL.Services.LiveKit;

public class LiveKitService : ILiveKitService
{
    internal static readonly TimeSpan MuteMicrophoneTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ServerApiTokenTtl = TimeSpan.FromMinutes(10);

    private readonly HttpClient _httpClient;
    private readonly LiveKitSettings _settings;
    private readonly ILogger<LiveKitService>? _logger;
    private readonly TimeProvider _timeProvider;

    public LiveKitService(
        HttpClient httpClient,
        IOptions<LiveKitSettings> settings,
        ILogger<LiveKitService>? logger = null,
        TimeProvider? timeProvider = null)
    {
        _httpClient = httpClient;
        _settings = settings.Value;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// LiveKit's server (Twirp) API is served over http(s) on the same host as the
    /// ws(s) media endpoint — translate the configured ServerUrl accordingly.
    /// </summary>
    private static string ToHttpHost(string serverUrl)
    {
        if (serverUrl.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
            return "https://" + serverUrl["wss://".Length..];
        if (serverUrl.StartsWith("ws://", StringComparison.OrdinalIgnoreCase))
            return "http://" + serverUrl["ws://".Length..];
        return serverUrl;
    }

    private static Uri ResolveBaseUri(string? serverUrl)
    {
        if (string.IsNullOrWhiteSpace(serverUrl))
        {
            throw new InvalidOperationException(
                "LiveKit ServerUrl is not configured. Expected an absolute ws://, wss://, http://, or https:// address.");
        }

        var trimmed = serverUrl.Trim();
        var httpHost = ToHttpHost(trimmed);
        if (!Uri.TryCreate(httpHost, UriKind.Absolute, out var parsed)
            || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrEmpty(parsed.Host))
        {
            throw new InvalidOperationException(
                $"LiveKit ServerUrl '{trimmed}' is invalid. Expected an absolute ws://, wss://, http://, or https:// address.");
        }

        if (!httpHost.EndsWith('/'))
            httpHost += "/";

        return new Uri(httpHost, UriKind.Absolute);
    }

    /// <inheritdoc />
    public string GenerateToken(Guid roomId, Guid userId, string participantName, bool canPublish)
    {
        var token = new AccessToken(_settings.ApiKey, _settings.ApiSecret)
            .WithIdentity(userId.ToString())
            .WithName(participantName)
            .WithGrants(new VideoGrants
            {
                RoomJoin = true,
                Room = roomId.ToString(),
                CanPublish = canPublish,
                CanSubscribe = true
            })
            // See LiveKitSettings.TokenTtlMinutes — this bounds reconnection, not session length.
            .WithTtl(TimeSpan.FromMinutes(Math.Max(1, _settings.TokenTtlMinutes)));

        var jwt = token.ToJwt();
        LogIssuedToken(jwt, roomId, userId, participantName);
        return jwt;
    }

    // ==========================================================================
    // TEMPORARY AUDIT LOGGING — remove once the stage/mic investigation is done.
    // Decodes the JWT that was actually issued and logs the real grant values,
    // so we log what the token contains rather than what we intended it to
    // contain. Never throws into the request path and never alters the token.
    // ==========================================================================
    private void LogIssuedToken(string jwt, Guid roomId, Guid userId, string participantName)
    {
        if (_logger is null) return;

        try
        {
            var parts = jwt.Split('.');
            if (parts.Length != 3) return;

            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(payload)));
            var root = doc.RootElement;
            var video = root.GetProperty("video");

            bool Grant(string name) =>
                video.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

            var exp = DateTimeOffset.FromUnixTimeSeconds(root.GetProperty("exp").GetInt64()).UtcDateTime;

            _logger.LogInformation(
                "[LIVEKIT-TOKEN-AUDIT] Room={Room} Identity={Identity} ParticipantName={ParticipantName} " +
                "RoomJoin={RoomJoin} CanPublish={CanPublish} CanSubscribe={CanSubscribe} CanPublishData={CanPublishData} " +
                "TokenExpirationUtc={Expiration} TtlMinutes={TtlMinutes} JwtLength={JwtLength} " +
                "ApiKeyLoaded={ApiKeyLoaded} ApiSecretLoaded={ApiSecretLoaded}",
                video.TryGetProperty("room", out var r) ? r.GetString() : "(none)",
                root.TryGetProperty("sub", out var s) ? s.GetString() : "(none)",
                root.TryGetProperty("name", out var n) ? n.GetString() : "(none)",
                Grant("roomJoin"),
                Grant("canPublish"),
                Grant("canSubscribe"),
                Grant("canPublishData"),
                exp.ToString("o"),
                Math.Round((exp - DateTime.UtcNow).TotalMinutes),
                jwt.Length,
                !string.IsNullOrWhiteSpace(_settings.ApiKey),
                !string.IsNullOrWhiteSpace(_settings.ApiSecret));

            if (!Grant("canPublish"))
            {
                _logger.LogWarning(
                    "[LIVEKIT-TOKEN-AUDIT] Issued a LISTEN-ONLY token (canPublish=false) for Identity={Identity} " +
                    "in Room={Room}. If this user is on stage, their mic will not work until " +
                    "UpdateStagePermissionAsync succeeds.",
                    userId, roomId);
            }
        }
        catch (Exception ex)
        {
            // Audit logging must never affect token issuance.
            _logger.LogDebug(ex, "[LIVEKIT-TOKEN-AUDIT] Failed to decode issued token for audit logging.");
        }
    }

    /// <inheritdoc />
    public async Task UpdateStagePermissionAsync(Guid roomId, Guid userId, bool canPublish)
    {
        try
        {
            var roomName = roomId.ToString();
            await SendTwirpAsync<UpdateParticipantRequest, ParticipantInfo>(
                "UpdateParticipant",
                new VideoGrants { RoomAdmin = true, Room = roomName },
                new UpdateParticipantRequest
                {
                    Room = roomName,
                    Identity = userId.ToString(),
                    Permission = new ParticipantPermission
                    {
                        CanPublish = canPublish,
                        CanSubscribe = true,
                        CanPublishData = true
                    }
                });

            // TEMPORARY AUDIT LOGGING — see LogIssuedToken.
            _logger?.LogInformation(
                "[LIVEKIT-PERM-AUDIT] UpdateParticipant OK. Room={Room} Identity={Identity} " +
                "CanPublish={CanPublish} CanSubscribe=true CanPublishData=true",
                roomId, userId, canPublish);
        }
        catch (Exception ex)
        {
            // TEMPORARY AUDIT LOGGING — log and rethrow so callers behave exactly as before.
            _logger?.LogError(ex,
                "[LIVEKIT-PERM-AUDIT] UpdateParticipant FAILED. Room={Room} Identity={Identity} " +
                "CanPublish={CanPublish}. The participant's publish permission was NOT changed on the media server.",
                roomId, userId, canPublish);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task CloseRoomAsync(Guid roomId)
    {
        try
        {
            await SendTwirpAsync<DeleteRoomRequest, DeleteRoomResponse>(
                "DeleteRoom",
                new VideoGrants { RoomCreate = true },
                new DeleteRoomRequest { Room = roomId.ToString() });

            _logger?.LogInformation(
                "[LIVEKIT] DeleteRoom OK. Room={Room} — all media connections terminated.", roomId);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex,
                "[LIVEKIT] DeleteRoom FAILED. Room={Room}. The room is ended in the database but " +
                "participants may still be connected to the audio bridge.", roomId);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<bool> EnsureRoomExistsAsync(Guid roomId, TimeSpan emptyTimeout)
    {
        try
        {
            // CreateRoom is idempotent on LiveKit's side: called for a room that already
            // exists it returns the existing one rather than erroring, so this is safe to call
            // on any go-live path including a retry.
            await SendTwirpAsync<CreateRoomRequest, global::Livekit.Server.Sdk.Dotnet.Room>(
                "CreateRoom",
                new VideoGrants { RoomCreate = true },
                new CreateRoomRequest
                {
                    Name = roomId.ToString(),
                    // Guards the reap-while-quiet failure mode. LiveKit's own default is five
                    // minutes, which a room would hit during any lull before its first join —
                    // with auto_create off that would leave the host unable to enter their own room.
                    EmptyTimeout = (uint)Math.Max(60, emptyTimeout.TotalSeconds)
                });

            _logger?.LogInformation(
                "[LIVEKIT] CreateRoom OK. Room={Room} EmptyTimeoutSeconds={EmptyTimeout}",
                roomId, (uint)emptyTimeout.TotalSeconds);

            return true;
        }
        catch (Exception ex)
        {
            // Swallowed by contract. While auto_create is on, auto-creation still covers the
            // join, so failing the host's go-live over this would be a self-inflicted outage.
            // Before auto_create is turned off, this log line is the signal to watch: it means
            // rooms are relying on auto-creation, and flipping the flag would break them.
            _logger?.LogError(ex,
                "[LIVEKIT] CreateRoom FAILED. Room={Room}. Falling back to auto_create. " +
                "If auto_create is disabled on the media server, joins to this room will be refused.",
                roomId);

            return false;
        }
    }

    /// <inheritdoc />
    public async Task RemoveParticipantAsync(Guid roomId, Guid userId)
    {
        try
        {
            var roomName = roomId.ToString();
            await SendTwirpAsync<RoomParticipantIdentity, RemoveParticipantResponse>(
                "RemoveParticipant",
                new VideoGrants { RoomAdmin = true, Room = roomName },
                new RoomParticipantIdentity
                {
                    Room = roomName,
                    Identity = userId.ToString()
                });

            _logger?.LogInformation(
                "[LIVEKIT] RemoveParticipant OK. Room={Room} Identity={Identity}", roomId, userId);
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex,
                "[LIVEKIT] RemoveParticipant FAILED. Room={Room} Identity={Identity}. " +
                "They may still be connected to the audio bridge.", roomId, userId);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task MuteParticipantMicrophoneAsync(Guid roomId, Guid userId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        using var timeoutCts = new CancellationTokenSource(MuteMicrophoneTimeout, _timeProvider);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        var callCt = linkedCts.Token;

        try
        {
            var participant = await GetParticipantOrNullAsync(roomId, userId, callCt);
            if (participant?.Tracks is null || participant.Tracks.Count == 0)
                return;

            foreach (var track in participant.Tracks)
            {
                if (track.Muted || !IsMicrophoneTrack(track))
                    continue;

                await MuteTrackIfPresentAsync(roomId, userId, track.Sid, callCt);
            }
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && (timeoutCts.IsCancellationRequested || ex.InnerException is TimeoutException))
        {
            _logger?.LogWarning(ex,
                "[LIVEKIT] MuteParticipantMicrophone timed out after {TimeoutSeconds}s. Room={Room} Identity={Identity}",
                MuteMicrophoneTimeout.TotalSeconds, roomId, userId);
            throw new TimeoutException(
                $"Muting microphone for user {userId} in room {roomId} timed out after {MuteMicrophoneTimeout.TotalSeconds:0.#}s.",
                ex);
        }
    }

    private async Task<ParticipantInfo?> GetParticipantOrNullAsync(Guid roomId, Guid userId, CancellationToken ct)
    {
        try
        {
            var roomName = roomId.ToString();
            return await SendTwirpAsync<RoomParticipantIdentity, ParticipantInfo>(
                "GetParticipant",
                new VideoGrants { RoomAdmin = true, Room = roomName },
                new RoomParticipantIdentity
                {
                    Room = roomName,
                    Identity = userId.ToString()
                },
                ct);
        }
        catch (Exception ex) when (IsNotFound(ex))
        {
            _logger?.LogDebug(
                "[LIVEKIT] GetParticipant returned not found while muting microphone. Room={Room} Identity={Identity}",
                roomId, userId);
            return null;
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested || ex.InnerException is TimeoutException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex,
                "[LIVEKIT] GetParticipant FAILED while muting microphone. Room={Room} Identity={Identity}",
                roomId, userId);
            throw;
        }
    }

    private async Task MuteTrackIfPresentAsync(Guid roomId, Guid userId, string trackSid, CancellationToken ct)
    {
        try
        {
            var roomName = roomId.ToString();
            await SendTwirpAsync<MuteRoomTrackRequest, MuteRoomTrackResponse>(
                "MutePublishedTrack",
                new VideoGrants { RoomAdmin = true, Room = roomName },
                new MuteRoomTrackRequest
                {
                    Room = roomName,
                    Identity = userId.ToString(),
                    TrackSid = trackSid,
                    Muted = true
                },
                ct);

            _logger?.LogInformation(
                "[LIVEKIT] MutePublishedTrack OK. Room={Room} Identity={Identity} TrackSid={TrackSid}",
                roomId, userId, trackSid);
        }
        catch (Exception ex) when (IsNotFound(ex))
        {
            _logger?.LogDebug(
                "[LIVEKIT] MutePublishedTrack returned not found. Room={Room} Identity={Identity} TrackSid={TrackSid}",
                roomId, userId, trackSid);
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested || ex.InnerException is TimeoutException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex,
                "[LIVEKIT] MutePublishedTrack FAILED. Room={Room} Identity={Identity} TrackSid={TrackSid}",
                roomId, userId, trackSid);
            throw;
        }
    }

    // RoomServiceClient mutates HttpClient.DefaultRequestHeaders.Authorization per call and
    // accepts no CancellationToken, which corrupts room-scoped JWTs under concurrent requests
    // and prevents per-call timeouts. Sending per-request HttpRequestMessage instances keeps
    // one pooled HttpClient safe for parallel use across rooms.
    private async Task<TResponse> SendTwirpAsync<TRequest, TResponse>(
        string method,
        VideoGrants grants,
        TRequest payload,
        CancellationToken ct = default)
        where TRequest : IMessage
        where TResponse : IMessage<TResponse>, new()
    {
        var baseUri = ResolveBaseUri(_settings.ServerUrl);

        var jwt = new AccessToken(_settings.ApiKey, _settings.ApiSecret)
            .WithGrants(grants)
            .WithTtl(ServerApiTokenTtl)
            .ToJwt();

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(baseUri, $"twirp/livekit.RoomService/{method}"))
        {
            Content = new ByteArrayContent(payload.ToByteArray())
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/protobuf");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        request.Headers.UserAgent.ParseAdd("LivekitServerSdkDotnet");

        using var response = await _httpClient.SendAsync(request, ct);
        var bytes = await response.Content.ReadAsByteArrayAsync(ct);

        if (!response.IsSuccessStatusCode)
            throw CreateTwirpOrHttpException(response.StatusCode, bytes);

        var result = new TResponse();
        result.MergeFrom(bytes);
        return result;
    }

    private static Exception CreateTwirpOrHttpException(HttpStatusCode statusCode, byte[] bodyBytes)
    {
        if (bodyBytes.Length > 0)
        {
            try
            {
                using var doc = JsonDocument.Parse(bodyBytes);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object
                    && root.TryGetProperty("code", out var codeProp)
                    && codeProp.ValueKind == JsonValueKind.String
                    && codeProp.GetString() is { Length: > 0 } rawCode
                    && char.IsLetter(rawCode[0])
                    && Enum.TryParse<global::Twirp.ErrorCode>(rawCode, ignoreCase: true, out var errorCode)
                    && Enum.IsDefined(errorCode))
                {
                    var message = root.TryGetProperty("msg", out var msgProp) && msgProp.ValueKind == JsonValueKind.String
                        ? msgProp.GetString() ?? string.Empty
                        : string.Empty;
                    return new global::Twirp.Exception(errorCode, message);
                }
            }
            catch (JsonException)
            {
            }
        }

        return new HttpRequestException(
            $"LiveKit server returned HTTP {(int)statusCode} ({statusCode}).",
            null,
            statusCode);
    }

    private static bool IsMicrophoneTrack(TrackInfo track) =>
        !string.IsNullOrEmpty(track.Sid)
        && (track.Source == TrackSource.Microphone
            || (track.Type == TrackType.Audio && track.Source == TrackSource.Unknown));

    private static bool IsNotFound(Exception ex) =>
        ex is global::Twirp.Exception { Type: global::Twirp.ErrorCode.Not_Found };
}
