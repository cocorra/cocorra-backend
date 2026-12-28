using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Cocorra.API.Controllers;
using Cocorra.BLL.Base;
using Cocorra.BLL.Services.AuditLogs;
using Cocorra.BLL.Services.EventTracking;
using Cocorra.BLL.Services.LiveKit;
using Cocorra.BLL.Services.NotificationService;
using Cocorra.BLL.Services.RoomCategoryService;
using Cocorra.BLL.Services.RoomInviteService;
using Cocorra.BLL.Services.RoomService;
using Cocorra.BLL.Services.Upload;
using Cocorra.DAL.Data;
using Cocorra.DAL.DTOS.RoomCategoryDto;
using Cocorra.DAL.DTOS.RoomDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.AuditLogRepository;
using Cocorra.DAL.Repository.RoomCategoryRepository;
using Cocorra.DAL.Repository.RoomRepository;
using Cocorra.Tests.Helpers;
using Cocorra.Tests.PrivateRooms;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.ModelBinding.Validation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Moq;
using System.Security.Claims;
using Xunit;

namespace Cocorra.Tests.RoomCategories;

public sealed class ManagedRoomCategoriesTests : IDisposable
{
    private readonly PrivateRoomTestHost _host = new();
    private readonly StaffActor _admin = new(Guid.NewGuid(), IsAdmin: true, Roles: AppRoles.Admin);

    public void Dispose() => _host.Dispose();

