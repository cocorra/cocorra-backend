using System;
using System.Linq;
using System.Threading.Tasks;
using Cocorra.DAL.AppMetaData;
using Cocorra.DAL.Data;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.UserRepository;
using Cocorra.Tests.Helpers;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Cocorra.Tests;

public sealed class PreferredLanguageSqlServerTests
{
    private const string PreviousMigration = "20261222104338_TrackPrivateChatReports";

    [LocalDbFact]
    public async Task Migration_AddUserPreferredLanguage_BackfillsAllowsLegacyInsertMatchesSchemaAndDropsOnDown()
    {
        var dbName = $"CocorraPrefLangMigIT_{Guid.NewGuid():N}";
        var connectionString =
            $@"Server=(localdb)\MSSQLLocalDB;Database={dbName};Trusted_Connection=True;TrustServerCertificate=True;MultipleActiveResultSets=True";
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer(connectionString, sql => sql.MigrationsAssembly("Cocorra.DAL"))
            .Options;

        var legacyBeforeId = Guid.NewGuid();
        var legacyAfterId = Guid.NewGuid();
        var now = new DateTime(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);

        try
        {
            await using (var db = new AppDbContext(options))
            {
                var migrator = db.GetService<IMigrator>();
                await migrator.MigrateAsync(PreviousMigration);

                await db.Database.ExecuteSqlInterpolatedAsync($@"
                    INSERT INTO [AspNetUsers]
                        ([Id], [AccessFailedCount], [Age], [CreateAt], [Email], [EmailConfirmed], [FirstName], [LastName],
                         [LockoutEnabled], [NormalizedEmail], [NormalizedUserName], [PhoneNumberConfirmed],
                         [RefreshTokenExpiryTime], [SecurityStamp], [Status], [TwoFactorEnabled], [UserName])
                    VALUES
                        ({legacyBeforeId}, 0, 28, {now}, {"legacy-before@mig.test"}, 1, {"Legacy"}, {"Before"},
                         0, {"LEGACY-BEFORE@MIG.TEST"}, {"LEGACY-BEFORE@MIG.TEST"}, 0,
                         {now}, {Guid.NewGuid().ToString()}, {(int)UserStatus.Active}, 0, {"legacy-before@mig.test"});");

                await migrator.MigrateAsync();
            }

            // Legacy row created before the migration receives 'ar'.
            await using (var verifyDb = new AppDbContext(options))
            {
                var beforeUser = await verifyDb.Users.AsNoTracking().SingleAsync(u => u.Id == legacyBeforeId);
                Assert.Equal(SupportedLanguages.Arabic, beforeUser.PreferredLanguage);

                // An INSERT from the previous release omitting PreferredLanguage succeeds and defaults to 'ar'.
                await verifyDb.Database.ExecuteSqlInterpolatedAsync($@"
                    INSERT INTO [AspNetUsers]
                        ([Id], [AccessFailedCount], [Age], [CreateAt], [Email], [EmailConfirmed], [FirstName], [LastName],
                         [LockoutEnabled], [NormalizedEmail], [NormalizedUserName], [PhoneNumberConfirmed],
                         [RefreshTokenExpiryTime], [SecurityStamp], [Status], [TwoFactorEnabled], [UserName])
                    VALUES
                        ({legacyAfterId}, 0, 25, {now}, {"legacy-after@mig.test"}, 1, {"Legacy"}, {"After"},
                         0, {"LEGACY-AFTER@MIG.TEST"}, {"LEGACY-AFTER@MIG.TEST"}, 0,
                         {now}, {Guid.NewGuid().ToString()}, {(int)UserStatus.Active}, 0, {"legacy-after@mig.test"});");
            }

            await using (var verifyAfterDb = new AppDbContext(options))
            {
                var afterUser = await verifyAfterDb.Users.AsNoTracking().SingleAsync(u => u.Id == legacyAfterId);
                Assert.Equal(SupportedLanguages.Arabic, afterUser.PreferredLanguage);
            }

            // Schema check: nvarchar(5) NOT NULL with default constraint 'ar'.
            await using (var conn = new SqlConnection(connectionString))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    SELECT t.name, c.max_length, c.is_nullable, dc.definition
                    FROM sys.columns c
                    JOIN sys.types t ON c.user_type_id = t.user_type_id
                    LEFT JOIN sys.default_constraints dc ON c.default_object_id = dc.object_id
                    WHERE c.object_id = OBJECT_ID(N'[dbo].[AspNetUsers]')
                      AND c.name = N'PreferredLanguage';";

                await using var reader = await cmd.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal("nvarchar", reader.GetString(0));
                Assert.Equal(10, reader.GetInt16(1)); // nvarchar(5) = 10 bytes
                Assert.False(reader.GetBoolean(2));
                Assert.False(reader.IsDBNull(3));
                Assert.Contains("ar", reader.GetString(3));
            }

            // Down removes the column cleanly.
            await using (var downDb = new AppDbContext(options))
            {
                var migrator = downDb.GetService<IMigrator>();
                await migrator.MigrateAsync(PreviousMigration);
            }

            await using (var conn = new SqlConnection(connectionString))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    SELECT COUNT(*)
                    FROM sys.columns
                    WHERE object_id = OBJECT_ID(N'[dbo].[AspNetUsers]')
                      AND name = N'PreferredLanguage';";

                var count = (int)(await cmd.ExecuteScalarAsync())!;
                Assert.Equal(0, count);
            }
        }
        finally
        {
            await using var cleanupDb = new AppDbContext(options);
            await cleanupDb.Database.EnsureDeletedAsync();
        }
    }

