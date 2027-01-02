using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Cocorra.BLL.Services.LiveKit;
using Google.Protobuf;
using Livekit.Server.Sdk.Dotnet;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Cocorra.Tests;

public partial class LiveKitServiceTests
{
    private readonly LiveKitSettings _settings = new()
    {
        ServerUrl = "wss://test.livekit.dev",
        ApiKey = "test_mock_api_key_12345",
        ApiSecret = "test_mock_api_secret_must_be_at_least_32_bytes_long!"
    };

    private ILiveKitService CreateService(
        HttpClient? httpClient = null,
        TimeProvider? timeProvider = null,
        ILogger<LiveKitService>? logger = null,
        LiveKitSettings? settings = null) =>
        new LiveKitService(httpClient ?? new HttpClient(), Options.Create(settings ?? _settings), logger, timeProvider);

    [Fact]
    public void GenerateToken_ReturnsNonEmptyJwt()
    {
        using var httpClient = new HttpClient();
        var service = CreateService(httpClient);
        var roomId = Guid.NewGuid();
        var userId = Guid.NewGuid();

        var token = service.GenerateToken(roomId, userId, "Test User", true);

        Assert.False(string.IsNullOrWhiteSpace(token));
    }

    [Fact]
    public void GenerateToken_ReturnsValidJwtFormat()
    {
        using var httpClient = new HttpClient();
        var service = CreateService(httpClient);
        var roomId = Guid.NewGuid();
        var userId = Guid.NewGuid();

        var token = service.GenerateToken(roomId, userId, "Test User", true);

        var segments = token.Split('.');
        Assert.Equal(3, segments.Length);
    }

    [Fact]
    public void GenerateToken_ContainsCorrectIdentityClaim()
    {
        using var httpClient = new HttpClient();
        var service = CreateService(httpClient);
        var roomId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var displayName = "Kareem Ahmed";

        var token = service.GenerateToken(roomId, userId, displayName, true);

        var handler = new JwtSecurityTokenHandler();
        var jwt = handler.ReadJwtToken(token);
        Assert.Equal(userId.ToString(), jwt.Subject);
    }

    [Fact]
    public void GenerateToken_ContainsRoomInGrants()
    {
        using var httpClient = new HttpClient();
        var service = CreateService(httpClient);
        var roomId = Guid.NewGuid();
        var userId = Guid.NewGuid();

        var token = service.GenerateToken(roomId, userId, "Test User", true);

        var handler = new JwtSecurityTokenHandler();
        var jwt = handler.ReadJwtToken(token);

        var videoClaim = jwt.Claims.FirstOrDefault(c => c.Type == "video");
        Assert.NotNull(videoClaim);
        Assert.Contains(roomId.ToString(), videoClaim.Value);
    }

    [Fact]
    public void GenerateToken_HasFutureExpiration()
    {
        using var httpClient = new HttpClient();
        var service = CreateService(httpClient);

        var token = service.GenerateToken(Guid.NewGuid(), Guid.NewGuid(), "Test", true);

        var handler = new JwtSecurityTokenHandler();
        var jwt = handler.ReadJwtToken(token);

        Assert.True(jwt.ValidTo > DateTime.UtcNow, "Token should expire in the future.");
    }

    [Fact]
    public void GenerateToken_ExpiresWithinExpectedTtl()
    {
        using var httpClient = new HttpClient();
        var service = CreateService(httpClient);

        var token = service.GenerateToken(Guid.NewGuid(), Guid.NewGuid(), "Test", true);

        var handler = new JwtSecurityTokenHandler();
        var jwt = handler.ReadJwtToken(token);

        var ttl = jwt.ValidTo - DateTime.UtcNow;
        Assert.InRange(ttl.TotalHours, 3.9, 4.1);
    }

    [Fact]
    public void GenerateToken_DifferentInputs_ProduceDifferentTokens()
    {
        using var httpClient = new HttpClient();
        var service = CreateService(httpClient);
        var roomId = Guid.NewGuid();
        var user1 = Guid.NewGuid();
        var user2 = Guid.NewGuid();

        var token1 = service.GenerateToken(roomId, user1, "User One", true);
        var token2 = service.GenerateToken(roomId, user2, "User Two", true);

        Assert.NotEqual(token1, token2);
    }

