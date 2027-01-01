using System.Threading.Channels;
using System.Threading.RateLimiting;
using Cocorra.BLL.Services.AuditLogs;
using Cocorra.BLL.Services.SystemLogs;
using Cocorra.BLL.Base;
using Cocorra.API.Extensions;
using Cocorra.API.Hubs;
using Cocorra.API.Seeder;
using Cocorra.BLL.Services.AdminService;
using Cocorra.BLL.Services.Auth;
using Cocorra.BLL.Services.AuthServices;
using Cocorra.BLL.Services.ChatService;
using Cocorra.BLL.Services.Email;
using Cocorra.BLL.Services.FriendService;
using Cocorra.BLL.Services.NotificationService;
using Cocorra.BLL.Services.OTPService;
using Cocorra.BLL.Services.ProfileService;
using Cocorra.BLL.Services.RolesService;
using Cocorra.BLL.Services.RoomCategoryService;
using Cocorra.BLL.Services.RoomService;
using Cocorra.BLL.Services.SupportService;
using Cocorra.BLL.Services.Upload;
using Cocorra.DAL.Data;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.FriendRepository;
using Cocorra.DAL.Repository.GenericRepository;
using Cocorra.DAL.Repository.MessageRepository;
using Cocorra.DAL.Repository.NotificationRepository;
using Cocorra.DAL.Repository.RoomCategoryRepository;
using Cocorra.DAL.Repository.RoomRepository;
using Cocorra.DAL.Repository.SupportRepository;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using System.Text;
using System.Security.Claims;

using FirebaseAdmin;
using Cocorra.DAL.Repository.BlockedDevicesRepository;
using Cocorra.BLL.Services.AnalyticsService;
using Cocorra.BLL.Services.BlockedDevicesService;
using Cocorra.BLL.Services.LiveKit;
using Cocorra.BLL.Services.UploadService;
using Cocorra.API.Middleware;
using Cocorra.API.Validation;
using Microsoft.AspNetCore.Mvc;
using Cocorra.DAL.Repository.AnalyticsRepository;
using Cocorra.BLL.Services.EventTracking;
using Cocorra.BLL.Services.Analytics;
using Cocorra.BLL.Services.TextRooms;
using Cocorra.BLL.Services.ContentModeration;
using Cocorra.BLL.Services.RecycleBin;
using Amazon.S3;
using Google.Apis.Auth.OAuth2;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

// Initialize Firebase Admin SDK
var firebaseConfigPath = Path.Combine(builder.Environment.ContentRootPath, "firebase-config.json");
if (File.Exists(firebaseConfigPath))
{
    FirebaseApp.Create(new AppOptions
    {
        Credential = GoogleCredential.FromFile(firebaseConfigPath)
    });
}
else
{
    Console.WriteLine("Warning: firebase-config.json not found. Firebase Admin SDK initialization skipped.");
}

var jwtSettings = builder.Configuration.GetSection("JWTSetting");

// Fail fast if the JWT signing key is missing or still the tracked development value: anyone
// holding the key can forge tokens for any user, including admins. HS256 needs at least 32 bytes.
var jwtSecurityKey = jwtSettings["securityKey"];
if (string.IsNullOrWhiteSpace(jwtSecurityKey)
    || jwtSecurityKey.Length < 32
    || jwtSecurityKey.StartsWith("LocalDev", StringComparison.Ordinal)   // the appsettings.json value
    || jwtSecurityKey.StartsWith("CHANGE_ME", StringComparison.Ordinal)) // the .env.example placeholder
    throw new InvalidOperationException(
        "JWTSetting:securityKey is not configured, shorter than 32 characters, or still the "
        + "development placeholder from appsettings.json. Anyone who knows it can forge tokens.\n"
        + "\n"
        + "LOCAL DEVELOPMENT:\n"
        + "    dotnet user-secrets set \"JWTSetting:securityKey\" \"$(openssl rand -base64 48)\" --project Cocorra.API\n"
        + "\n"
        + "PRODUCTION — set JWT_SECURITY_KEY in the .env file next to docker-compose.yml.\n"
        + "  Generate a value with: openssl rand -base64 48");

// Fail fast if the seeded admin password is missing or still the tracked development value:
// IdentitySeeder creates the admin account with it on an empty database.
var seedAdminPassword = builder.Configuration["SeedAdmin:Password"];
if (string.IsNullOrWhiteSpace(seedAdminPassword)
    || seedAdminPassword.StartsWith("LocalDev", StringComparison.Ordinal)   // the appsettings.json value
    || seedAdminPassword.StartsWith("CHANGE_ME", StringComparison.Ordinal)) // the .env.example placeholder
    throw new InvalidOperationException(
        "SeedAdmin:Password is not configured or is still the development placeholder from "
        + "appsettings.json, which is readable by anyone with repository access.\n"
        + "\n"
        + "LOCAL DEVELOPMENT:\n"
        + "    dotnet user-secrets set \"SeedAdmin:Password\" \"<a strong password>\" --project Cocorra.API\n"
        + "\n"
        + "PRODUCTION — set SEED_ADMIN_PASSWORD in the .env file next to docker-compose.yml.");

builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        // Serialize/deserialize all enums as their string names (e.g. "Banned")
        // instead of magic integers. Reading still accepts numeric values too,
        // so this is backward-compatible for any legacy clients.
        options.JsonSerializerOptions.Converters.Add(
            new System.Text.Json.Serialization.JsonStringEnumConverter());
        options.JsonSerializerOptions.Converters.Add(new UtcDateTimeJsonConverter());
    });
builder.Services.PostConfigure<ApiBehaviorOptions>(options =>
{
    var innerFactory = options.InvalidModelStateResponseFactory;
    options.InvalidModelStateResponseFactory = context =>
        ModelStateErrorCodeEnricher.Apply(innerFactory, context);
});
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new UtcDateTimeJsonConverter()));
builder.Services.AddEndpointsApiExplorer();

builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "Cocorra API",
        Version = "v1",
        Description = "API for Cocorra Application"
    });

    options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Name = "Authorization",
        Type = SecuritySchemeType.Http,
        Scheme = "Bearer",
        BearerFormat = "JWT",
        In = ParameterLocation.Header,
        Description = "Add JWT Here"
    });

    options.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference
                {
                    Type = ReferenceType.SecurityScheme,
                    Id = "Bearer"
                }
            },
            new string[] {}
        }
    });
});

// CORS: explicit allow-list of front-end origins, from Cors:AllowedOrigins.
// AllowCredentials() cannot legally be combined with a wildcard origin, and
// reflecting every Origin while allowing credentials would let any site call the
// API with the caller's credentials — so the origins are named here instead.
// SignalR's JS client sends credentials on /hubs negotiate, hence AllowCredentials.
var allowedOrigins = (builder.Configuration
    .GetSection("Cors:AllowedOrigins")
    .Get<string[]>() ?? Array.Empty<string>())
    .Select(o => o.Trim().TrimEnd('/'))
    .Where(o => !string.IsNullOrEmpty(o))
    .ToArray();

builder.Services.AddCors(options =>
{
    options.AddPolicy("CorsPolicy", policy =>
    {
        policy.AllowAnyMethod()
              .AllowAnyHeader()
              .AllowCredentials()
              // Allows the admin panel to read pagination/diagnostic headers.
              .WithExposedHeaders("Content-Disposition");

        if (allowedOrigins.Length > 0)
        {
            // Configured origins, plus any localhost port so a dev server on
            // 4201/4300 works without a config edit. Remote origins stay pinned.
            policy.SetIsOriginAllowed(origin =>
            {
                var trimmedOrigin = origin.TrimEnd('/');
                return allowedOrigins.Contains(trimmedOrigin, StringComparer.OrdinalIgnoreCase)
                    || IsLocalhost(trimmedOrigin);
            });
        }
        else
        {
            // No configuration present — fall back to the previous permissive
            // behaviour rather than silently breaking every browser client.
            policy.SetIsOriginAllowed(_ => true);
        }
    });
});

static bool IsLocalhost(string origin) =>
    Uri.TryCreate(origin, UriKind.Absolute, out var uri)
    && (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || uri.Host == "127.0.0.1"
        || uri.Host == "[::1]");

#region AddScopedServices
builder.Services.AddSignalR(options =>
{
    options.ClientTimeoutInterval = TimeSpan.FromSeconds(30);
    options.KeepAliveInterval = TimeSpan.FromSeconds(15);
    options.MaximumReceiveMessageSize = 32 * 1024; // 32KB max per message
    options.StreamBufferCapacity = 10;
}).AddJsonProtocol(options =>
    options.PayloadSerializerOptions.Converters.Add(new UtcDateTimeJsonConverter()));