    [LocalDbFact]
    public async Task PreferredLanguage_PersistenceAndConcurrentUserManagerUpdate_PreservesEnglishAndStamps()
    {
        var dbName = $"CocorraPrefLangConcIT_{Guid.NewGuid():N}";
        var connectionString =
            $@"Server=(localdb)\MSSQLLocalDB;Database={dbName};Trusted_Connection=True;TrustServerCertificate=True;MultipleActiveResultSets=True";

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o =>
            o.UseSqlServer(connectionString, sql =>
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

        await using var provider = services.BuildServiceProvider();
        try
        {
            await using (var initScope = provider.CreateAsyncScope())
            {
                var db = initScope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.Database.MigrateAsync();
            }

            // 1. Inserting with "en" persists "en" across a fresh context (ValueGeneratedNever).
            var englishUserId = Guid.NewGuid();
            await using (var createScope = provider.CreateAsyncScope())
            {
                var um = createScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                var englishUser = new ApplicationUser
                {
                    Id = englishUserId,
                    UserName = "en-insert@sql.test",
                    Email = "en-insert@sql.test",
                    FirstName = "English",
                    LastName = "User",
                    Age = 25,
                    Status = UserStatus.Active,
                    PreferredLanguage = SupportedLanguages.English
                };
                Assert.True((await um.CreateAsync(englishUser, "Password123")).Succeeded);
            }

            await using (var verifyEnScope = provider.CreateAsyncScope())
            {
                var db = verifyEnScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var persisted = await db.Users.AsNoTracking().SingleAsync(u => u.Id == englishUserId);
                Assert.Equal(SupportedLanguages.English, persisted.PreferredLanguage);
            }

            // 2. Concurrent stale UserManager.UpdateAsync succeeds AND keeps "en" while stamps stay untouched by SetPreferredLanguageAsync.
            var raceUserId = Guid.NewGuid();
            string originalConcurrencyStamp;
            string originalSecurityStamp;
            await using (var seedScope = provider.CreateAsyncScope())
            {
                var um = seedScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                var raceUser = new ApplicationUser
                {
                    Id = raceUserId,
                    UserName = "race@sql.test",
                    Email = "race@sql.test",
                    FirstName = "Race",
                    LastName = "User",
                    Age = 29,
                    Bio = "Initial bio",
                    Status = UserStatus.Active,
                    PreferredLanguage = SupportedLanguages.Arabic
                };
                Assert.True((await um.CreateAsync(raceUser, "Password123")).Succeeded);
                originalConcurrencyStamp = raceUser.ConcurrencyStamp!;
                originalSecurityStamp = raceUser.SecurityStamp!;
            }

            await using (var staleScope = provider.CreateAsyncScope())
            {
                var staleUserManager = staleScope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                var staleEntity = await staleUserManager.FindByIdAsync(raceUserId.ToString());
                Assert.NotNull(staleEntity);
                Assert.Equal(SupportedLanguages.Arabic, staleEntity!.PreferredLanguage);

                // Separate request switches language to "en" via repository ExecuteUpdateAsync.
                await using (var langScope = provider.CreateAsyncScope())
                {
                    var repo = new UserRepository(langScope.ServiceProvider.GetRequiredService<AppDbContext>());
                    Assert.True(await repo.SetPreferredLanguageAsync(raceUserId, SupportedLanguages.English));
                }

                // Verify stamps did not rotate and "en" was persisted.
                await using (var stampCheckScope = provider.CreateAsyncScope())
                {
                    var db = stampCheckScope.ServiceProvider.GetRequiredService<AppDbContext>();
                    var afterLang = await db.Users.AsNoTracking().SingleAsync(u => u.Id == raceUserId);
                    Assert.Equal(SupportedLanguages.English, afterLang.PreferredLanguage);
                    Assert.Equal(originalConcurrencyStamp, afterLang.ConcurrencyStamp);
                    Assert.Equal(originalSecurityStamp, afterLang.SecurityStamp);
                }

                // Now the stale entity finishes its concurrent profile/token update.
                staleEntity.Bio = "Updated bio from stale entity";
                staleEntity.RefreshToken = "fresh-refresh-token";
                var updateResult = await staleUserManager.UpdateAsync(staleEntity);
                Assert.True(updateResult.Succeeded, string.Join(", ", updateResult.Errors.Select(e => e.Description)));
            }

            // Fresh context sees both the concurrent bio/token update AND PreferredLanguage == "en".
            await using (var finalScope = provider.CreateAsyncScope())
            {
                var db = finalScope.ServiceProvider.GetRequiredService<AppDbContext>();
                var finalRow = await db.Users.AsNoTracking().SingleAsync(u => u.Id == raceUserId);
                Assert.Equal("Updated bio from stale entity", finalRow.Bio);
                Assert.Equal("fresh-refresh-token", finalRow.RefreshToken);
                Assert.Equal(SupportedLanguages.English, finalRow.PreferredLanguage);
            }
        }
        finally
        {
            await using var cleanupScope = provider.CreateAsyncScope();
            var db = cleanupScope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.EnsureDeletedAsync();
        }
    }
}