    [Fact]
    public void GenerateToken_SameInputs_SameRoom()
    {
        using var httpClient = new HttpClient();
        var service = CreateService(httpClient);
        var roomId = Guid.NewGuid();
        var userId = Guid.NewGuid();

        var token1 = service.GenerateToken(roomId, userId, "Same User", true);
        var token2 = service.GenerateToken(roomId, userId, "Same User", true);

        var handler = new JwtSecurityTokenHandler();
        var jwt1 = handler.ReadJwtToken(token1);
        var jwt2 = handler.ReadJwtToken(token2);

        Assert.Equal(jwt1.Subject, jwt2.Subject);
    }

    [Fact]
    public void GenerateToken_IssuerMatchesApiKey()
    {
        using var httpClient = new HttpClient();
        var service = CreateService(httpClient);

        var token = service.GenerateToken(Guid.NewGuid(), Guid.NewGuid(), "Test", true);

        var handler = new JwtSecurityTokenHandler();
        var jwt = handler.ReadJwtToken(token);

        Assert.Equal(_settings.ApiKey, jwt.Issuer);
    }

    [Fact]
    public void GenerateToken_CanPublishTrue_GrantsPublishInVideoClaim()
    {
        using var httpClient = new HttpClient();
        var service = CreateService(httpClient);

        var token = service.GenerateToken(Guid.NewGuid(), Guid.NewGuid(), "Host", true);

        var handler = new JwtSecurityTokenHandler();
        var jwt = handler.ReadJwtToken(token);
        var videoClaim = jwt.Claims.First(c => c.Type == "video");
        Assert.Contains("\"canPublish\":true", videoClaim.Value);
    }

    [Fact]
    public void GenerateToken_CanPublishFalse_DeniesPublishInVideoClaim()
    {
        using var httpClient = new HttpClient();
        var service = CreateService(httpClient);

        var token = service.GenerateToken(Guid.NewGuid(), Guid.NewGuid(), "Audience", false);

        var handler = new JwtSecurityTokenHandler();
        var jwt = handler.ReadJwtToken(token);
        var videoClaim = jwt.Claims.First(c => c.Type == "video");
        Assert.Contains("\"canPublish\":false", videoClaim.Value);
    }