builder.Services.AddScoped<IBlockedDevicesRepository, BlockedDevicesRepository>();
builder.Services.AddScoped<IBlockedDevicesService, BlockedDevicesService>();
builder.Services.AddScoped<IUploadVoice, UploadVoice>();
builder.Services.AddScoped<IRoomRepository, RoomRepository>();
builder.Services.AddScoped<IRoomCategoryRepository, RoomCategoryRepository>();
builder.Services.AddScoped<IRoomCategoryService, RoomCategoryService>();
builder.Services.AddScoped<IRoomService, RoomService>();
builder.Services.AddSingleton<Cocorra.API.Hubs.IStaffConnectionRevoker, Cocorra.API.Hubs.StaffConnectionRevoker>();
builder.Services.AddScoped<IAuthServices, AuthServices>();
builder.Services.AddScoped<Cocorra.BLL.Services.AccountDeletion.IAccountDeletionService, Cocorra.BLL.Services.AccountDeletion.AccountDeletionService>();
builder.Services.AddScoped<Cocorra.BLL.Services.RealTimeNotifier.IUserSessionTerminator, Cocorra.API.Services.SignalRSessionTerminator>();
builder.Services.AddScoped<IAdminService, AdminService>();
builder.Services.AddScoped<IRolesService, RolesService>();
builder.Services.AddScoped<Cocorra.BLL.Services.VoiceReviewService.IVoiceReviewService, Cocorra.BLL.Services.VoiceReviewService.VoiceReviewService>();
builder.Services.AddScoped<Cocorra.BLL.Services.StaffActivityService.IStaffActivityService, Cocorra.BLL.Services.StaffActivityService.StaffActivityService>();
builder.Services.AddScoped<IFriendRepository, FriendRepository>();
builder.Services.AddScoped<IFriendService, FriendService>();
builder.Services.AddScoped<INotificationRepository, NotificationRepository>();
builder.Services.AddScoped<IPushNotificationService, PushNotificationService>();
builder.Services.AddScoped<IChatService, ChatService>();
builder.Services.AddScoped<IDirectMessageNotifier, Cocorra.API.Services.SignalRDirectMessageNotifier>();
builder.Services.AddTextRoomEngine();
builder.Services.AddTextRoomBackgroundJobs();
builder.Services.AddContentModeration();
builder.Services.AddContentModerationBackgroundJobs();
builder.Services.AddRecycleBin();
builder.Services.AddScoped<ITextRoomBroadcaster, Cocorra.API.Services.SignalRTextRoomBroadcaster>();
builder.Services.AddScoped<IMessageRepository, MessageRepository>();
builder.Services.AddScoped<IUploadImage, UploadImage>();
builder.Services.AddScoped<IProfileService, ProfileService>();
builder.Services.AddScoped<ILanguagePreferenceService, LanguagePreferenceService>();
builder.Services.AddScoped<Cocorra.DAL.Repository.UserRepository.IUserRepository, Cocorra.DAL.Repository.UserRepository.UserRepository>();
builder.Services.AddScoped<ISupportRepository, SupportRepository>();
builder.Services.AddScoped<ISupportService, SupportService>();
builder.Services.AddScoped<Cocorra.DAL.Repository.RoomFeedbackRepository.IRoomFeedbackRepository, Cocorra.DAL.Repository.RoomFeedbackRepository.RoomFeedbackRepository>();
builder.Services.AddScoped<Cocorra.BLL.Services.RoomFeedbackService.IRoomFeedbackService, Cocorra.BLL.Services.RoomFeedbackService.RoomFeedbackService>();
builder.Services.AddScoped<Cocorra.DAL.Repository.SystemLogRepository.ISystemLogRepository, Cocorra.DAL.Repository.SystemLogRepository.SystemLogRepository>();
builder.Services.AddScoped<ISystemLogService, SystemLogService>();
builder.Services.AddScoped<Cocorra.DAL.Repository.AuditLogRepository.IAuditLogRepository, Cocorra.DAL.Repository.AuditLogRepository.AuditLogRepository>();
builder.Services.AddScoped<IAuditLogService, AuditLogService>();
// Presigned URLs for private files (voices, support/report screenshots); see StorageUrlSigner.
builder.Services.AddSingleton<Cocorra.BLL.Services.Storage.IStorageUrlSigner, Cocorra.BLL.Services.Storage.StorageUrlSigner>();
builder.Services.AddScoped<Cocorra.BLL.Services.Storage.IPrivateFileUrlIssuer, Cocorra.BLL.Services.Storage.PrivateFileUrlIssuer>();
builder.Services.Configure<Cocorra.BLL.Services.RoomInviteService.InviteSettings>(
    builder.Configuration.GetSection(Cocorra.BLL.Services.RoomInviteService.InviteSettings.SectionName));