    private static JsonSerializerOptions ApiJsonOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter());
        options.Converters.Add(new UtcDateTimeJsonConverter());
        return options;
    }

    private async Task<TResult> WithCategoryServiceAsync<TResult>(Func<RoomCategoryService, Task<TResult>> action)
    {
        await using var scope = _host.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var audit = new AuditLogService(
            new AuditLogRepository(db),
            Mock.Of<IHttpContextAccessor>(),
            NullLogger<AuditLogService>.Instance);
        var service = new RoomCategoryService(new RoomCategoryRepository(db), audit, TimeProvider.System);
        return await action(service);
    }

    private async Task<Room> SeedRoomWithCategoryAsync(
        Guid hostId,
        string title,
        RoomStatus status,
        RoomCategory legacyCategory,
        int? categoryId,
        DateTime startDate,
        bool isPrivate = false,
        string? description = null)
    {
        var room = new Room
        {
            Id = Guid.NewGuid(),
            HostId = hostId,
            RoomTitle = title,
            Description = description,
            Status = status,
            IsPrivate = isPrivate,
            ShowInPublicFeed = true,
            RequireHostApproval = isPrivate,
            InviteToken = isPrivate ? InviteCodeGenerator.Generate() : null,
            Category = legacyCategory,
            CategoryId = categoryId,
            DurationHours = 2,
            TotalCapacity = 50,
            StageCapacity = 5,
            DefaultSpeakerDurationMinutes = 5,
            CreatedAt = startDate,
            StartDate = startDate,
            WentLiveAt = status == RoomStatus.Live ? startDate : null
        };

        await _host.WithDbAsync(async db =>
        {
            db.Rooms.Add(room);
            await db.SaveChangesAsync();
        });

        return room;
    }

    [Fact]
    public async Task AllFourReadDtos_PinBackwardCompatibleJsonAndPopulateBilingualCategoryFields()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Nour", "Adel");
        var guest = await _host.CreateUserAsync(AppRoles.User, "Hana", "Ali");
        var t0 = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);

        var createdCustom = await WithCategoryServiceAsync(s => s.CreateAsync(
            new CreateRoomCategoryDto { NameAr = "التربية", NameEn = "Parenting" }, _admin));
        Assert.True(createdCustom.Succeeded);
        var customId = createdCustom.Data!.Id;

        var renamedBuiltIn = await WithCategoryServiceAsync(s => s.UpdateAsync(
            RoomCategoryRules.MentalHealthId,
            new UpdateRoomCategoryDto { NameAr = "العافية النفسية", NameEn = "Mental Wellness", SortOrder = 2, IsActive = true },
            _admin));
        Assert.True(renamedBuiltIn.Succeeded);

        var customRoom = await SeedRoomWithCategoryAsync(host.Id, "Parenting Room", RoomStatus.Live, RoomCategory.Others, customId, t0.AddHours(3), isPrivate: true);
        var renamedRoom = await SeedRoomWithCategoryAsync(host.Id, "Wellness Room", RoomStatus.Live, RoomCategory.MentalHealth, 2, t0.AddHours(2), isPrivate: true);
        var legacyZeroRoom = await SeedRoomWithCategoryAsync(host.Id, "Legacy Zero", RoomStatus.Live, (RoomCategory)0, null, t0.AddHours(1), isPrivate: true);

        await _host.SeedParticipantAsync(customRoom.Id, host.Id, ParticipantStatus.Active, isOnStage: true);
        await _host.SeedParticipantAsync(renamedRoom.Id, host.Id, ParticipantStatus.Active, isOnStage: true);
        await _host.SeedParticipantAsync(legacyZeroRoom.Id, host.Id, ParticipantStatus.Active, isOnStage: true);

        var options = ApiJsonOptions();

        // 1. RoomSummaryDto (via public feed)
        var feed = await _host.WithRoomServiceAsync(s => s.GetRoomsFeedAsync(host.Id));
        Assert.True(feed.Succeeded);
        var feedById = feed.Data!.ToDictionary(r => r.Id);

        AssertCategoryFields(feedById[customRoom.Id], RoomCategory.Others, "Others", customId, "التربية", "Parenting");
        AssertCategoryFields(feedById[renamedRoom.Id], RoomCategory.MentalHealth, "MentalHealth", 2, "العافية النفسية", "Mental Wellness");
        AssertCategoryFields(feedById[legacyZeroRoom.Id], RoomCategory.Others, "Others", 3, "أخرى", "Others");

        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(feedById[customRoom.Id], options)))
        {
            var props = doc.RootElement.EnumerateObject().Select(p => p.Name).ToHashSet();
            Assert.Superset(
                new HashSet<string>
                {
                    "id", "roomTitle", "description", "status", "scheduledStartDate", "durationHours",
                    "category", "categoryName", "categoryId", "categoryNameAr", "categoryNameEn",
                    "listenersCount", "isReminderSetByMe", "isPrivate", "hostId", "hostName",
                    "hostProfilePicture", "roomImage"
                },
                props);
            Assert.Equal("Others", doc.RootElement.GetProperty("category").GetString());
            Assert.Equal("Others", doc.RootElement.GetProperty("categoryName").GetString());
            Assert.Equal(customId, doc.RootElement.GetProperty("categoryId").GetInt32());
            Assert.Equal("التربية", doc.RootElement.GetProperty("categoryNameAr").GetString());
            Assert.Equal("Parenting", doc.RootElement.GetProperty("categoryNameEn").GetString());
        }

        // 2. RoomStateDto
        foreach (var (room, expectedLegacy, expectedId, expectedAr, expectedEn) in new[]
        {
            (customRoom, RoomCategory.Others, customId, "التربية", "Parenting"),
            (renamedRoom, RoomCategory.MentalHealth, 2, "العافية النفسية", "Mental Wellness"),
            (legacyZeroRoom, RoomCategory.Others, 3, "أخرى", "Others")
        })
        {
            var state = await _host.WithRoomServiceAsync(s => s.GetRoomStateAsync(room.Id, host.Id));
            Assert.True(state.Succeeded, state.Message);
            Assert.Equal(expectedLegacy, state.Data!.Category);
            Assert.Equal(expectedLegacy.ToString(), state.Data.CategoryName);
            Assert.Equal(expectedId, state.Data.CategoryId);
            Assert.Equal(expectedAr, state.Data.CategoryNameAr);
            Assert.Equal(expectedEn, state.Data.CategoryNameEn);
        }

        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(
            (await _host.WithRoomServiceAsync(s => s.GetRoomStateAsync(customRoom.Id, host.Id))).Data!, options)))
        {
            var props = doc.RootElement.EnumerateObject().Select(p => p.Name).ToHashSet();
            Assert.Equal(
                new HashSet<string>
                {
                    "roomId", "roomTitle", "hostId", "hostName", "hostProfilePicture",
                    "totalCapacity", "stageCapacity",
                    "category", "categoryName", "categoryId", "categoryNameAr", "categoryNameEn",
                    "isPrivate", "requireHostApproval", "participants", "isOnStage",
                    "liveKitToken", "liveKitServerUrl", "iceServers"
                },
                props);
        }

        // 3. RoomInvitePreviewDto
        foreach (var (room, expectedLegacy, expectedId, expectedAr, expectedEn) in new[]
        {
            (customRoom, RoomCategory.Others, customId, "التربية", "Parenting"),
            (renamedRoom, RoomCategory.MentalHealth, 2, "العافية النفسية", "Mental Wellness"),
            (legacyZeroRoom, RoomCategory.Others, 3, "أخرى", "Others")
        })
        {
            var preview = await _host.WithShareLinkServiceAsync(s => s.ResolveByInviteTokenAsync(room.InviteToken!, guest.Id));
            Assert.True(preview.Succeeded, preview.Message);
            Assert.Equal(expectedLegacy, preview.Data!.Category);
            Assert.Equal(expectedLegacy.ToString(), preview.Data.CategoryName);
            Assert.Equal(expectedId, preview.Data.CategoryId);
            Assert.Equal(expectedAr, preview.Data.CategoryNameAr);
            Assert.Equal(expectedEn, preview.Data.CategoryNameEn);
        }

        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(
            (await _host.WithShareLinkServiceAsync(s => s.ResolveByInviteTokenAsync(customRoom.InviteToken!, guest.Id))).Data!, options)))
        {
            var props = doc.RootElement.EnumerateObject().Select(p => p.Name).ToHashSet();
            Assert.Equal(
                new HashSet<string>
                {
                    "roomId", "title", "description",
                    "category", "categoryName", "categoryId", "categoryNameAr", "categoryNameEn",
                    "hostId", "hostName", "coverImageUrl", "status", "scheduledAt",
                    "durationHours", "isPrivate", "requireHostApproval"
                },
                props);
        }

        // 4. RoomCreationSuggestionDto (including inactive category fallback to Others in all 5 fields)
        var suggestionsBeforeDeactivate = await _host.WithSuggestionServiceAsync(s => s.GetSuggestionsAsync(host.Id, null));
        Assert.True(suggestionsBeforeDeactivate.Succeeded);
        var customSuggestion = suggestionsBeforeDeactivate.Data!.Single(s => s.Title == "Parenting Room");
        Assert.Equal(RoomCategory.Others, customSuggestion.Category);
        Assert.Equal("Others", customSuggestion.CategoryName);
        Assert.Equal(customId, customSuggestion.CategoryId);
        Assert.Equal("التربية", customSuggestion.CategoryNameAr);
        Assert.Equal("Parenting", customSuggestion.CategoryNameEn);

        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(customSuggestion, options)))
        {
            var props = doc.RootElement.EnumerateObject().Select(p => p.Name).ToHashSet();
            Assert.Equal(
                new HashSet<string>
                {
                    "title", "description",
                    "category", "categoryName", "categoryId", "categoryNameAr", "categoryNameEn",
                    "durationHours", "isPrivate", "firstUsedAt", "lastUsedAt", "useCount", "isFirstRoom"
                },
                props);
        }

        // Deactivate custom category and rename Others: suggestion must return Others across all 5 fields and remain creatable.
        Assert.True((await WithCategoryServiceAsync(s => s.UpdateAsync(
            customId,
            new UpdateRoomCategoryDto { NameAr = "التربية", NameEn = "Parenting", SortOrder = 4, IsActive = false },
            _admin))).Succeeded);
        Assert.True((await WithCategoryServiceAsync(s => s.UpdateAsync(
            RoomCategoryRules.OthersId,
            new UpdateRoomCategoryDto { NameAr = "عامة", NameEn = "General", SortOrder = 3, IsActive = true },
            _admin))).Succeeded);

        var suggestionsAfterDeactivate = await _host.WithSuggestionServiceAsync(s => s.GetSuggestionsAsync(host.Id, null));
        var fallbackSuggestion = suggestionsAfterDeactivate.Data!.Single(s => s.Title == "Parenting Room");
        Assert.Equal(RoomCategory.Others, fallbackSuggestion.Category);
        Assert.Equal("Others", fallbackSuggestion.CategoryName);
        Assert.Equal(3, fallbackSuggestion.CategoryId);
        Assert.Equal("عامة", fallbackSuggestion.CategoryNameAr);
        Assert.Equal("General", fallbackSuggestion.CategoryNameEn);

        var accepted = await _host.WithRoomServiceAsync(s => s.CreateRoomAsync(
            new CreateRoomDto { RoomTitle = fallbackSuggestion.Title, DurationHours = 2, CategoryId = fallbackSuggestion.CategoryId },
            host.Id));
        Assert.True(accepted.Succeeded, accepted.Message);
    }

    [Fact]
    public async Task CreateRoomDto_MultipartFormBinding_HandlesLegacyNameNumberNeitherUndefinedAndPrecedence()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Form", "Host");
        var createdCustom = await WithCategoryServiceAsync(s => s.CreateAsync(
            new CreateRoomCategoryDto { NameAr = "مهارات", NameEn = "Skills" }, _admin));
        var customId = createdCustom.Data!.Id;

        // 1. Legacy category by name
        var (byNameDto, byNameState) = await BindCreateRoomFormAsync(new Dictionary<string, StringValues>
        {
            ["RoomTitle"] = "By Name",
            ["DurationHours"] = "2",
            ["Category"] = "MentalHealth"
        });
        Assert.True(byNameState.IsValid, FormatErrors(byNameState));
        var byNameRes = await _host.WithRoomServiceAsync(s => s.CreateRoomAsync(byNameDto, host.Id));
        Assert.True(byNameRes.Succeeded);
        var byNameRoom = await _host.ReadRoomAsync(byNameRes.Data);
        Assert.Equal(RoomCategory.MentalHealth, byNameRoom.Category);
        Assert.Equal(2, byNameRoom.CategoryId);

        // 2. Legacy category by number
        var (byNumberDto, byNumberState) = await BindCreateRoomFormAsync(new Dictionary<string, StringValues>
        {
            ["RoomTitle"] = "By Number",
            ["DurationHours"] = "2",
            ["Category"] = "1"
        });
        Assert.True(byNumberState.IsValid);
        var byNumberRes = await _host.WithRoomServiceAsync(s => s.CreateRoomAsync(byNumberDto, host.Id));
        Assert.True(byNumberRes.Succeeded);
        var byNumberRoom = await _host.ReadRoomAsync(byNumberRes.Data);
        Assert.Equal(RoomCategory.Relationships, byNumberRoom.Category);
        Assert.Equal(1, byNumberRoom.CategoryId);

        // 3. Neither Category nor CategoryId -> Others (3)
        var (neitherDto, neitherState) = await BindCreateRoomFormAsync(new Dictionary<string, StringValues>
        {
            ["RoomTitle"] = "Neither",
            ["DurationHours"] = "2"
        });
        Assert.True(neitherState.IsValid);
        Assert.Null(neitherDto.Category);
        Assert.Null(neitherDto.CategoryId);
        var neitherRes = await _host.WithRoomServiceAsync(s => s.CreateRoomAsync(neitherDto, host.Id));
        Assert.True(neitherRes.Succeeded);
        var neitherRoom = await _host.ReadRoomAsync(neitherRes.Data);
        Assert.Equal(RoomCategory.Others, neitherRoom.Category);
        Assert.Equal(3, neitherRoom.CategoryId);

        // 4. Undefined string or numeric enum values -> rejected at form binding (400) and in service (400)
        foreach (var rawInvalid in new[] { "NotACategory", "0", "99" })
        {
            var (invalidDto, invalidState) = await BindCreateRoomFormAsync(new Dictionary<string, StringValues>
            {
                ["RoomTitle"] = "Invalid Category",
                ["DurationHours"] = "2",
                ["Category"] = rawInvalid
            });
            if (invalidState.IsValid)
            {
                var fileMock = CreateDummyFile();
                var res = await _host.WithRoomServiceAsync(s => s.CreateRoomAsync(invalidDto, host.Id, fileMock.Object));
                Assert.False(res.Succeeded);
                Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
                Assert.Equal(ErrorCodes.ValidationFailed, res.ErrorCode);
                _host.UploadImageMock.Verify(u => u.SaveImageAsync(It.IsAny<IFormFile>(), It.IsAny<string>()), Times.Never);
            }
            else
            {
                Assert.Equal(ErrorCodes.ValidationFailed, Cocorra.API.Validation.ModelStateErrorCodeEnricher.ResolveErrorCode(invalidState));
            }
        }

        // Direct service calls with undefined enum values are also refused before any image upload.
        foreach (var undefinedEnum in new[] { (RoomCategory)0, (RoomCategory)99 })
        {
            var fileMock = CreateDummyFile();
            var invalidNumRes = await _host.WithRoomServiceAsync(s => s.CreateRoomAsync(
                new CreateRoomDto { RoomTitle = "Invalid Enum", DurationHours = 2, Category = undefinedEnum },
                host.Id,
                fileMock.Object));
            Assert.False(invalidNumRes.Succeeded);
            Assert.Equal(HttpStatusCode.BadRequest, invalidNumRes.StatusCode);
            Assert.Equal(ErrorCodes.ValidationFailed, invalidNumRes.ErrorCode);
            _host.UploadImageMock.Verify(u => u.SaveImageAsync(It.IsAny<IFormFile>(), It.IsAny<string>()), Times.Never);
        }

        // 6. Both CategoryId and Category supplied -> CategoryId wins, Rooms.Category stores Others for custom
        var (bothDto, bothState) = await BindCreateRoomFormAsync(new Dictionary<string, StringValues>
        {
            ["RoomTitle"] = "Both Sent",
            ["DurationHours"] = "2",
            ["Category"] = "Relationships",
            ["CategoryId"] = customId.ToString()
        });
        Assert.True(bothState.IsValid);
        var bothRes = await _host.WithRoomServiceAsync(s => s.CreateRoomAsync(bothDto, host.Id));
        Assert.True(bothRes.Succeeded);
        var bothRoom = await _host.ReadRoomAsync(bothRes.Data);
        Assert.Equal(customId, bothRoom.CategoryId);
        Assert.Equal(RoomCategory.Others, bothRoom.Category);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(999)]
    public async Task CreateRoomAsync_InvalidOrUnknownCategoryId_ReturnsCategoryNotAvailableWithoutUploadingImage(int badCategoryId)
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "BadCat");
        var fileMock = CreateDummyFile();

        var result = await _host.WithRoomServiceAsync(s => s.CreateRoomAsync(
            new CreateRoomDto { RoomTitle = "Blocked", DurationHours = 2, CategoryId = badCategoryId },
            host.Id,
            fileMock.Object));

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Equal(ErrorCodes.CategoryNotAvailable, result.ErrorCode);
        _host.UploadImageMock.Verify(u => u.SaveImageAsync(It.IsAny<IFormFile>(), It.IsAny<string>()), Times.Never);
        await _host.WithDbAsync(async db => Assert.Equal(0, await db.Rooms.CountAsync()));
    }

    [Fact]
    public async Task CreateRoomAsync_InactiveCategoryId_ReturnsCategoryNotAvailableWithoutUploadingImageOrCreatingRoom()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Host", "InactiveCat");
        var custom = await WithCategoryServiceAsync(s => s.CreateAsync(
            new CreateRoomCategoryDto { NameAr = "متوقف", NameEn = "Paused" }, _admin));
        var customId = custom.Data!.Id;
        Assert.True((await WithCategoryServiceAsync(s => s.UpdateAsync(
            customId,
            new UpdateRoomCategoryDto { NameAr = "متوقف", NameEn = "Paused", SortOrder = 4, IsActive = false },
            _admin))).Succeeded);

        var fileMock = CreateDummyFile();
        var result = await _host.WithRoomServiceAsync(s => s.CreateRoomAsync(
            new CreateRoomDto { RoomTitle = "Should Fail", DurationHours = 2, Category = RoomCategory.Relationships, CategoryId = customId },
            host.Id,
            fileMock.Object));

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        Assert.Equal(ErrorCodes.CategoryNotAvailable, result.ErrorCode);
        _host.UploadImageMock.Verify(u => u.SaveImageAsync(It.IsAny<IFormFile>(), It.IsAny<string>()), Times.Never);
        await _host.WithDbAsync(async db => Assert.Equal(0, await db.Rooms.CountAsync()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CreateRoomAsync_InsertFailure_DeletesUploadedImageAndMapsFkViolationOnlyToCategoryNotAvailable(bool isFkViolation)
    {
        const string uploadedUrl = "https://cdn.cocorra.test/Rooms/uploaded.jpg";
        var uploadMock = new Mock<IUploadImage>();
        uploadMock.Setup(u => u.SaveImageAsync(It.IsAny<IFormFile>(), "Rooms")).ReturnsAsync(uploadedUrl);

        var roomRepoMock = new Mock<IRoomRepository>();
        Exception insertException = isFkViolation
            ? new DbUpdateException("FK failed", new Exception("SQLite Error 19: 'FOREIGN KEY constraint failed'."))
            : new InvalidOperationException("Simulated storage write failure");
        roomRepoMock.Setup(r => r.AddAsync(It.IsAny<Room>())).ThrowsAsync(insertException);

        var catRepoMock = new Mock<IRoomCategoryRepository>();
        catRepoMock.Setup(c => c.GetByIdNoTrackingAsync(4))
            .ReturnsAsync(new RoomCategoryDefinition { Id = 4, NameAr = "فئة", NameEn = "Custom", IsActive = true });

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["AppSettings:BaseUrl"] = "https://api.test" })
            .Build();

        var service = new RoomService(
            roomRepoMock.Object,
            Mock.Of<IMediator>(),
            uploadMock.Object,
            config,
            Mock.Of<IPushNotificationService>(),
            TestIdentityHelper.CreateMockUserManager().Object,
            Mock.Of<ILiveKitService>(),
            Options.Create(new LiveKitSettings { ServerUrl = "wss://lk", ApiKey = "k", ApiSecret = "s" }),
            Mock.Of<IEventTracker>(),
            NullLogger<RoomService>.Instance,
            roomCategoryRepo: catRepoMock.Object);

        var result = await service.CreateRoomAsync(
            new CreateRoomDto { RoomTitle = "Fails On Insert", DurationHours = 2, CategoryId = 4 },
            Guid.NewGuid(),
            CreateDummyFile().Object);

        Assert.False(result.Succeeded);
        Assert.Equal(HttpStatusCode.BadRequest, result.StatusCode);
        uploadMock.Verify(u => u.DeleteImage(uploadedUrl), Times.Once);

        if (isFkViolation)
        {
            Assert.Equal(ErrorCodes.CategoryNotAvailable, result.ErrorCode);
        }
        else
        {
            Assert.Equal(ErrorCodes.BadRequest, result.ErrorCode);
            Assert.Contains("Failed to create room: Simulated storage write failure", result.Message);
        }
    }

    [Fact]
    public async Task FeedAndAdminLists_FiltersSearchAndCategorySort_HandleManagedCustomRenamedAndNullCategoryIdRowsOnSqlite()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "List", "Host");
        var viewer = await _host.CreateUserAsync(AppRoles.User, "Feed", "Viewer");
        var t0 = new DateTime(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc);

        var careerCat = (await WithCategoryServiceAsync(s => s.CreateAsync(
            new CreateRoomCategoryDto { NameAr = "النمو المهني", NameEn = "Career Growth" }, _admin))).Data!;
        var zebraCat = (await WithCategoryServiceAsync(s => s.CreateAsync(
            new CreateRoomCategoryDto { NameAr = "التقنية", NameEn = "Zebra Tech" }, _admin))).Data!;

        // Seed Active (Live) rooms and Ended rooms covering: built-in 1/2/3, custom 4/5, and NULL CategoryId (2 & 0).
        var liveCustom = await SeedRoomWithCategoryAsync(host.Id, "Live Career", RoomStatus.Live, RoomCategory.Others, careerCat.Id, t0.AddHours(1));
        var liveBuiltInOthers = await SeedRoomWithCategoryAsync(host.Id, "Live Others", RoomStatus.Live, RoomCategory.Others, 3, t0.AddHours(2));
        var liveNullZero = await SeedRoomWithCategoryAsync(host.Id, "Live Legacy Zero", RoomStatus.Live, (RoomCategory)0, null, t0.AddHours(3));
        var liveNullMh = await SeedRoomWithCategoryAsync(host.Id, "Live Legacy MH", RoomStatus.Live, RoomCategory.MentalHealth, null, t0.AddHours(4));
        var liveZebra = await SeedRoomWithCategoryAsync(host.Id, "Live Zebra", RoomStatus.Live, RoomCategory.Others, zebraCat.Id, t0.AddHours(5));

        var endedCustom = await SeedRoomWithCategoryAsync(host.Id, "Ended Career", RoomStatus.Ended, RoomCategory.Others, careerCat.Id, t0.AddHours(1));
        var endedOthers = await SeedRoomWithCategoryAsync(host.Id, "Ended Others", RoomStatus.Ended, RoomCategory.Others, 3, t0.AddHours(2));
        var endedNullZero = await SeedRoomWithCategoryAsync(host.Id, "Ended Legacy Zero", RoomStatus.Ended, (RoomCategory)0, null, t0.AddHours(3));
        var endedNullMh = await SeedRoomWithCategoryAsync(host.Id, "Ended Legacy MH", RoomStatus.Ended, RoomCategory.MentalHealth, null, t0.AddHours(4));
        var endedRel = await SeedRoomWithCategoryAsync(host.Id, "Ended Rel", RoomStatus.Ended, RoomCategory.Relationships, 1, t0.AddHours(5));

        // 1. Public Feed filters: legacy Others includes custom; roomCategoryId=3 excludes custom and includes NULL/0; precedence; unknown -> empty.
        var legacyOthersFeed = await _host.WithRoomServiceAsync(s => s.GetRoomsFeedAsync(viewer.Id, categoryId: RoomCategory.Others));
        Assert.Equal(
            new HashSet<Guid> { liveCustom.Id, liveBuiltInOthers.Id, liveZebra.Id },
            legacyOthersFeed.Data!.Select(r => r.Id).ToHashSet());

        var effectiveOthersFeed = await _host.WithRoomServiceAsync(s => s.GetRoomsFeedAsync(viewer.Id, roomCategoryId: 3));
        Assert.Equal(
            new HashSet<Guid> { liveBuiltInOthers.Id, liveNullZero.Id },
            effectiveOthersFeed.Data!.Select(r => r.Id).ToHashSet());

        var effectivePrecedenceFeed = await _host.WithRoomServiceAsync(
            s => s.GetRoomsFeedAsync(viewer.Id, categoryId: RoomCategory.Relationships, roomCategoryId: careerCat.Id));
        Assert.Equal(new[] { liveCustom.Id }, effectivePrecedenceFeed.Data!.Select(r => r.Id).ToArray());

        var unknownFeed = await _host.WithRoomServiceAsync(s => s.GetRoomsFeedAsync(viewer.Id, roomCategoryId: 9999));
        Assert.Empty(unknownFeed.Data!);

        // 2. Admin lists (Ended & Active): roomCategoryId, legacy category, precedence, unknown id.
        AdminRoomListQuery AdminQuery(AdminRoomScope scope, string? search = null, RoomCategory? cat = null, int? roomCatId = null, AdminRoomSortField sortBy = AdminRoomSortField.Date, SortDirection dir = SortDirection.Asc) =>
            new(scope, search, cat, null, null, null, null, sortBy, dir, 1, 50) { RoomCategoryId = roomCatId };

        var endedLegacyOthers = Assert.IsType<PagedResponse<RoomSummaryDto>>(
            await _host.WithRoomServiceAsync(s => s.GetAdminRoomsAsync(AdminQuery(AdminRoomScope.Ended, cat: RoomCategory.Others))));
        Assert.Equal(new HashSet<Guid> { endedCustom.Id, endedOthers.Id }, endedLegacyOthers.Data!.Select(r => r.Id).ToHashSet());

        var endedEffectiveOthers = Assert.IsType<PagedResponse<RoomSummaryDto>>(
            await _host.WithRoomServiceAsync(s => s.GetAdminRoomsAsync(AdminQuery(AdminRoomScope.Ended, roomCatId: 3))));
        Assert.Equal(new HashSet<Guid> { endedOthers.Id, endedNullZero.Id }, endedEffectiveOthers.Data!.Select(r => r.Id).ToHashSet());

        var endedPrecedence = Assert.IsType<PagedResponse<RoomSummaryDto>>(
            await _host.WithRoomServiceAsync(s => s.GetAdminRoomsAsync(AdminQuery(AdminRoomScope.Ended, cat: RoomCategory.Relationships, roomCatId: careerCat.Id))));
        Assert.Equal(new[] { endedCustom.Id }, endedPrecedence.Data!.Select(r => r.Id).ToArray());

        var endedUnknown = Assert.IsType<PagedResponse<RoomSummaryDto>>(
            await _host.WithRoomServiceAsync(s => s.GetAdminRoomsAsync(AdminQuery(AdminRoomScope.Ended, roomCatId: 8888))));
        Assert.Equal(0, endedUnknown.TotalCount);
        Assert.Empty(endedUnknown.Data!);

        var activeEffectiveMh = Assert.IsType<PagedResponse<RoomSummaryDto>>(
            await _host.WithRoomServiceAsync(s => s.GetAdminRoomsAsync(AdminQuery(AdminRoomScope.Active, roomCatId: 2))));
        Assert.Equal(new[] { liveNullMh.Id }, activeEffectiveMh.Data!.Select(r => r.Id).ToArray());

        // 3. Admin search: Arabic name, English name with/without space, NULL CategoryId rows included.
        var searchArabicCustom = await _host.WithRoomServiceAsync(s => s.GetAdminRoomsAsync(AdminQuery(AdminRoomScope.Ended, search: "النمو المهني")));
        Assert.Equal(new[] { endedCustom.Id }, searchArabicCustom.Data!.Select(r => r.Id).ToArray());

        var searchArabicBuiltIn = await _host.WithRoomServiceAsync(s => s.GetAdminRoomsAsync(AdminQuery(AdminRoomScope.Ended, search: "الصحة النفسية")));
        Assert.Equal(new[] { endedNullMh.Id }, searchArabicBuiltIn.Data!.Select(r => r.Id).ToArray());

        var searchEnglishSpaceless = await _host.WithRoomServiceAsync(s => s.GetAdminRoomsAsync(AdminQuery(AdminRoomScope.Ended, search: "CAREERGROWTH")));
        Assert.Equal(new[] { endedCustom.Id }, searchEnglishSpaceless.Data!.Select(r => r.Id).ToArray());

        var searchEnglishSpaced = await _host.WithRoomServiceAsync(s => s.GetAdminRoomsAsync(AdminQuery(AdminRoomScope.Ended, search: "mental health")));
        Assert.Equal(new[] { endedNullMh.Id }, searchEnglishSpaced.Data!.Select(r => r.Id).ToArray());

        var searchMentalSpaceless = await _host.WithRoomServiceAsync(s => s.GetAdminRoomsAsync(AdminQuery(AdminRoomScope.Ended, search: "MENTALHEALTH")));
        Assert.Equal(new[] { endedNullMh.Id }, searchMentalSpaceless.Data!.Select(r => r.Id).ToArray());

        // 4. Admin sort by English name in both directions (Career Growth < Mental Health < Others < Relationships), including NULL/0 rows.
        var sortAsc = await _host.WithRoomServiceAsync(s => s.GetAdminRoomsAsync(
            AdminQuery(AdminRoomScope.Ended, sortBy: AdminRoomSortField.Category, dir: SortDirection.Asc)));
        Assert.Equal(
            new[] { endedCustom.Id, endedNullMh.Id, endedOthers.Id, endedNullZero.Id, endedRel.Id },
            sortAsc.Data!.Select(r => r.Id).ToArray());

        var sortDesc = await _host.WithRoomServiceAsync(s => s.GetAdminRoomsAsync(
            AdminQuery(AdminRoomScope.Ended, sortBy: AdminRoomSortField.Category, dir: SortDirection.Desc)));
        Assert.Equal(
            new[] { endedRel.Id, endedNullZero.Id, endedOthers.Id, endedNullMh.Id, endedCustom.Id },
            sortDesc.Data!.Select(r => r.Id).ToArray());
    }

    [Fact]
    public async Task RoomsController_ForwardsRoomCategoryIdOnFeedAndBothAdminLists()
    {
        var roomServiceMock = new Mock<IRoomService>();
        var userId = Guid.NewGuid();
        var capturedQueries = new List<AdminRoomListQuery>();

        roomServiceMock
            .Setup(s => s.GetRoomsFeedAsync(userId, RoomCategory.Others, 1, 20, 4))
            .ReturnsAsync(new Response<IEnumerable<RoomSummaryDto>>(Array.Empty<RoomSummaryDto>()) { StatusCode = HttpStatusCode.OK });
        roomServiceMock
            .Setup(s => s.GetAdminRoomsAsync(It.IsAny<AdminRoomListQuery>()))
            .Callback<AdminRoomListQuery>(q => capturedQueries.Add(q))
            .ReturnsAsync(new PagedResponse<RoomSummaryDto>(Array.Empty<RoomSummaryDto>(), 0, 1, 20));

        var controller = new RoomsController(
            roomServiceMock.Object,
            Mock.Of<ILiveKitService>(),
            Options.Create(new LiveKitSettings { ServerUrl = "wss://lk", ApiKey = "k", ApiSecret = "s" }))
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, userId.ToString()) }, "TestAuth"))
                }
            }
        };

        await controller.GetRoomsFeed(categoryId: RoomCategory.Others, pageNumber: 1, pageSize: 20, roomCategoryId: 4);
        await controller.GetRoomHistory(category: RoomCategory.Others, roomCategoryId: 5);
        await controller.GetAdminRoomsFeed(category: RoomCategory.MentalHealth, roomCategoryId: 6);

        roomServiceMock.Verify(s => s.GetRoomsFeedAsync(userId, RoomCategory.Others, 1, 20, 4), Times.Once);
        Assert.Equal(2, capturedQueries.Count);
        Assert.Equal((AdminRoomScope.Ended, RoomCategory.Others, 5), (capturedQueries[0].Scope, capturedQueries[0].Category, capturedQueries[0].RoomCategoryId));
        Assert.Equal((AdminRoomScope.Active, RoomCategory.MentalHealth, 6), (capturedQueries[1].Scope, capturedQueries[1].Category, capturedQueries[1].RoomCategoryId));
    }

    [Fact]
    public async Task FeedAndAdminLists_LoadCategoryLookupOnceForMultipleRooms()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Batch", "Host");
        var t0 = new DateTime(2026, 12, 12, 10, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < 4; i++)
        {
            await SeedRoomWithCategoryAsync(host.Id, $"Live {i}", RoomStatus.Live, RoomCategory.MentalHealth, 2, t0.AddMinutes(i));
            await SeedRoomWithCategoryAsync(host.Id, $"Ended {i}", RoomStatus.Ended, RoomCategory.Relationships, 1, t0.AddMinutes(i));
        }

        await using var scope = _host.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var countingRepo = new CountingCategoryRepository(new RoomCategoryRepository(db));
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["AppSettings:BaseUrl"] = "https://api.cocorra.test" })
            .Build();
        var service = new RoomService(
            new RoomRepository(db),
            Mock.Of<IMediator>(),
            Mock.Of<IUploadImage>(),
            config,
            Mock.Of<IPushNotificationService>(),
            TestIdentityHelper.CreateMockUserManager().Object,
            Mock.Of<ILiveKitService>(),
            Options.Create(new LiveKitSettings { ServerUrl = "wss://lk", ApiKey = "k", ApiSecret = "s" }),
            Mock.Of<IEventTracker>(),
            NullLogger<RoomService>.Instance,
            roomCategoryRepo: countingRepo);

        var feed = await service.GetRoomsFeedAsync(host.Id);
        Assert.Equal(4, feed.Data!.Count());
        Assert.Equal(1, countingRepo.LookupCalls);

        var admin = await service.GetAdminRoomsAsync(new AdminRoomListQuery(
            AdminRoomScope.Ended, null, null, null, null, null, null,
            AdminRoomSortField.Date, SortDirection.Desc, 1, 20));
        Assert.Equal(4, admin.Data!.Count());
        Assert.Equal(2, countingRepo.LookupCalls);
    }

    private sealed class CountingCategoryRepository(IRoomCategoryRepository inner) : IRoomCategoryRepository
    {
        public int LookupCalls { get; private set; }

        public Task<Dictionary<int, RoomCategoryDefinition>> GetLookupAsync()
        {
            LookupCalls++;
            return inner.GetLookupAsync();
        }

        public Task<List<RoomCategoryDefinition>> GetAllOrderedAsync() => inner.GetAllOrderedAsync();
        public Task<List<RoomCategoryDefinition>> GetActiveOrderedAsync() => inner.GetActiveOrderedAsync();
        public Task<RoomCategoryDefinition?> GetByIdAsync(int id) => inner.GetByIdAsync(id);
        public Task<RoomCategoryDefinition?> GetByIdNoTrackingAsync(int id) => inner.GetByIdNoTrackingAsync(id);
        public Task<Dictionary<int, int>> GetRoomCountsByEffectiveCategoryAsync() => inner.GetRoomCountsByEffectiveCategoryAsync();
        public Task<int> GetRoomCountAsync(int categoryId) => inner.GetRoomCountAsync(categoryId);
        public Task<bool> HasRoomsAsync(int categoryId) => inner.HasRoomsAsync(categoryId);
        public Task<bool> ExistsWithNormalizedNameAsync(string normalizedNameAr, string normalizedNameEn, int? excludeId = null) =>
            inner.ExistsWithNormalizedNameAsync(normalizedNameAr, normalizedNameEn, excludeId);
        public Task<int> GetMaxSortOrderAsync() => inner.GetMaxSortOrderAsync();
        public Task AddAsync(RoomCategoryDefinition category) => inner.AddAsync(category);
        public Task SaveChangesAsync() => inner.SaveChangesAsync();
        public Task DeleteAsync(RoomCategoryDefinition category) => inner.DeleteAsync(category);
    }

    private static void AssertCategoryFields(
        RoomSummaryDto dto,
        RoomCategory expectedCategory,
        string expectedCategoryName,
        int expectedCategoryId,
        string expectedNameAr,
        string expectedNameEn)
    {
        Assert.Equal(expectedCategory, dto.Category);
        Assert.Equal(expectedCategoryName, dto.CategoryName);
        Assert.Equal(expectedCategoryId, dto.CategoryId);
        Assert.Equal(expectedNameAr, dto.CategoryNameAr);
        Assert.Equal(expectedNameEn, dto.CategoryNameEn);
    }

    private static Mock<IFormFile> CreateDummyFile()
    {
        var fileMock = new Mock<IFormFile>();
        fileMock.Setup(f => f.Length).Returns(64);
        fileMock.Setup(f => f.FileName).Returns("cover.jpg");
        return fileMock;
    }

    private static async Task<(CreateRoomDto Dto, ModelStateDictionary ModelState)> BindCreateRoomFormAsync(
        Dictionary<string, StringValues> formFields)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddControllers();
        await using var provider = services.BuildServiceProvider();

        var metadataProvider = provider.GetRequiredService<IModelMetadataProvider>();
        var binderFactory = provider.GetRequiredService<IModelBinderFactory>();
        var metadata = metadataProvider.GetMetadataForType(typeof(CreateRoomDto));
        var binder = binderFactory.CreateBinder(new ModelBinderFactoryContext
        {
            Metadata = metadata,
            BindingInfo = new BindingInfo { BindingSource = BindingSource.Form }
        });

        var modelState = new ModelStateDictionary();
        var actionContext = new ActionContext(
            new DefaultHttpContext { RequestServices = provider },
            new Microsoft.AspNetCore.Routing.RouteData(),
            new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor(),
            modelState);
        var bindingContext = DefaultModelBindingContext.CreateBindingContext(
            actionContext,
            new FormValueProvider(BindingSource.Form, new FormCollection(formFields), System.Globalization.CultureInfo.InvariantCulture),
            metadata,
            bindingInfo: new BindingInfo { BindingSource = BindingSource.Form },
            modelName: string.Empty);

        await binder.BindModelAsync(bindingContext);
        var dto = bindingContext.Result.IsModelSet ? (CreateRoomDto)bindingContext.Result.Model! : new CreateRoomDto();
        if (bindingContext.Result.IsModelSet)
        {
            var validator = provider.GetRequiredService<IObjectModelValidator>();
            validator.Validate(actionContext, validationState: null, prefix: string.Empty, model: dto);
        }

        return (dto, modelState);
    }

    private static string FormatErrors(ModelStateDictionary modelState) =>
        string.Join("; ", modelState.SelectMany(kv => (kv.Value?.Errors ?? Enumerable.Empty<ModelError>())
            .Select(e => $"{kv.Key}: {e.ErrorMessage} {e.Exception?.Message}")));
}