    [Theory]
    [InlineData("wss://test.livekit.dev", "https://test.livekit.dev/twirp/livekit.RoomService/DeleteRoom")]
    [InlineData("ws://test.livekit.dev:7880", "http://test.livekit.dev:7880/twirp/livekit.RoomService/DeleteRoom")]
    [InlineData("https://test.livekit.dev/", "https://test.livekit.dev/twirp/livekit.RoomService/DeleteRoom")]
    [InlineData("http://test.livekit.dev", "http://test.livekit.dev/twirp/livekit.RoomService/DeleteRoom")]
    [InlineData("  wss://test.livekit.dev  ", "https://test.livekit.dev/twirp/livekit.RoomService/DeleteRoom")]
    [InlineData("\t http://test.livekit.dev:7880 \r\n", "http://test.livekit.dev:7880/twirp/livekit.RoomService/DeleteRoom")]
    public async Task ServerUrl_ValidSchemesAndPaddedAddresses_ResolveExpectedTwirpUri(
        string serverUrl,
        string expectedUri)
    {
        Uri? capturedUri = null;
        using var handler = new StubHttpMessageHandler((request, _) =>
        {
            capturedUri = request.RequestUri;
            return Task.FromResult(ProtobufResponse(new DeleteRoomResponse()));
        });
        var settings = new LiveKitSettings
        {
            ServerUrl = serverUrl,
            ApiKey = _settings.ApiKey,
            ApiSecret = _settings.ApiSecret
        };
        using var httpClient = new HttpClient(handler);
        var service = CreateService(httpClient, settings: settings);

        await service.CloseRoomAsync(Guid.NewGuid());

        Assert.Equal(expectedUri, capturedUri?.AbsoluteUri);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("/relative/livekit")]
    [InlineData("test.livekit.dev:7880")]
    [InlineData("ftp://test.livekit.dev")]
    [InlineData("wss://")]
    public async Task ServerUrl_EmptyBlankRelativeOrInvalid_DoesNotThrowInConstructor_ThrowsInvalidOperationOnSend(
        string serverUrl)
    {
        var httpCalls = 0;
        using var handler = new StubHttpMessageHandler((_, _) =>
        {
            httpCalls++;
            return Task.FromResult(ProtobufResponse(new ParticipantInfo()));
        });
        var settings = new LiveKitSettings
        {
            ServerUrl = serverUrl,
            ApiKey = _settings.ApiKey,
            ApiSecret = _settings.ApiSecret
        };
        using var httpClient = new HttpClient(handler);

        var service = CreateService(httpClient, settings: settings);

        var token = service.GenerateToken(Guid.NewGuid(), Guid.NewGuid(), "User", canPublish: true);
        Assert.False(string.IsNullOrWhiteSpace(token));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.MuteParticipantMicrophoneAsync(Guid.NewGuid(), Guid.NewGuid()));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CloseRoomAsync(Guid.NewGuid()));
        Assert.Equal(0, httpCalls);
    }

    [Fact]
    public async Task AddHttpClient_WithRemoveAllLoggers_SuppressesDefaultHttpClientInfoLogs()
    {
        var observedTimeout = TimeSpan.Zero;
        var logCollector = new RecordingLoggerProvider();
        using var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(ProtobufResponse(new DeleteRoomResponse())));

        var services = new ServiceCollection();
        services.AddLogging(b =>
        {
            b.ClearProviders();
            b.SetMinimumLevel(LogLevel.Trace);
            b.AddProvider(logCollector);
        });
        services.Configure<LiveKitSettings>(o =>
        {
            o.ServerUrl = _settings.ServerUrl;
            o.ApiKey = _settings.ApiKey;
            o.ApiSecret = _settings.ApiSecret;
        });
        services.AddHttpClient<ILiveKitService, LiveKitService>(c =>
        {
            c.Timeout = TimeSpan.FromSeconds(10);
            observedTimeout = c.Timeout;
        })
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => handler);

        using var provider = services.BuildServiceProvider();
        var liveKit = provider.GetRequiredService<ILiveKitService>();
        await liveKit.CloseRoomAsync(Guid.NewGuid());

        Assert.Equal(TimeSpan.FromSeconds(10), observedTimeout);
        Assert.DoesNotContain(
            logCollector.Entries,
            e => e.Category.StartsWith("System.Net.Http.HttpClient", StringComparison.Ordinal));
    }

    // ===================================================================
    // MuteParticipantMicrophoneAsync Tests
    // ===================================================================

    [Fact]
    public async Task MuteParticipantMicrophoneAsync_MutesOnlyUnmutedMicrophoneTrack_WithoutRevokingPublish()
    {
        var roomId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var calls = new List<(string Path, byte[] Body)>();

        using var handler = new StubHttpMessageHandler(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = await request.Content!.ReadAsByteArrayAsync(ct);
            calls.Add((path, body));

            if (path.EndsWith("/GetParticipant", StringComparison.Ordinal))
            {
                var info = new ParticipantInfo
                {
                    Identity = userId.ToString(),
                    Tracks =
                    {
                        new TrackInfo { Sid = "TR_CAM", Type = TrackType.Video, Source = TrackSource.Camera, Muted = false },
                        new TrackInfo { Sid = "TR_SCREEN_AUD", Type = TrackType.Audio, Source = TrackSource.ScreenShareAudio, Muted = false },
                        new TrackInfo { Sid = "TR_MIC_MUTED", Type = TrackType.Audio, Source = TrackSource.Microphone, Muted = true },
                        new TrackInfo { Sid = "TR_MIC_LIVE", Type = TrackType.Audio, Source = TrackSource.Microphone, Muted = false }
                    }
                };
                return ProtobufResponse(info);
            }

            if (path.EndsWith("/MutePublishedTrack", StringComparison.Ordinal))
            {
                return ProtobufResponse(new MuteRoomTrackResponse
                {
                    Track = new TrackInfo { Sid = "TR_MIC_LIVE", Muted = true }
                });
            }

            throw new InvalidOperationException($"Unexpected LiveKit RPC: {path}");
        });

        using var httpClient = new HttpClient(handler);
        var service = CreateService(httpClient);

        await service.MuteParticipantMicrophoneAsync(roomId, userId);

        Assert.Equal(2, calls.Count);
        Assert.EndsWith("/GetParticipant", calls[0].Path);
        var getReq = RoomParticipantIdentity.Parser.ParseFrom(calls[0].Body);
        Assert.Equal(roomId.ToString(), getReq.Room);
        Assert.Equal(userId.ToString(), getReq.Identity);

        Assert.EndsWith("/MutePublishedTrack", calls[1].Path);
        var muteReq = MuteRoomTrackRequest.Parser.ParseFrom(calls[1].Body);
        Assert.Equal(roomId.ToString(), muteReq.Room);
        Assert.Equal(userId.ToString(), muteReq.Identity);
        Assert.Equal("TR_MIC_LIVE", muteReq.TrackSid);
        Assert.True(muteReq.Muted);
    }

    [Fact]
    public async Task MuteParticipantMicrophoneAsync_MutesAudioTrackWithUnknownSource()
    {
        var roomId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        MuteRoomTrackRequest? capturedMute = null;

        using var handler = new StubHttpMessageHandler(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = await request.Content!.ReadAsByteArrayAsync(ct);

            if (path.EndsWith("/GetParticipant", StringComparison.Ordinal))
            {
                return ProtobufResponse(new ParticipantInfo
                {
                    Identity = userId.ToString(),
                    Tracks =
                    {
                        new TrackInfo { Sid = "TR_AUDIO_UNKNOWN", Type = TrackType.Audio, Source = TrackSource.Unknown, Muted = false }
                    }
                });
            }

            if (path.EndsWith("/MutePublishedTrack", StringComparison.Ordinal))
            {
                capturedMute = MuteRoomTrackRequest.Parser.ParseFrom(body);
                return ProtobufResponse(new MuteRoomTrackResponse());
            }

            throw new InvalidOperationException($"Unexpected LiveKit RPC: {path}");
        });

        using var httpClient = new HttpClient(handler);
        var service = CreateService(httpClient);

        await service.MuteParticipantMicrophoneAsync(roomId, userId);

        Assert.NotNull(capturedMute);
        Assert.Equal("TR_AUDIO_UNKNOWN", capturedMute!.TrackSid);
        Assert.True(capturedMute.Muted);
    }

    [Fact]
    public async Task MuteParticipantMicrophoneAsync_NoTracks_DoesNotCallMutePublishedTrack()
    {
        var calls = new List<string>();

        using var handler = new StubHttpMessageHandler((request, _) =>
        {
            calls.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(ProtobufResponse(new ParticipantInfo()));
        });

        using var httpClient = new HttpClient(handler);
        var service = CreateService(httpClient);

        await service.MuteParticipantMicrophoneAsync(Guid.NewGuid(), Guid.NewGuid());

        Assert.Single(calls);
        Assert.EndsWith("/GetParticipant", calls[0]);
    }

    [Fact]
    public async Task MuteParticipantMicrophoneAsync_ParticipantNotFound_ReturnsWithoutError()
    {
        var logger = new RecordingLogger<LiveKitService>();
        using var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(TwirpErrorResponse(HttpStatusCode.NotFound, "not_found", "participant does not exist")));

        using var httpClient = new HttpClient(handler);
        var service = CreateService(httpClient, logger: logger);

        await service.MuteParticipantMicrophoneAsync(Guid.NewGuid(), Guid.NewGuid());

        Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Warning);
        Assert.Single(logger.Entries, e => e.Level == LogLevel.Debug);
    }

    [Fact]
    public async Task MuteParticipantMicrophoneAsync_TrackNotFoundDuringMute_ReturnsWithoutError()
    {
        var logger = new RecordingLogger<LiveKitService>();
        using var handler = new StubHttpMessageHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/GetParticipant", StringComparison.Ordinal))
            {
                return Task.FromResult(ProtobufResponse(new ParticipantInfo
                {
                    Tracks =
                    {
                        new TrackInfo { Sid = "TR_GONE", Type = TrackType.Audio, Source = TrackSource.Microphone, Muted = false }
                    }
                }));
            }

            return Task.FromResult(TwirpErrorResponse(HttpStatusCode.NotFound, "not_found", "track not found"));
        });

        using var httpClient = new HttpClient(handler);
        var service = CreateService(httpClient, logger: logger);

        await service.MuteParticipantMicrophoneAsync(Guid.NewGuid(), Guid.NewGuid());

        Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Warning);
        Assert.Single(logger.Entries, e => e.Level == LogLevel.Debug);
    }

    [Theory]
    [InlineData(false, "")]
    [InlineData(false, "<html>404 Not Found</html>")]
    [InlineData(false, "{\"error\":\"wrong route\"}")]
    [InlineData(true, "Not Found")]
    public async Task MuteParticipantMicrophoneAsync_BareHttp404_ThrowsAndLogsOneError(
        bool onMuteTrackCall,
        string body)
    {
        var logger = new RecordingLogger<LiveKitService>();
        using var handler = new StubHttpMessageHandler((request, _) =>
        {
            if (onMuteTrackCall && request.RequestUri!.AbsolutePath.EndsWith("/GetParticipant", StringComparison.Ordinal))
            {
                return Task.FromResult(ProtobufResponse(new ParticipantInfo
                {
                    Tracks =
                    {
                        new TrackInfo { Sid = "TR_MIC", Type = TrackType.Audio, Source = TrackSource.Microphone, Muted = false }
                    }
                }));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent(body, Encoding.UTF8, "text/plain")
            });
        });

        using var httpClient = new HttpClient(handler);
        var service = CreateService(httpClient, logger: logger);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() =>
            service.MuteParticipantMicrophoneAsync(Guid.NewGuid(), Guid.NewGuid()));

        Assert.Equal(HttpStatusCode.NotFound, ex.StatusCode);
        Assert.Single(logger.Entries, e => e.Level == LogLevel.Error);
        Assert.DoesNotContain(logger.Entries, e => e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task MuteParticipantMicrophoneAsync_GetParticipantServerError_Throws()
    {
        using var handler = new StubHttpMessageHandler((_, _) =>
            Task.FromResult(TwirpErrorResponse(HttpStatusCode.ServiceUnavailable, "unavailable", "livekit down")));

        using var httpClient = new HttpClient(handler);
        var service = CreateService(httpClient);

        await Assert.ThrowsAsync<Twirp.Exception>(() =>
            service.MuteParticipantMicrophoneAsync(Guid.NewGuid(), Guid.NewGuid()));
    }

    [Fact]
    public async Task MuteParticipantMicrophoneAsync_MuteTrackServerError_Throws()
    {
        using var handler = new StubHttpMessageHandler((request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/GetParticipant", StringComparison.Ordinal))
            {
                return Task.FromResult(ProtobufResponse(new ParticipantInfo
                {
                    Tracks =
                    {
                        new TrackInfo { Sid = "TR_MIC", Type = TrackType.Audio, Source = TrackSource.Microphone, Muted = false }
                    }
                }));
            }

            return Task.FromResult(TwirpErrorResponse(HttpStatusCode.InternalServerError, "internal", "mute failed"));
        });

        using var httpClient = new HttpClient(handler);
        var service = CreateService(httpClient);

        await Assert.ThrowsAsync<Twirp.Exception>(() =>
            service.MuteParticipantMicrophoneAsync(Guid.NewGuid(), Guid.NewGuid()));
    }

    [Fact]
    public async Task MuteParticipantMicrophoneAsync_NetworkError_Throws()
    {
        using var handler = new StubHttpMessageHandler((_, _) =>
            throw new HttpRequestException("connection refused"));

        using var httpClient = new HttpClient(handler);
        var service = CreateService(httpClient);

        await Assert.ThrowsAsync<HttpRequestException>(() =>
            service.MuteParticipantMicrophoneAsync(Guid.NewGuid(), Guid.NewGuid()));
    }

    [Fact]
    public async Task MuteParticipantMicrophoneAsync_CombinedCallsExceedThreeSeconds_ThrowsTimeoutExceptionAndLogsOnce()
    {
        var logger = new RecordingLogger<LiveKitService>();
        var muteStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var httpCancelled = false;

        using var handler = new StubHttpMessageHandler(async (request, ct) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/GetParticipant", StringComparison.Ordinal))
            {
                return ProtobufResponse(new ParticipantInfo
                {
                    Tracks =
                    {
                        new TrackInfo { Sid = "TR_HANG", Type = TrackType.Audio, Source = TrackSource.Microphone, Muted = false }
                    }
                });
            }

            muteStarted.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }
            catch (OperationCanceledException)
            {
                httpCancelled = true;
                throw;
            }

            return ProtobufResponse(new MuteRoomTrackResponse());
        });

        var clock = new ManualTimerTimeProvider();
        using var httpClient = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        var service = CreateService(httpClient, clock, logger);

        var muteTask = service.MuteParticipantMicrophoneAsync(Guid.NewGuid(), Guid.NewGuid());
        await muteStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var timeoutScheduled = await clock.WaitForTimerAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(TimeSpan.FromSeconds(3), timeoutScheduled);

        clock.FireNextTimer();

        await Assert.ThrowsAsync<TimeoutException>(() => muteTask);
        Assert.True(httpCancelled);
        Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.DoesNotContain(logger.Entries, e => e.Level == LogLevel.Error);
    }

    [Fact]
    public async Task MuteParticipantMicrophoneAsync_HttpClientTimeout_ThrowsTimeoutExceptionAndLogsOnce()
    {
        var logger = new RecordingLogger<LiveKitService>();
        using var handler = new StubHttpMessageHandler((_, _) =>
            throw new TaskCanceledException("HttpClient timed out", new TimeoutException("inner timeout")));

        using var httpClient = new HttpClient(handler);
        var service = CreateService(httpClient, logger: logger);

        await Assert.ThrowsAsync<TimeoutException>(() =>
            service.MuteParticipantMicrophoneAsync(Guid.NewGuid(), Guid.NewGuid()));

        Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.DoesNotContain(logger.Entries, e => e.Level == LogLevel.Error);
    }

    [Fact]
    public async Task MuteParticipantMicrophoneAsync_CallerCancelledMidCall_ThrowsOperationCanceledNeverTimeoutAndLogsNothing()
    {
        var logger = new RecordingLogger<LiveKitService>();
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var callerCts = new CancellationTokenSource();

        using var handler = new StubHttpMessageHandler(async (_, ct) =>
        {
            requestStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return ProtobufResponse(new ParticipantInfo());
        });

        var clock = new ManualTimerTimeProvider();
        using var httpClient = new HttpClient(handler);
        var service = CreateService(httpClient, clock, logger);

        var muteTask = service.MuteParticipantMicrophoneAsync(Guid.NewGuid(), Guid.NewGuid(), callerCts.Token);
        await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await clock.WaitForTimerAsync(TimeSpan.FromSeconds(5));

        // Cancel caller AND fire internal timeout to verify caller cancellation always wins.
        callerCts.Cancel();
        clock.FireNextTimer();

        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => muteTask);
        Assert.IsNotType<TimeoutException>(ex);
        Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task MuteParticipantMicrophoneAsync_CallerAlreadyCancelled_ThrowsOperationCanceledWithoutSending()
    {
        var logger = new RecordingLogger<LiveKitService>();
        var sent = 0;
        using var handler = new StubHttpMessageHandler((_, _) =>
        {
            sent++;
            return Task.FromResult(ProtobufResponse(new ParticipantInfo()));
        });
        using var callerCts = new CancellationTokenSource();
        callerCts.Cancel();

        using var httpClient = new HttpClient(handler);
        var service = CreateService(httpClient, logger: logger);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.MuteParticipantMicrophoneAsync(Guid.NewGuid(), Guid.NewGuid(), callerCts.Token));

        Assert.Equal(0, sent);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task MuteParticipantMicrophoneAsync_ParallelCallsAcrossRooms_SendRoomSpecificAuthTokens()
    {
        var pairs = Enumerable.Range(0, 8)
            .Select(_ => (RoomId: Guid.NewGuid(), UserId: Guid.NewGuid()))
            .ToArray();

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrived = 0;
        var mismatches = new ConcurrentBag<string>();
        var handlerToken = new JwtSecurityTokenHandler();

        using var handler = new StubHttpMessageHandler(async (request, ct) =>
        {
            var body = await request.Content!.ReadAsByteArrayAsync(ct);
            var tokenString = request.Headers.Authorization?.Parameter;
            Assert.False(string.IsNullOrWhiteSpace(tokenString));

            var jwt = handlerToken.ReadJwtToken(tokenString);
            using var videoDoc = JsonDocument.Parse(jwt.Claims.First(c => c.Type == "video").Value);
            var jwtRoom = videoDoc.RootElement.GetProperty("room").GetString();

            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/GetParticipant", StringComparison.Ordinal))
            {
                var req = RoomParticipantIdentity.Parser.ParseFrom(body);
                if (jwtRoom != req.Room)
                    mismatches.Add($"GetParticipant body={req.Room} jwt={jwtRoom}");

                if (Interlocked.Increment(ref arrived) == pairs.Length)
                    gate.TrySetResult();

                await gate.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

                return ProtobufResponse(new ParticipantInfo
                {
                    Identity = req.Identity,
                    Tracks =
                    {
                        new TrackInfo { Sid = $"TR_{req.Room}", Type = TrackType.Audio, Source = TrackSource.Microphone, Muted = false }
                    }
                });
            }

            var muteReq = MuteRoomTrackRequest.Parser.ParseFrom(body);
            if (jwtRoom != muteReq.Room)
                mismatches.Add($"MutePublishedTrack body={muteReq.Room} jwt={jwtRoom}");

            return ProtobufResponse(new MuteRoomTrackResponse());
        });

        using var httpClient = new HttpClient(handler);
        var service = CreateService(httpClient);

        await Task.WhenAll(pairs.Select(p => service.MuteParticipantMicrophoneAsync(p.RoomId, p.UserId)));

        Assert.Empty(mismatches);
        Assert.Null(httpClient.DefaultRequestHeaders.Authorization);
    }

    [Fact]
    public async Task ExistingServerApiMethods_SendExpectedTwirpRequestsAndGrants()
    {
        var roomId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var seen = new List<(string Path, string? VideoClaim)>();
        var jwtHandler = new JwtSecurityTokenHandler();

        using var handler = new StubHttpMessageHandler((request, _) =>
        {
            var jwt = jwtHandler.ReadJwtToken(request.Headers.Authorization!.Parameter!);
            var videoClaim = jwt.Claims.First(c => c.Type == "video").Value;
            var path = request.RequestUri!.AbsolutePath;
            seen.Add((path, videoClaim));

            if (path.EndsWith("/CreateRoom", StringComparison.Ordinal))
                return Task.FromResult(ProtobufResponse(new Livekit.Server.Sdk.Dotnet.Room { Name = roomId.ToString() }));
            if (path.EndsWith("/UpdateParticipant", StringComparison.Ordinal))
                return Task.FromResult(ProtobufResponse(new ParticipantInfo { Identity = userId.ToString() }));
            if (path.EndsWith("/RemoveParticipant", StringComparison.Ordinal))
                return Task.FromResult(ProtobufResponse(new RemoveParticipantResponse()));
            if (path.EndsWith("/DeleteRoom", StringComparison.Ordinal))
                return Task.FromResult(ProtobufResponse(new DeleteRoomResponse()));

            throw new InvalidOperationException($"Unexpected path: {path}");
        });

        using var httpClient = new HttpClient(handler);
        var service = CreateService(httpClient);

        Assert.True(await service.EnsureRoomExistsAsync(roomId, TimeSpan.FromMinutes(10)));
        await service.UpdateStagePermissionAsync(roomId, userId, canPublish: true);
        await service.RemoveParticipantAsync(roomId, userId);
        await service.CloseRoomAsync(roomId);

        Assert.Equal(4, seen.Count);
        Assert.EndsWith("/CreateRoom", seen[0].Path);
        Assert.Contains("\"roomCreate\":true", seen[0].VideoClaim);
        Assert.EndsWith("/UpdateParticipant", seen[1].Path);
        Assert.Contains($"\"room\":\"{roomId}\"", seen[1].VideoClaim);
        Assert.EndsWith("/RemoveParticipant", seen[2].Path);
        Assert.Contains($"\"room\":\"{roomId}\"", seen[2].VideoClaim);
        Assert.EndsWith("/DeleteRoom", seen[3].Path);
        Assert.Contains("\"roomCreate\":true", seen[3].VideoClaim);
    }

    private static HttpResponseMessage ProtobufResponse(IMessage message)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(message.ToByteArray())
        };
        response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/protobuf");
        return response;
    }

    private static HttpResponseMessage TwirpErrorResponse(HttpStatusCode statusCode, string code, string message) =>
        new(statusCode)
        {
            Content = new StringContent(
                $"{{\"code\":\"{code}\",\"msg\":\"{message}\"}}",
                Encoding.UTF8,
                "application/json")
        };

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;

        public StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) =>
            _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            _responder(request, cancellationToken);
    }

    private sealed class ManualTimerTimeProvider : TimeProvider
    {
        private readonly ConcurrentQueue<ManualTimer> _timers = new();
        private readonly ConcurrentQueue<TimeSpan> _delays = new();
        private readonly SemaphoreSlim _created = new(0);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(callback, state);
            _timers.Enqueue(timer);
            _delays.Enqueue(dueTime);
            _created.Release();
            return timer;
        }

        public async Task<TimeSpan> WaitForTimerAsync(TimeSpan timeout)
        {
            Assert.True(await _created.WaitAsync(timeout));
            Assert.True(_delays.TryDequeue(out var dueTime));
            return dueTime;
        }

        public void FireNextTimer()
        {
            Assert.True(_timers.TryDequeue(out var timer));
            timer.Fire();
        }

        private sealed class ManualTimer : ITimer
        {
            private readonly TimerCallback _callback;
            private readonly object? _state;
            private int _disposed;

            public ManualTimer(TimerCallback callback, object? state)
            {
                _callback = callback;
                _state = state;
            }

            public void Fire()
            {
                if (Volatile.Read(ref _disposed) == 0)
                    _callback(_state);
            }

            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose() => Interlocked.Exchange(ref _disposed, 1);

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed record RecordedLog(string Category, LogLevel Level, string Message, Exception? Exception);

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public ConcurrentQueue<RecordedLog> Entries { get; } = new();

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Enqueue(new RecordedLog(typeof(T).FullName ?? typeof(T).Name, logLevel, formatter(state, exception), exception));
    }

    private sealed class RecordingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<RecordedLog> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new CategoryLogger(categoryName, Entries);

        public void Dispose() { }

        private sealed class CategoryLogger : ILogger
        {
            private readonly string _category;
            private readonly ConcurrentQueue<RecordedLog> _entries;

            public CategoryLogger(string category, ConcurrentQueue<RecordedLog> entries)
            {
                _category = category;
                _entries = entries;
            }

            public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter) =>
                _entries.Enqueue(new RecordedLog(_category, logLevel, formatter(state, exception), exception));
        }
    }

    private sealed class NullScope : IDisposable
    {
        public static readonly NullScope Instance = new();
        public void Dispose() { }
    }
}