builder.Services.AddOccasionDates(builder.Configuration);
builder.Services.AddScoped<Cocorra.DAL.Repository.RoomInviteRepository.IRoomInviteRepository, Cocorra.DAL.Repository.RoomInviteRepository.RoomInviteRepository>();
builder.Services.AddScoped<Cocorra.BLL.Services.RoomInviteService.IRoomInviteService, Cocorra.BLL.Services.RoomInviteService.RoomInviteService>();
builder.Services.AddScoped<Cocorra.BLL.Services.RoomService.IRoomShareLinkService, Cocorra.BLL.Services.RoomService.RoomShareLinkService>();
builder.Services.AddScoped<Cocorra.BLL.Services.RoomService.IRoomCreationSuggestionService, Cocorra.BLL.Services.RoomService.RoomCreationSuggestionService>();
builder.Services.AddScoped<Cocorra.DAL.Repository.RoomTopicRepository.IRoomTopicRepository, Cocorra.DAL.Repository.RoomTopicRepository.RoomTopicRepository>();
builder.Services.AddScoped<Cocorra.BLL.Services.RoomService.IRecentRoomTopicService, Cocorra.BLL.Services.RoomService.RecentRoomTopicService>();
builder.Services.AddScoped<Cocorra.BLL.Services.RoomService.IRoomJoinRequestService, Cocorra.BLL.Services.RoomService.RoomJoinRequestService>();
builder.Services.AddHttpClient<IEmailService, EmailService>(c => c.Timeout = TimeSpan.FromSeconds(15));
// OTP emails are sent in the background so response times don't reveal which emails are registered.
builder.Services.AddSingleton<EmailQueue>();
builder.Services.AddSingleton<IEmailQueue>(sp => sp.GetRequiredService<EmailQueue>());
builder.Services.AddHostedService<BackgroundEmailSender>();
builder.Services.AddScoped<IOTPService, OTPService>();
// Fail fast if the OTP HMAC key is missing: it is what keeps stored codes unrecoverable from a
// database leak, so there is deliberately no default.
var otpHmacKey = builder.Configuration[$"{OtpOptions.SectionName}:{nameof(OtpOptions.HmacKey)}"];
if (string.IsNullOrWhiteSpace(otpHmacKey)
    || otpHmacKey.Length < OtpOptions.MinimumHmacKeyLength
    || otpHmacKey.StartsWith("CHANGE_ME", StringComparison.Ordinal)) // the .env.example placeholder
    throw new InvalidOperationException(
        $"Otp:HmacKey is not configured or shorter than {OtpOptions.MinimumHmacKeyLength} characters. "
        + "It keys the hashes of stored OTP codes and must stay out of the database and out of git.\n"
        + "\n"
        + "LOCAL DEVELOPMENT:\n"
        + "    dotnet user-secrets set \"Otp:HmacKey\" \"$(openssl rand -base64 32)\" --project Cocorra.API\n"
        + "\n"
        + "PRODUCTION — set OTP_HMAC_KEY in the .env file next to docker-compose.yml.\n"
        + "  Generate a value with: openssl rand -base64 32");
builder.Services.Configure<OtpOptions>(builder.Configuration.GetSection(OtpOptions.SectionName));
builder.Services.AddScoped<IOtpCodeService, OtpCodeService>();
builder.Services.AddHostedService<OtpCodeCleanupService>();
builder.Services.AddScoped<Cocorra.DAL.Repository.UserBlockRepository.IUserBlockRepository, Cocorra.DAL.Repository.UserBlockRepository.UserBlockRepository>();
builder.Services.AddScoped<Cocorra.DAL.Repository.BlockedDevicesRepository.IBlockedDevicesRepository, Cocorra.DAL.Repository.BlockedDevicesRepository.BlockedDevicesRepository>();
builder.Services.AddScoped<Cocorra.BLL.Services.BlockService.IBlockService, Cocorra.BLL.Services.BlockService.BlockService>();
builder.Services.AddScoped<Cocorra.BLL.Services.BlockedDevicesService.IBlockedDevicesService, Cocorra.BLL.Services.BlockedDevicesService.BlockedDevicesService>();
builder.Services.AddScoped(typeof(IGenericRepositoryAsync<>), typeof(GenericRepositoryAsync<>));
builder.Services.AddMediatR(cfg =>
{
    cfg.RegisterServicesFromAssembly(typeof(Program).Assembly);
    cfg.RegisterServicesFromAssembly(typeof(Cocorra.BLL.Events.UserRequestedToJoinRoomEvent).Assembly);
});
builder.Services.AddScoped<INotificationService, NotificationService>();
builder.Services.AddScoped<Cocorra.BLL.Services.RealTimeNotifier.IRealTimeNotifier, Cocorra.API.Services.SignalRNotifier>();
builder.Services.Configure<LiveKitSettings>(builder.Configuration.GetSection("LiveKit"));
builder.Services.AddHttpClient<ILiveKitService, LiveKitService>(c => c.Timeout = TimeSpan.FromSeconds(10))
    .RemoveAllLoggers();

// Holds a Live room open while a disconnected host reconnects; the hosted service below
// closes the ones whose host never comes back.
builder.Services.Configure<RoomLifecycleSettings>(
    builder.Configuration.GetSection(RoomLifecycleSettings.SectionName));
builder.Services.AddHostedService<HostReconnectGraceService>();

// Enforces the DurationHours the room was booked for, which nothing did until now — a host who
// never ended their room left it Live indefinitely.
builder.Services.AddHostedService<RoomDurationLimitService>();
builder.Services.AddHostedService<Cocorra.API.Services.SpeakingTimeLimitService>();

// Analytics — Data-Driven Decisions
builder.Services.Configure<EventTrackingOptions>(builder.Configuration.GetSection(EventTrackingOptions.SectionName));

// AN-042: opt-in structured log sink. Registered only when Analytics:StructuredLogPath is set,
// so the default deployment keeps exactly its current stdout-only behaviour.
if (!string.IsNullOrWhiteSpace(builder.Configuration["Analytics:StructuredLogPath"]))
{
    builder.Services.AddSingleton<ILoggerProvider, StructuredFileLoggerProvider>();
}

