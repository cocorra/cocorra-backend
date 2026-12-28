using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Cocorra.BLL.Services.EventTracking;
using Cocorra.BLL.Services.FriendService;
using Cocorra.BLL.Services.NotificationService;
using Cocorra.DAL.Data;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.FriendRepository;
using Cocorra.DAL.Repository.NotificationRepository;
using Cocorra.Tests.Helpers;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Cocorra.Tests;

public sealed class FriendServiceSqlServerTests
{
    private static ServiceProvider BuildRetryingProvider(string connectionString)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(options =>
            options.UseSqlServer(connectionString, sql =>
            {
                sql.MigrationsAssembly("Cocorra.DAL");
                sql.EnableRetryOnFailure(3, TimeSpan.FromSeconds(3), null);
            }));
        services.AddIdentity<ApplicationUser, IdentityRole<Guid>>(options =>
        {
            options.User.RequireUniqueEmail = true;
            options.Password.RequireDigit = false;
            options.Password.RequiredLength = 6;
            options.Password.RequireNonAlphanumeric = false;
            options.Password.RequireUppercase = false;
            options.Password.RequireLowercase = false;
        })
        .AddEntityFrameworkStores<AppDbContext>()
        .AddDefaultTokenProviders();

        return services.BuildServiceProvider();
    }

    private static async Task<ApplicationUser> SeedUserAsync(
        IServiceProvider provider,
        string firstName,
        string? fcmToken)
    {
        await using var scope = provider.CreateAsyncScope();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var id = Guid.NewGuid();
        var email = $"{firstName.ToLowerInvariant()}-{id:N}@sql.test";
        var user = new ApplicationUser
        {
            Id = id,
            UserName = email,
            Email = email,
            FirstName = firstName,
            LastName = "Tester",
            Age = 25,
            Status = UserStatus.Active,
            EmailConfirmed = true,
            FcmToken = fcmToken
        };
        var created = await userManager.CreateAsync(user, "Password123");
        Assert.True(created.Succeeded, string.Join(", ", created.Errors.Select(e => e.Description)));
        return user;
    }

    [LocalDbFact]
    public async Task SendAndRespondFriendRequest_WithEnableRetryOnFailure_PersistsStateAndNotifications()
    {
        var dbName = $"CocorraFriendsRetryIT_{Guid.NewGuid():N}";
        var connectionString =
            $@"Server=(localdb)\MSSQLLocalDB;Database={dbName};Trusted_Connection=True;TrustServerCertificate=True;MultipleActiveResultSets=True";

        await using var provider = BuildRetryingProvider(connectionString);
        try
        {
            await using (var initScope = provider.CreateAsyncScope())
            {
                var db = initScope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.Database.MigrateAsync();
            }

            var alice = await SeedUserAsync(provider, "Alice", "fcm-alice");
            var bob = await SeedUserAsync(provider, "Bob", "fcm-bob");
            var charlie = await SeedUserAsync(provider, "Charlie", "fcm-charlie");

            var pushMock = new Mock<IPushNotificationService>();
            var eventsMock = new Mock<IEventTracker>();

            // 1. SendFriendRequestAsync (Alice -> Bob) under EnableRetryOnFailure
            await using (var sendScope = provider.CreateAsyncScope())
            {
                var db = sendScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var service = new FriendService(
                    new FriendRepository(db),
                    new NotificationRepository(db),
                    sendScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(),
                    pushMock.Object,
                    eventsMock.Object,
                    NullLogger<FriendService>.Instance);

                var sendResult = await service.SendFriendRequestAsync(alice.Id, bob.Id);
                Assert.True(sendResult.Succeeded, sendResult.Message);
                Assert.Equal(HttpStatusCode.OK, sendResult.StatusCode);
                Assert.Equal("Friend request sent successfully.", sendResult.Data);
            }

            // Verify persisted FriendRequest and Notification in a fresh scope
            await using (var verifySendScope = provider.CreateAsyncScope())
            {
                var db = verifySendScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var req = await db.FriendRequests.AsNoTracking()
                    .SingleAsync(f => f.SenderId == alice.Id && f.ReceiverId == bob.Id);
                Assert.Equal(FriendRequestStatus.Pending, req.Status);

                var notif = await db.Notifications.AsNoTracking()
                    .SingleAsync(n => n.UserId == bob.Id && n.Type == NotificationType.FriendRequest);
                Assert.Equal(req.Id, notif.ReferenceId);
            }

            // 2. RespondToFriendRequestAsync (Bob accepts Alice) under EnableRetryOnFailure
            await using (var acceptScope = provider.CreateAsyncScope())
            {
                var db = acceptScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var service = new FriendService(
                    new FriendRepository(db),
                    new NotificationRepository(db),
                    acceptScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(),
                    pushMock.Object,
                    eventsMock.Object,
                    NullLogger<FriendService>.Instance);

                var acceptResult = await service.RespondToFriendRequestAsync(bob.Id, alice.Id, accept: true);
                Assert.True(acceptResult.Succeeded, acceptResult.Message);
                Assert.Equal(HttpStatusCode.OK, acceptResult.StatusCode);
                Assert.Equal("Friend request accepted.", acceptResult.Data);
            }

            await using (var verifyAcceptScope = provider.CreateAsyncScope())
            {
                var db = verifyAcceptScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var req = await db.FriendRequests.AsNoTracking()
                    .SingleAsync(f => f.SenderId == alice.Id && f.ReceiverId == bob.Id);
                Assert.Equal(FriendRequestStatus.Accepted, req.Status);

                var acceptNotif = await db.Notifications.AsNoTracking()
                    .SingleAsync(n => n.UserId == alice.Id && n.Type == NotificationType.FriendAccept);
                Assert.Equal(req.Id, acceptNotif.ReferenceId);
            }

            // 3. Reject then re-send path (Alice -> Charlie, Charlie rejects, Charlie re-sends to Alice)
            await using (var rejectFlowScope = provider.CreateAsyncScope())
            {
                var db = rejectFlowScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var service = new FriendService(
                    new FriendRepository(db),
                    new NotificationRepository(db),
                    rejectFlowScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(),
                    pushMock.Object,
                    eventsMock.Object,
                    NullLogger<FriendService>.Instance);

                Assert.True((await service.SendFriendRequestAsync(alice.Id, charlie.Id)).Succeeded);

                var rejectResult = await service.RespondToFriendRequestAsync(charlie.Id, alice.Id, accept: false);
                Assert.True(rejectResult.Succeeded, rejectResult.Message);
                Assert.Equal("Friend request rejected.", rejectResult.Data);

                var resendResult = await service.SendFriendRequestAsync(charlie.Id, alice.Id);
                Assert.True(resendResult.Succeeded, resendResult.Message);
            }

            await using (var verifyResendScope = provider.CreateAsyncScope())
            {
                var db = verifyResendScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var req = await db.FriendRequests.AsNoTracking()
                    .SingleAsync(f =>
                        (f.SenderId == charlie.Id && f.ReceiverId == alice.Id)
                        || (f.SenderId == alice.Id && f.ReceiverId == charlie.Id));
                Assert.Equal(charlie.Id, req.SenderId);
                Assert.Equal(alice.Id, req.ReceiverId);
                Assert.Equal(FriendRequestStatus.Pending, req.Status);
            }

            pushMock.Verify(p => p.SendPushNotificationAsync(
                "fcm-bob", It.IsAny<string>(), It.IsAny<string>(),
                It.Is<Dictionary<string, string>>(d => d["type"] == "general")), Times.Once);
            pushMock.Verify(p => p.SendPushNotificationAsync(
                "fcm-alice", It.IsAny<string>(), It.IsAny<string>(),
                It.Is<Dictionary<string, string>>(d => d["type"] == "general")), Times.Exactly(2));
            eventsMock.Verify(e => e.Track(EventTypes.FriendRequestSent, alice.Id, It.IsAny<object>()), Times.Exactly(2));
            eventsMock.Verify(e => e.Track(EventTypes.FriendRequestAccepted, bob.Id, It.IsAny<object>()), Times.Once);
        }
        finally
        {
            await using var cleanupScope = provider.CreateAsyncScope();
            var db = cleanupScope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.EnsureDeletedAsync();
        }
    }

    [LocalDbFact]
    public async Task SendAndRespondFriendRequest_OnFailure_RollsBackPersistedChangesAndSkipsEventsAndPush()
    {
        var dbName = $"CocorraFriendsRollbackIT_{Guid.NewGuid():N}";
        var connectionString =
            $@"Server=(localdb)\MSSQLLocalDB;Database={dbName};Trusted_Connection=True;TrustServerCertificate=True;MultipleActiveResultSets=True";

        await using var provider = BuildRetryingProvider(connectionString);
        try
        {
            await using (var initScope = provider.CreateAsyncScope())
            {
                var db = initScope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.Database.MigrateAsync();
            }

            var alice = await SeedUserAsync(provider, "Alice", "fcm-alice");
            var bob = await SeedUserAsync(provider, "Bob", "fcm-bob");
            var failingNotificationRepo = new Mock<INotificationRepository>();
            failingNotificationRepo
                .Setup(n => n.AddAsync(It.IsAny<Notification>()))
                .ThrowsAsync(new InvalidOperationException("Simulated notification failure"));

            var pushMock = new Mock<IPushNotificationService>();
            var eventsMock = new Mock<IEventTracker>();

            // 1. SendFriendRequestAsync fails on notification -> FriendRequest row must roll back.
            await using (var sendScope = provider.CreateAsyncScope())
            {
                var db = sendScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var service = new FriendService(
                    new FriendRepository(db),
                    failingNotificationRepo.Object,
                    sendScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(),
                    pushMock.Object,
                    eventsMock.Object,
                    NullLogger<FriendService>.Instance);

                var result = await service.SendFriendRequestAsync(alice.Id, bob.Id);
                Assert.False(result.Succeeded);
                Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
                Assert.Equal("An internal error occurred while processing the request.", result.Message);
            }

            await using (var verifySendScope = provider.CreateAsyncScope())
            {
                var db = verifySendScope.ServiceProvider.GetRequiredService<AppDbContext>();
                Assert.Empty(await db.FriendRequests.AsNoTracking().ToListAsync());
                Assert.Empty(await db.Notifications.AsNoTracking().ToListAsync());
            }

            // 2. Seed a Pending request; RespondToFriendRequestAsync fails on notification -> status stays Pending.
            await using (var seedReqScope = provider.CreateAsyncScope())
            {
                var db = seedReqScope.ServiceProvider.GetRequiredService<AppDbContext>();
                db.FriendRequests.Add(new FriendRequest
                {
                    SenderId = alice.Id,
                    ReceiverId = bob.Id,
                    Status = FriendRequestStatus.Pending,
                    CreatedAt = DateTime.UtcNow
                });
                await db.SaveChangesAsync();
            }

            await using (var respondScope = provider.CreateAsyncScope())
            {
                var db = respondScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var service = new FriendService(
                    new FriendRepository(db),
                    failingNotificationRepo.Object,
                    respondScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(),
                    pushMock.Object,
                    eventsMock.Object,
                    NullLogger<FriendService>.Instance);

                var result = await service.RespondToFriendRequestAsync(bob.Id, alice.Id, accept: true);
                Assert.False(result.Succeeded);
                Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
                Assert.Equal("Failed to respond to friend request.", result.Message);
            }

            await using (var verifyRespondScope = provider.CreateAsyncScope())
            {
                var db = verifyRespondScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var req = await db.FriendRequests.AsNoTracking().SingleAsync();
                Assert.Equal(FriendRequestStatus.Pending, req.Status);
                Assert.Empty(await db.Notifications.AsNoTracking().ToListAsync());
            }

            pushMock.Verify(p => p.SendPushNotificationAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()),
                Times.Never);
            eventsMock.Verify(e => e.Track(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<object>()), Times.Never);
        }
        finally
        {
            await using var cleanupScope = provider.CreateAsyncScope();
            var db = cleanupScope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.EnsureDeletedAsync();
        }
    }

    [LocalDbFact]
    public async Task SendFriendRequest_AfterTransientRetryOnRejectedRow_DoesNotReuseStaleTrackedEntities()
    {
        var dbName = $"CocorraFriendsRetrySafeIT_{Guid.NewGuid():N}";
        var connectionString =
            $@"Server=(localdb)\MSSQLLocalDB;Database={dbName};Trusted_Connection=True;TrustServerCertificate=True;MultipleActiveResultSets=True";

        await using var provider = BuildRetryingProvider(connectionString);
        try
        {
            await using (var initScope = provider.CreateAsyncScope())
            {
                var db = initScope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.Database.MigrateAsync();
            }

            var alice = await SeedUserAsync(provider, "Alice", "fcm-alice");
            var bob = await SeedUserAsync(provider, "Bob", "fcm-bob");

            await using (var seedScope = provider.CreateAsyncScope())
            {
                var db = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();
                db.FriendRequests.Add(new FriendRequest
                {
                    SenderId = bob.Id,
                    ReceiverId = alice.Id,
                    Status = FriendRequestStatus.Rejected,
                    CreatedAt = DateTime.UtcNow.AddDays(-1)
                });
                await db.SaveChangesAsync();
            }

            var pushMock = new Mock<IPushNotificationService>();
            var eventsMock = new Mock<IEventTracker>();

            await using (var retryScope = provider.CreateAsyncScope())
            {
                var db = retryScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var innerNotificationRepo = new NotificationRepository(db);
                var attempts = 0;
                var retryNotificationRepo = new Mock<INotificationRepository>();
                retryNotificationRepo
                    .Setup(n => n.AddAsync(It.IsAny<Notification>()))
                    .Returns<Notification>(n =>
                    {
                        attempts++;
                        if (attempts == 1)
                            throw new SimulatedTransientException();
                        return innerNotificationRepo.AddAsync(n);
                    });

                var retryFriendRepo = new RetryingOnceFriendRepository(db);
                var service = new FriendService(
                    retryFriendRepo,
                    retryNotificationRepo.Object,
                    retryScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>(),
                    pushMock.Object,
                    eventsMock.Object,
                    NullLogger<FriendService>.Instance);

                var result = await service.SendFriendRequestAsync(alice.Id, bob.Id);
                Assert.True(result.Succeeded, result.Message);
                Assert.Equal(2, attempts);
            }

            await using (var verifyScope = provider.CreateAsyncScope())
            {
                var db = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var req = await db.FriendRequests.AsNoTracking().SingleAsync();
                Assert.Equal(alice.Id, req.SenderId);
                Assert.Equal(bob.Id, req.ReceiverId);
                Assert.Equal(FriendRequestStatus.Pending, req.Status);
                Assert.Single(await db.Notifications.AsNoTracking().ToListAsync());
            }

            pushMock.Verify(p => p.SendPushNotificationAsync(
                "fcm-bob", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>>()),
                Times.Once);
            eventsMock.Verify(e => e.Track(EventTypes.FriendRequestSent, alice.Id, It.IsAny<object>()), Times.Once);
        }
        finally
        {
            await using var cleanupScope = provider.CreateAsyncScope();
            var db = cleanupScope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.EnsureDeletedAsync();
        }
    }

    private sealed class SimulatedTransientException : Exception;

    private sealed class RetryingOnceFriendRepository : FriendRepository, IFriendRepository
    {
        public RetryingOnceFriendRepository(AppDbContext dbContext) : base(dbContext) { }

        public new async Task<T> ExecuteInTransactionAsync<T>(Func<Task<(bool Commit, T Result)>> work)
        {
            try
            {
                return await base.ExecuteInTransactionAsync(work);
            }
            catch (SimulatedTransientException)
            {
                return await base.ExecuteInTransactionAsync(work);
            }
        }
    }
}
