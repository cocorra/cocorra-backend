using Cocorra.DAL.Data;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.RoomRepository;
using Cocorra.Tests.Helpers;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Cocorra.Tests;

public sealed class SpeakingTimeRoomRepositorySqlServerTests
{
    [LocalDbFact]
    public async Task SpeakingTimeRepositoryMethods_WorkAgainstSqlServer()
    {
        var dbName = $"CocorraSpeakingTimeIT_{Guid.NewGuid():N}";
        var connectionString =
            $@"Server=(localdb)\MSSQLLocalDB;Database={dbName};Trusted_Connection=True;TrustServerCertificate=True;MultipleActiveResultSets=True";
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer(connectionString, sql =>
            {
                sql.MigrationsAssembly("Cocorra.DAL");
                sql.EnableRetryOnFailure(3, TimeSpan.FromSeconds(3), null);
            })
            .Options;

        var now = new DateTime(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc);
        var hostId = Guid.NewGuid();
        var activeSpeakerId = Guid.NewGuid();
        var selfMuteSpeakerId = Guid.NewGuid();
        var mutedExhaustedId = Guid.NewGuid();
        var mutedWithExtraTimeId = Guid.NewGuid();
        var liveRoomId = Guid.NewGuid();
        var endedRoomId = Guid.NewGuid();

        try
        {
            await using (var db = new AppDbContext(options))
            {
                await db.Database.MigrateAsync();

                db.Users.AddRange(
                    NewUser(hostId, "Host", "User", now),
                    NewUser(activeSpeakerId, "Sara", "Ali", now),
                    NewUser(selfMuteSpeakerId, "Mona", "Nour", now),
                    NewUser(mutedExhaustedId, "Dina", "Adel", now),
                    NewUser(mutedWithExtraTimeId, "Laila", "Samir", now));

                db.Rooms.AddRange(
                    NewRoom(liveRoomId, hostId, RoomStatus.Live, now),
                    NewRoom(endedRoomId, hostId, RoomStatus.Ended, now));

                db.RoomParticipants.AddRange(
                    new RoomParticipant
                    {
                        RoomId = liveRoomId,
                        UserId = hostId,
                        Status = ParticipantStatus.Active,
                        IsOnStage = true,
                        IsMuted = false,
                        TotalSpokenSeconds = 900,
                        LastUnmutedAt = now.AddMinutes(-15),
                        JoinedAt = now.AddMinutes(-20)
                    },
                    new RoomParticipant
                    {
                        RoomId = liveRoomId,
                        UserId = activeSpeakerId,
                        Status = ParticipantStatus.Active,
                        IsOnStage = true,
                        IsMuted = false,
                        IsHandRaised = true,
                        TotalSpokenSeconds = 200,
                        LastUnmutedAt = now.AddSeconds(-110),
                        ExtraMinutesGranted = 0,
                        JoinedAt = now.AddMinutes(-10)
                    },
                    new RoomParticipant
                    {
                        RoomId = liveRoomId,
                        UserId = selfMuteSpeakerId,
                        Status = ParticipantStatus.Active,
                        IsOnStage = true,
                        IsMuted = false,
                        TotalSpokenSeconds = 50,
                        LastUnmutedAt = now.AddSeconds(-40),
                        ExtraMinutesGranted = 0,
                        JoinedAt = now.AddMinutes(-10)
                    },
                    new RoomParticipant
                    {
                        RoomId = liveRoomId,
                        UserId = mutedExhaustedId,
                        Status = ParticipantStatus.Active,
                        IsOnStage = true,
                        IsMuted = true,
                        TotalSpokenSeconds = 300,
                        LastUnmutedAt = null,
                        ExtraMinutesGranted = 0,
                        JoinedAt = now.AddMinutes(-10)
                    },
                    new RoomParticipant
                    {
                        RoomId = liveRoomId,
                        UserId = mutedWithExtraTimeId,
                        Status = ParticipantStatus.Active,
                        IsOnStage = true,
                        IsMuted = true,
                        TotalSpokenSeconds = 300,
                        LastUnmutedAt = null,
                        ExtraMinutesGranted = 1,
                        JoinedAt = now.AddMinutes(-10)
                    },
                    new RoomParticipant
                    {
                        RoomId = endedRoomId,
                        UserId = mutedExhaustedId,
                        Status = ParticipantStatus.Active,
                        IsOnStage = true,
                        IsMuted = true,
                        TotalSpokenSeconds = 500,
                        LastUnmutedAt = null,
                        JoinedAt = now.AddMinutes(-10)
                    });

                await db.SaveChangesAsync();
            }

            await using (var db = new AppDbContext(options))
            {
                var repo = new RoomRepository(db);

                var unmutedSpeakers = await repo.GetActiveUnmutedStageSpeakersAsync();
                Assert.Equal(2, unmutedSpeakers.Count);
                Assert.Contains(unmutedSpeakers, s => s.UserId == activeSpeakerId && s.FirstName == "Sara");
                Assert.Contains(unmutedSpeakers, s => s.UserId == selfMuteSpeakerId);
                Assert.DoesNotContain(unmutedSpeakers, s => s.UserId == hostId);

                var activeRow = unmutedSpeakers.Single(s => s.UserId == activeSpeakerId);

                var mismatchedExtra = await repo.TryEndExhaustedSpeakerTurnAsync(
                    new EndSpeakerTurnRequest(liveRoomId, activeSpeakerId, activeRow.LastUnmutedAt, 1, 110));
                Assert.False(mismatchedExtra);

                var ended = await repo.TryEndExhaustedSpeakerTurnAsync(
                    new EndSpeakerTurnRequest(liveRoomId, activeSpeakerId, activeRow.LastUnmutedAt, 0, 110));
                Assert.True(ended);

                var endedTwice = await repo.TryEndExhaustedSpeakerTurnAsync(
                    new EndSpeakerTurnRequest(liveRoomId, activeSpeakerId, activeRow.LastUnmutedAt, 0, 110));
                Assert.False(endedTwice);

                var selfMuteRow = unmutedSpeakers.Single(s => s.UserId == selfMuteSpeakerId);
                var selfMuted = await repo.TrySelfMuteSpeakerTurnAsync(
                    new MuteSpeakerTurnRequest(liveRoomId, selfMuteSpeakerId, selfMuteRow.LastUnmutedAt, 40));
                Assert.True(selfMuted);

                var exhaustedMuted = await repo.GetExhaustedMutedStageSpeakersAsync();
                Assert.Equal(2, exhaustedMuted.Count);
                Assert.Contains(exhaustedMuted, s => s.RoomId == liveRoomId && s.UserId == activeSpeakerId);
                Assert.Contains(exhaustedMuted, s => s.RoomId == liveRoomId && s.UserId == mutedExhaustedId);
                Assert.DoesNotContain(exhaustedMuted, s => s.UserId == mutedWithExtraTimeId);
                Assert.DoesNotContain(exhaustedMuted, s => s.UserId == selfMuteSpeakerId);
                Assert.DoesNotContain(exhaustedMuted, s => s.RoomId == endedRoomId);

                // Exercise TryGrantExtraTimeAsync (with EnableRetryOnFailure), GetFreshSpeakerTurnStateAsync,
                // and TryUnmuteSpeakerTurnAsync against real SQL Server.
                Assert.Null(await repo.TryGrantExtraTimeAsync(
                    new GrantExtraTimeRequest(liveRoomId, mutedExhaustedId, 2, ExpectedIsMuted: false)));
                Assert.Equal(2, await repo.TryGrantExtraTimeAsync(
                    new GrantExtraTimeRequest(liveRoomId, mutedExhaustedId, 2, ExpectedIsMuted: true)));
                Assert.Equal(5, await repo.TryGrantExtraTimeAsync(
                    new GrantExtraTimeRequest(liveRoomId, mutedExhaustedId, 3, ExpectedIsMuted: true)));

                var freshState = await repo.GetFreshSpeakerTurnStateAsync(liveRoomId, mutedExhaustedId);
                Assert.NotNull(freshState);
                Assert.Equal(RoomStatus.Live, freshState!.RoomStatus);
                Assert.Equal(5, freshState.ExtraMinutesGranted);
                Assert.True(freshState.IsMuted);

                var unmuteTime = now.AddSeconds(5);
                Assert.False(await repo.TryUnmuteSpeakerTurnAsync(
                    new UnmuteSpeakerTurnRequest(liveRoomId, mutedExhaustedId, 6, 300, unmuteTime)));
                Assert.False(await repo.TryUnmuteSpeakerTurnAsync(
                    new UnmuteSpeakerTurnRequest(endedRoomId, mutedExhaustedId, 0, 500, unmuteTime)));
                Assert.True(await repo.TryUnmuteSpeakerTurnAsync(
                    new UnmuteSpeakerTurnRequest(liveRoomId, mutedExhaustedId, 4, 300, unmuteTime)));
                Assert.False(await repo.TryUnmuteSpeakerTurnAsync(
                    new UnmuteSpeakerTurnRequest(liveRoomId, mutedExhaustedId, 5, 300, unmuteTime)));
            }

            await using (var dbA = new AppDbContext(options))
            await using (var dbB = new AppDbContext(options))
            {
                var repoA = new RoomRepository(dbA);
                var tracked = await repoA.GetParticipantAsync(liveRoomId, activeSpeakerId);
                Assert.NotNull(tracked);

                await dbB.RoomParticipants
                    .Where(p => p.RoomId == liveRoomId && p.UserId == activeSpeakerId)
                    .ExecuteUpdateAsync(s => s.SetProperty(p => p.ExtraMinutesGranted, 3));
                await dbB.Users
                    .Where(u => u.Id == activeSpeakerId)
                    .ExecuteUpdateAsync(s => s.SetProperty(u => u.FirstName, "UpdatedOnSqlServer"));

                tracked!.IsHandRaised = false;
                await repoA.UpdateParticipantAsync(tracked);
                await repoA.SaveChangesAsync();
            }

            // ResetParticipantStageStateAsync must write unchanged reset columns over a concurrent
            // unmute while leaving concurrent ExtraMinutesGranted untouched.
            await using (var dbA = new AppDbContext(options))
            await using (var dbB = new AppDbContext(options))
            {
                var repoA = new RoomRepository(dbA);
                var tracked = await repoA.GetParticipantAsync(liveRoomId, mutedWithExtraTimeId);
                Assert.NotNull(tracked);

                await dbB.RoomParticipants
                    .Where(p => p.RoomId == liveRoomId && p.UserId == mutedWithExtraTimeId)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(p => p.IsMuted, false)
                        .SetProperty(p => p.LastUnmutedAt, now.AddSeconds(10))
                        .SetProperty(p => p.ExtraMinutesGranted, 6));

                await repoA.ResetParticipantStageStateAsync(tracked!);
                await repoA.SaveChangesAsync();
            }

            await using (var verifyDb = new AppDbContext(options))
            {
                var storedParticipant = await verifyDb.RoomParticipants.AsNoTracking()
                    .SingleAsync(p => p.RoomId == liveRoomId && p.UserId == activeSpeakerId);
                var storedUser = await verifyDb.Users.AsNoTracking()
                    .SingleAsync(u => u.Id == activeSpeakerId);
                var resetParticipant = await verifyDb.RoomParticipants.AsNoTracking()
                    .SingleAsync(p => p.RoomId == liveRoomId && p.UserId == mutedWithExtraTimeId);

                Assert.False(storedParticipant.IsHandRaised);
                Assert.True(storedParticipant.IsMuted);
                Assert.Null(storedParticipant.LastUnmutedAt);
                Assert.Equal(310, storedParticipant.TotalSpokenSeconds, precision: 2);
                Assert.Equal(3, storedParticipant.ExtraMinutesGranted);
                Assert.Equal("UpdatedOnSqlServer", storedUser.FirstName);

                Assert.False(resetParticipant.IsOnStage);
                Assert.True(resetParticipant.IsMuted);
                Assert.False(resetParticipant.IsHandRaised);
                Assert.Null(resetParticipant.LastUnmutedAt);
                Assert.Equal(6, resetParticipant.ExtraMinutesGranted);
                Assert.Equal(300, resetParticipant.TotalSpokenSeconds, precision: 2);
            }
        }
        finally
        {
            await DropDatabaseIfExistsAsync(dbName);
        }
    }

    private static ApplicationUser NewUser(Guid id, string firstName, string lastName, DateTime now) => new()
    {
        Id = id,
        FirstName = firstName,
        LastName = lastName,
        UserName = $"u-{id:N}",
        NormalizedUserName = $"U-{id:N}".ToUpperInvariant(),
        Email = $"u-{id:N}@cocorra.test",
        NormalizedEmail = $"U-{id:N}@COCORRA.TEST",
        Status = UserStatus.Active,
        CreatedAt = now
    };

    private static Room NewRoom(Guid id, Guid hostId, RoomStatus status, DateTime now) => new()
    {
        Id = id,
        HostId = hostId,
        RoomTitle = "SQL Server Room",
        Status = status,
        Category = RoomCategory.MentalHealth,
        DefaultSpeakerDurationMinutes = 5,
        DurationHours = 2,
        TotalCapacity = 50,
        StageCapacity = 5,
        CreatedAt = now.AddMinutes(-30),
        StartDate = now.AddMinutes(-30),
        WentLiveAt = status == RoomStatus.Live ? now.AddMinutes(-30) : null
    };

    private static async Task DropDatabaseIfExistsAsync(string dbName)
    {
        try
        {
            await using var conn = new SqlConnection(LocalDbFactAttribute.ServerConnectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $@"
                IF DB_ID(N'{dbName}') IS NOT NULL
                BEGIN
                    ALTER DATABASE [{dbName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                    DROP DATABASE [{dbName}];
                END;";
            await cmd.ExecuteNonQueryAsync();
        }
        catch (SqlException)
        {
        }
    }
}