// Persisted system logs (Admin > System Logs). Retention runs even when capture is disabled so
// rows written before it was switched off still age out.
builder.Services.Configure<SystemLogOptions>(builder.Configuration.GetSection(SystemLogOptions.SectionName));
builder.Services.AddHostedService<SystemLogCleanupService>();
var systemLogOptions = builder.Configuration.GetSection(SystemLogOptions.SectionName).Get<SystemLogOptions>()
    ?? new SystemLogOptions();
if (systemLogOptions.Enabled)
{
    // DropOldest: under a log storm the newest entries are the ones worth keeping, and the
    // logger must never block or fail the request that is logging.
    builder.Services.AddSingleton(Channel.CreateBounded<SystemLog>(
        new BoundedChannelOptions(Math.Max(1, systemLogOptions.QueueCapacity))
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true
        }));
    builder.Services.AddSingleton<ILoggerProvider, DatabaseLoggerProvider>();
    builder.Services.AddHostedService<SystemLogFlushService>();
}
builder.Services.AddMemoryCache();
// OTP failed-attempt + send-cooldown tracking; singleton so state is shared across requests.
builder.Services.AddSingleton<IOtpAttemptLimiter, OtpAttemptLimiter>();
builder.Services.AddScoped<IAnalyticsRepository, AnalyticsRepository>();
builder.Services.AddScoped<IAnalyticsService, AnalyticsService>();
builder.Services.AddSingleton<IMetricRegistry, MetricRegistry>();
builder.Services.AddSingleton<EventPipelineMetrics>();
builder.Services.AddSingleton<IPipelineHealthService, PipelineHealthService>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<IDecisionCenterService, DecisionCenterService>();
builder.Services.AddScoped<IAnalyticsBackfillService, AnalyticsBackfillService>();
builder.Services.AddSingleton<StateSnapshotService>();
builder.Services.AddSingleton<IStateSnapshotService>(sp => sp.GetRequiredService<StateSnapshotService>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<StateSnapshotService>());

// Event tracking backbone
// Fail fast if the IP-hash salt is missing: without it, IP pseudonymization would
// silently fall back to a public value and become reversible (see USER_TRACKING_PLAN §4).
if (string.IsNullOrWhiteSpace(builder.Configuration["Analytics:IpHashSalt"]))
    throw new InvalidOperationException(
        "Analytics:IpHashSalt is not configured, and there is deliberately no fallback: a default "
        + "or empty salt would make UserEvent.IpHash reversible by brute-forcing the IPv4 space.\n"
        + "\n"
        + "LOCAL DEVELOPMENT — store it outside the repository with user-secrets:\n"
        + "    dotnet user-secrets set \"Analytics:IpHashSalt\" \"$(openssl rand -base64 32)\" --project Cocorra.API\n"
        + "  or, without openssl:\n"
        + "    dotnet user-secrets set \"Analytics:IpHashSalt\" \"any-long-random-dev-only-string\" --project Cocorra.API\n"
        + "\n"
        + "PRODUCTION — set ANALYTICS_IP_HASH_SALT in the .env file next to docker-compose.yml.\n"
        + "  Copy .env.example and generate a value with: openssl rand -base64 32\n"
        + "\n"
        + "Do NOT put the value back into appsettings.json: it is tracked by git, and a committed "
        + "salt is readable by anyone with repository access.\n"
        + "Details: docs/dashboard-discovery/PRODUCTION-READINESS-REPORT.md section 2.");

builder.Services.AddHttpContextAccessor();
// Capacity comes from Analytics:EventChannelCapacity so the bound can be raised before the
// high-frequency events land. The channel is constructed at registration time, so this reads
// configuration directly rather than IOptions.
var eventChannelCapacity = builder.Configuration.GetValue<int?>("Analytics:EventChannelCapacity") ?? 10_000;
if (eventChannelCapacity <= 0)
    throw new InvalidOperationException("Analytics:EventChannelCapacity must be greater than zero.");

// FullMode is Wait, NOT DropWrite, even though the behaviour we want is "drop on overflow".
//
// With DropWrite the channel silently discards the incoming item and TryWrite still returns
// TRUE, so the existing `if (!TryWrite(evt))` drop warning could never fire — the drop was not
// merely easy to miss in logs, it was unlogged and unmeasurable. With Wait, TryWrite returns
// false immediately when the channel is full (only WriteAsync actually waits), so the producer
// stays non-blocking and the drop becomes observable and countable.
builder.Services.AddSingleton(System.Threading.Channels.Channel.CreateBounded<UserEvent>(
    new System.Threading.Channels.BoundedChannelOptions(eventChannelCapacity) { FullMode = System.Threading.Channels.BoundedChannelFullMode.Wait }));
builder.Services.AddSingleton<IEventTracker, EventTracker>();
builder.Services.AddHostedService<EventFlushService>();
builder.Services.AddHostedService<EventCleanupService>();
builder.Services.AddHostedService<AnalyticsAggregationService>();
#endregion

#region Add Minio
builder.Services.Configure<MinioSettings>(options =>
{
    builder.Configuration.GetSection("Minio").Bind(options);

    // Standalone environment variables (standard Docker/MinIO naming)
    // take precedence over appsettings placeholders.
    var envEndpoint = builder.Configuration["MINIO_ENDPOINT"];
    if (!string.IsNullOrWhiteSpace(envEndpoint))
        options.Endpoint = envEndpoint;

    var envAccessKey = builder.Configuration["MINIO_ACCESS_KEY"] 
        ?? builder.Configuration["MINIO_ROOT_USER"];
    if (!string.IsNullOrWhiteSpace(envAccessKey))
        options.AccessKey = envAccessKey;

    var envSecretKey = builder.Configuration["MINIO_SECRET_KEY"] 
        ?? builder.Configuration["MINIO_ROOT_PASSWORD"];
    if (!string.IsNullOrWhiteSpace(envSecretKey))
        options.SecretKey = envSecretKey;

    var envBucket = builder.Configuration["MINIO_BUCKET_NAME"];
    if (!string.IsNullOrWhiteSpace(envBucket))
        options.BucketName = envBucket;

    var envPublicUrl = builder.Configuration["MINIO_PUBLIC_URL"];
    if (!string.IsNullOrWhiteSpace(envPublicUrl))
        options.PublicUrl = envPublicUrl;
});

builder.Services.AddSingleton<IAmazonS3>(sp =>
{
    var minioSettings = sp.GetRequiredService<IOptions<MinioSettings>>().Value;

    var endpoint = (minioSettings.Endpoint ?? string.Empty).Trim().TrimEnd('/');
    var isHttps = endpoint.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    var credentials = new Amazon.Runtime.BasicAWSCredentials(minioSettings.AccessKey, minioSettings.SecretKey);
    
    var config = new Amazon.S3.AmazonS3Config
    {
        ServiceURL = endpoint,
        ForcePathStyle = true, // Required for MinIO S3 compatibility
        UseHttp = !isHttps,
        // SDK v4 adds CRC checksums (and aws-chunked trailers) to every request by default,
        // which some S3-compatible servers, including the 2025 MinIO release we run, may reject.
        // Only send/validate checksums where the operation requires them.
        RequestChecksumCalculation = Amazon.Runtime.RequestChecksumCalculation.WHEN_REQUIRED,
        ResponseChecksumValidation = Amazon.Runtime.ResponseChecksumValidation.WHEN_REQUIRED
    };

    var accessKeyMasked = string.IsNullOrEmpty(minioSettings.AccessKey) 
        ? "EMPTY" 
        : (minioSettings.AccessKey.Length > 4 ? minioSettings.AccessKey[..4] + "***" : "***");
    Console.WriteLine($"[MinIO] Initialized: Endpoint='{endpoint}', Bucket='{minioSettings.BucketName}', AccessKey='{accessKeyMasked}', ForcePathStyle=true, UseHttp={!isHttps}");

    return new Amazon.S3.AmazonS3Client(credentials, config);
});
#endregion

#region AddDbContext
builder.Services.AddDbContext<AppDbContext>(options =>
{
    options.UseSqlServer(builder.Configuration.GetConnectionString("DefaultConnection"),
    b =>
    {
        b.MigrationsAssembly("Cocorra.DAL");
        b.EnableRetryOnFailure(3, TimeSpan.FromSeconds(3), null);
    });
});
#endregion

// Liveness + database reachability for the container healthcheck and deploy.sh:
// GET /health returns 200 "Healthy" or 503 "Unhealthy". Mapped below.
builder.Services.AddHealthChecks()
    .AddDbContextCheck<AppDbContext>("database");





#region AddIdentity
builder.Services.AddIdentity<ApplicationUser, IdentityRole<Guid>>(op =>
{
    op.User.RequireUniqueEmail = true;
    op.Password.RequireLowercase = true;
    op.Password.RequireUppercase = true;
    op.Password.RequireNonAlphanumeric = true;
    op.Password.RequireDigit = true;
    op.Password.RequiredLength = 8;
    op.Lockout.AllowedForNewUsers = false;
    op.Lockout.MaxFailedAccessAttempts = 5;
    op.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
})
.AddEntityFrameworkStores<AppDbContext>()
.AddDefaultTokenProviders();
#endregion




#region Authentication & JWT
builder.Services.AddAuthentication(options =>
{
    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
    options.DefaultScheme = JwtBearerDefaults.AuthenticationScheme;
})
.AddJwtBearer(options =>
{
    options.SaveToken = true;
    options.RequireHttpsMetadata = false;
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuer = true,
        ValidateAudience = true,
        ValidateLifetime = true,
        ValidateIssuerSigningKey = true,
        ValidIssuer = jwtSettings["ValidIssuer"],
        ValidAudience = jwtSettings["ValidAudience"],
        IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSettings["securityKey"]!))
    };
    options.Events = new JwtBearerEvents
    {
        OnMessageReceived = context =>
        {
            var accessToken = context.Request.Query["access_token"];
            var path = context.HttpContext.Request.Path;

            if (!string.IsNullOrEmpty(accessToken) &&
                (path.StartsWithSegments("/hubs/chat") || path.StartsWithSegments("/hubs/rooms") || path.StartsWithSegments("/hubs/support") || path.StartsWithSegments("/hubs/text-rooms")))
            {
                context.Token = accessToken;
            }
            return Task.CompletedTask;
        },
        OnTokenValidated = async context =>
        {
            var userManager = context.HttpContext.RequestServices.GetRequiredService<UserManager<ApplicationUser>>();
            var rejection = await Cocorra.API.Authorization.TokenSessionValidator.GetRejectionReasonAsync(
                userManager, context.Principal, context.HttpContext.Request.Path);
            if (rejection != null)
                context.Fail(rejection);
        }
    };
});

// Every policy requires VerificationStatus=Active except VerificationOnly. See AuthPolicies for
// why role checks must go through these policies rather than [Authorize(Roles = ...)].
builder.Services.AddAuthorization(Cocorra.API.Authorization.AuthPolicies.Register);
#endregion

#region Rate Limiting
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? httpContext.Request.Headers.Host.ToString(),
            factory: partition => new FixedWindowRateLimiterOptions
            {
                AutoReplenishment = true,
                PermitLimit = 100, // max 100 requests per minute per IP
                QueueLimit = 0,
                Window = TimeSpan.FromMinutes(1)
            }));

    // Invite resolve/accept, on top of the global limit. Resolve is anonymous, so this is
    // what bounds brute-force guessing of codes from a single address.
    options.AddPolicy("invites", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? httpContext.Request.Headers.Host.ToString(),
            factory: partition => new FixedWindowRateLimiterOptions
            {
                AutoReplenishment = true,
                PermitLimit = 30, // max 30 invite requests per minute per IP
                QueueLimit = 0,
                Window = TimeSpan.FromMinutes(1)
            }));

    // OTP send/verify endpoints (ForgotPassword, ResendOtp, ConfirmEmail, ResetPassword), on top
    // of the global limit. Bounds email-bombing and OTP guessing from a single address.
    // Register also uses it: its "Email is already registered" reply reveals which emails exist,
    // so this caps how fast one address can probe.
    options.AddPolicy("otp", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? httpContext.Request.Headers.Host.ToString(),
            factory: partition => new FixedWindowRateLimiterOptions
            {
                AutoReplenishment = true,
                PermitLimit = 10, // max 10 OTP requests per minute per IP
                QueueLimit = 0,
                Window = TimeSpan.FromMinutes(1)
            }));
});
#endregion

#region Forwarded Headers
// Behind a reverse proxy, RemoteIpAddress is the proxy's address, so every client would share one
// rate-limit partition. Only proxies listed in ForwardedHeaders:KnownProxies or KnownNetworks are trusted;
// when none are configured the framework default (loopback only) applies. Never clear KnownProxies/KnownNetworks.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.ForwardLimit = 2;

    var knownProxies = builder.Configuration.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>();
    if (knownProxies != null)
    {
        foreach (var proxy in knownProxies)
        {
            if (!string.IsNullOrWhiteSpace(proxy) && System.Net.IPAddress.TryParse(proxy.Trim(), out var address))
            {
                options.KnownProxies.Add(address);
                if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                {
                    options.KnownProxies.Add(address.MapToIPv6());
                }
            }
        }
    }

    var knownNetworks = builder.Configuration.GetSection("ForwardedHeaders:KnownNetworks").Get<string[]>();
    if (knownNetworks != null)
    {
        foreach (var network in knownNetworks)
        {
            if (!string.IsNullOrWhiteSpace(network) && System.Net.IPNetwork.TryParse(network.Trim(), out var ipNetwork))
            {
                options.KnownIPNetworks.Add(ipNetwork);
                if (ipNetwork.BaseAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                {
                    // Dual-stack sockets represent IPv4 addresses as ::ffff:a.b.c.d (/96 prefix + IPv4 prefix)
                    options.KnownIPNetworks.Add(new System.Net.IPNetwork(ipNetwork.BaseAddress.MapToIPv6(), ipNetwork.PrefixLength + 96));
                }
            }
        }
    }

    Console.WriteLine($"[ForwardedHeaders] Loaded {options.KnownProxies.Count} known proxies and {options.KnownIPNetworks.Count} known networks.");
});
#endregion


var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var services = scope.ServiceProvider;
    var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
    var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole<Guid>>>();

    try
    {
        var dbContext = services.GetRequiredService<AppDbContext>();
        Console.WriteLine("Applying database migrations...");
        await dbContext.Database.MigrateAsync();
        Console.WriteLine("Database migrations applied successfully.");

        await RoleSeeder.SeedRolesAsync(services);

        await IdentitySeeder.SeedAsync(userManager, roleManager, app.Configuration);
    }
    catch (Exception ex)
    {
        Console.WriteLine($"An error occurred while migrating or seeding the database: {ex.Message}");
        throw;
    }
}
// Must run first: everything below (HTTPS redirection, rate limiting) reads the client IP/scheme.
app.UseForwardedHeaders();
// /health is probed over plain HTTP from inside the container (curl http://localhost:8080/health)
// and must answer directly rather than redirect.
app.UseWhen(context => !context.Request.Path.StartsWithSegments("/health"),
    branch => branch.UseHttpsRedirection());
var contentTypeProvider = new Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider();
contentTypeProvider.Mappings[".m4a"] = "audio/mp4";
contentTypeProvider.Mappings[".aac"] = "audio/aac";

app.UseStaticFiles(new StaticFileOptions
{
    ContentTypeProvider = contentTypeProvider,
    OnPrepareResponse = ctx =>
    {
        ctx.Context.Response.Headers.Append("Cache-Control", "public,max-age=604800");
    }
});
if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
}
else
{
    app.UseExceptionHandler(errorApp =>
    {
        errorApp.Run(async context =>
        {
            context.Response.StatusCode = 500;
            context.Response.ContentType = "application/json";
            var response = new
            {
                statusCode = 500,
                succeeded = false,
                message = "An unexpected internal server error occurred.",
                errorCode = ErrorCodes.InternalError,
                errors = new List<string>(),
                data = (object?)null
            };
            await context.Response.WriteAsJsonAsync(response);
        });
    });
}

app.UseWebSockets();
// CORS runs first so preflight OPTIONS requests are answered without spending a rate-limit permit,
// and a 429 still carries CORS headers, so the browser reports it instead of an opaque network failure.
app.UseCors("CorsPolicy");
app.UseRateLimiter();

app.UseAuthentication();
app.UseAuthorization();
app.UseSessionTracking();
app.UseDeviceBlocking();

// Swagger is always on in Development. Elsewhere it is off unless Swagger:Enabled is true, and then
// it sits behind Basic auth: unguarded it publishes the full API surface, admin endpoints included,
// to anyone who finds the URL.
var swaggerEnabled = app.Environment.IsDevelopment() || app.Configuration.GetValue<bool>("Swagger:Enabled");
if (swaggerEnabled)
{
    var swaggerUser = app.Configuration["Swagger:Username"];
    var swaggerPassword = app.Configuration["Swagger:Password"];
    var hasSwaggerCredentials = !string.IsNullOrWhiteSpace(swaggerUser) && !string.IsNullOrWhiteSpace(swaggerPassword);

    if (!app.Environment.IsDevelopment() && (!hasSwaggerCredentials || swaggerPassword!.Length < 12))
    {
        throw new InvalidOperationException(
            "Swagger:Enabled is true but Swagger:Username / Swagger:Password are missing or the password is shorter than 12 characters. " +
            "Set Swagger__Username and Swagger__Password in .env, or set Swagger__Enabled=false.");
    }

    if (hasSwaggerCredentials)
    {
        app.UseSwaggerBasicAuth(swaggerUser!, swaggerPassword!);
    }

    app.UseSwagger(options =>
    {
        options.RouteTemplate = "swagger/{documentName}/swagger.json";
    });

    app.UseSwaggerUI(c =>
    {
        c.SwaggerEndpoint("/swagger/v1/swagger.json", "Cocorra API v1");
        c.RoutePrefix = "swagger";
        c.DocumentTitle = "Cocorra API Documentation";
    });
}

app.MapHub<RoomHub>("/hubs/rooms");
app.MapHub<ChatHub>("/hubs/chat");
app.MapHub<Cocorra.API.Hubs.SupportHub>("/hubs/support");
app.MapHub<Cocorra.API.Hubs.TextRoomHub>("/hubs/text-rooms");
app.MapControllers();
// Anonymous and exempt from the global per-IP rate limit: the healthcheck polls it every few
// seconds from one address, and a 429 would read as "unhealthy" and trigger a rollback.
app.MapHealthChecks("/health")
    .AllowAnonymous()
    .DisableRateLimiting();
// Public account-deletion page required by Google Play (reachable without the app).
// Served from a clean URL with no-cache so policy-text changes are picked up immediately,
// unlike wwwroot static files which are cached for a week.
app.MapGet("/delete-account", (IWebHostEnvironment env, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-cache";
    return Results.File(Path.Combine(env.WebRootPath, "Html", "deleteAccount.html"), "text/html; charset=utf-8");
});
// The Docker healthcheck requests "/", so it must answer 200 in every environment; only
// Development redirects to Swagger, which is not mapped anywhere else.
app.MapGet("/", context =>
{
    if (!app.Environment.IsDevelopment())
    {
        context.Response.ContentType = "text/plain";
        return context.Response.WriteAsync("Cocorra API is running.");
    }

    context.Response.ContentType = "text/html";
    return context.Response.WriteAsync(@"<!DOCTYPE html>
<html>
<head>
    <title>Cocorra API</title>
    <meta http-equiv=""refresh"" content=""0;url=/swagger"" />
</head>
<body>
    <p>Welcome to Cocorra API - System is Running Successfully!</p>
    <p>Redirecting to <a href=""/swagger"">Swagger API Documentation</a>...</p>
</body>
</html>");
});

app.Run();
