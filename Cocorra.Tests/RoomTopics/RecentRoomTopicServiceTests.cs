using System.Net;
using Cocorra.BLL.Services.RoomService;
using Cocorra.DAL.DTOS.RoomDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.DAL.Repository.RoomCategoryRepository;
using Cocorra.DAL.Repository.RoomTopicRepository;
using Cocorra.Tests.PrivateRooms;

namespace Cocorra.Tests.RoomTopics;

/// <summary>Which titles are offered while creating a room, and in what shape, over stored rooms.</summary>
public sealed class RecentRoomTopicServiceTests : IAsyncLifetime
{
    private static readonly DateTime Now = new(2026, 12, 1, 18, 0, 0, DateTimeKind.Utc);
    private readonly PrivateRoomTestHost _host = new();
    private ApplicationUser _coach = null!;
    private ApplicationUser _guest = null!;

    public async Task InitializeAsync()
    {
        _coach = await _host.CreateUserAsync(AppRoles.Coach, "Coach", "One");
        _guest = await _host.CreateUserAsync(firstName: "Guest");
    }

    public Task DisposeAsync()
    {
        _host.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task NoRooms_IsAnEmptySuccess()
    {
        Assert.Empty(await GetAsync());
    }

    [Fact]
    public async Task TitlesOfEveryHost_NewestFirst()
    {
        var admin = await _host.CreateUserAsync(AppRoles.Admin, "Admin", "Two");
        await HostAsync("Oldest", daysAgo: 9);
        await HostAsync("Newest", daysAgo: 1, hostId: admin.Id);
        await HostAsync("Middle", daysAgo: 5);

        Assert.Equal(["Newest", "Middle", "Oldest"], await TitlesAsync());
    }

    [Fact]
    public async Task OrderFollowsWhenARoomReallyStarted_NotWhenItWasPlanned()
    {
        await HostAsync("Planned late, started early", daysAgo: 8, plannedDaysAgo: 1);
        await HostAsync("Planned early, started late", daysAgo: 2, plannedDaysAgo: 9);
        await HostAsync("No recorded start, planned in between", daysAgo: null, plannedDaysAgo: 5);

        Assert.Equal(
            ["Planned early, started late", "No recorded start, planned in between", "Planned late, started early"],
            await TitlesAsync());
    }

    [Theory]
    [InlineData(RoomStatus.Live, true)]
    [InlineData(RoomStatus.Ended, true)]
    [InlineData(RoomStatus.Scheduled, false)]
    [InlineData(RoomStatus.Cancelled, false)]
    public async Task OnlyRoomsThatWentLive_AreOffered(RoomStatus status, bool offered)
    {
        await HostAsync("Session", daysAgo: 1, status: status);

        Assert.Equal(offered, (await TitlesAsync()).Contains("Session"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PrivateRooms_NeverLeakTheirTitle(bool shownInFeed)
    {
        var room = await _host.SeedRoomAsync(
            _coach.Id, "Secret", RoomStatus.Ended, isPrivate: true, showInPublicFeed: shownInFeed, startDate: Now);
        await _host.SeedParticipantAsync(room.Id, _guest.Id);

        Assert.Empty(await GetAsync());
    }

    [Theory]
    [InlineData(ParticipantStatus.Active, true)]
    [InlineData(ParticipantStatus.Left, true)]
    [InlineData(ParticipantStatus.Kicked, true)]
    [InlineData(ParticipantStatus.PendingApproval, false)]
    [InlineData(ParticipantStatus.Rejected, false)]
    public async Task ARoomNeedsAGuestWhoGotIn(ParticipantStatus guestStatus, bool offered)
    {
        await HostAsync("Session", daysAgo: 1, guestStatus: guestStatus);

        Assert.Equal(offered, (await TitlesAsync()).Contains("Session"));
    }

    [Fact]
    public async Task HostAloneInHerRoom_IsNotAGuest()
    {
        var room = await _host.SeedRoomAsync(_coach.Id, "Empty room", RoomStatus.Ended, isPrivate: false, startDate: Now);
        await _host.SeedParticipantAsync(room.Id, _coach.Id, isOnStage: true);

        Assert.Empty(await GetAsync());
    }

    [Theory]
    [InlineData(UserStatus.Banned)]
    [InlineData(UserStatus.Deleted)]
    [InlineData(UserStatus.Rejected)]
    [InlineData(UserStatus.Pending)]
    [InlineData(UserStatus.ReRecord)]
    public async Task RoomsOfAHostWhoIsNoLongerActive_AreLeftOut(UserStatus hostStatus)
    {
        var formerHost = await _host.CreateUserAsync(AppRoles.Coach, "Former", status: hostStatus);
        await HostAsync("Hers", daysAgo: 1, hostId: formerHost.Id);
        await HostAsync("Still offered", daysAgo: 2);

        Assert.Equal(["Still offered"], await TitlesAsync());
    }

    [Fact]
    public async Task SpellingVariantsOfOneTitle_MergeIntoTheLatestUse()
    {
        await HostAsync("أهلا وسهلا", daysAgo: 9, description: "Old");
        await HostAsync("  اهلاً   وسهلاً ", daysAgo: 1, description: "  New  ");
        await HostAsync("Morning Talk", daysAgo: 3);
        await HostAsync("morning  talk", daysAgo: 2);

        var topics = await GetAsync();

        Assert.Equal(["اهلاً   وسهلاً", "morning  talk"], topics.Select(t => t.Title));
        Assert.Equal("New", topics[0].Description);
        Assert.Equal(Now.AddDays(-1), topics[0].LastHostedAt);
    }

    [Fact]
    public async Task TitlesMadeOnlyOfDroppedCharacters_StaySeparate()
    {
        await HostAsync("\u064B\u064C", daysAgo: 1);
        await HostAsync("\u064D\u064E", daysAgo: 2);

        Assert.Equal(2, (await GetAsync()).Count);
    }

    [Theory]
    [InlineData(9, 9)]
    [InlineData(10, 10)]
    [InlineData(11, 10)]
    public async Task AtMostTenTitles(int hosted, int expected)
    {
        for (var day = 1; day <= hosted; day++)
            await HostAsync($"Title {day}", daysAgo: day);

        var titles = await TitlesAsync();

        Assert.Equal(expected, titles.Count);
        Assert.Equal("Title 1", titles[0]);
        Assert.DoesNotContain("Title 11", titles);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task BlankDescription_BecomesNull(string? description)
    {
        await HostAsync("Session", daysAgo: 1, description: description);

        Assert.Null(Assert.Single(await GetAsync()).Description);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACategorySwitchedOffSince_FallsBackToOthers(bool stillActive)
    {
        var categoryId = 0;
        await _host.WithDbAsync(async db =>
        {
            var category = new RoomCategoryDefinition
            {
                NameAr = "سفر", NameEn = "Travel", NormalizedNameAr = "سفر", NormalizedNameEn = "travel",
                IsActive = stillActive
            };
            db.RoomCategories.Add(category);
            await db.SaveChangesAsync();
            categoryId = category.Id;
        });
        await HostAsync("Session", daysAgo: 1, categoryId: categoryId);

        var topic = Assert.Single(await GetAsync());

        Assert.Equal(stillActive ? categoryId : RoomCategoryRules.OthersId, topic.CategoryId);
        Assert.Equal(stillActive, topic.CategoryNameEn == "Travel");
    }

    private async Task HostAsync(
        string title,
        int? daysAgo,
        int? plannedDaysAgo = null,
        Guid? hostId = null,
        RoomStatus status = RoomStatus.Ended,
        ParticipantStatus guestStatus = ParticipantStatus.Left,
        string? description = "About it",
        int? categoryId = null)
    {
        var planned = Now.AddDays(-(plannedDaysAgo ?? daysAgo ?? 0));
        var room = await _host.SeedRoomAsync(
            hostId ?? _coach.Id, title, status, isPrivate: false, startDate: planned, description: description);
        await _host.SeedParticipantAsync(room.Id, _guest.Id, guestStatus);
        await _host.WithDbAsync(async db =>
        {
            var stored = db.Rooms.Single(r => r.Id == room.Id);
            stored.ActualStartedAtUtc = daysAgo is { } days ? Now.AddDays(-days) : null;
            stored.CategoryId = categoryId;
            await db.SaveChangesAsync();
        });
    }

    private async Task<IReadOnlyList<RecentRoomTopicDto>> GetAsync()
    {
        IReadOnlyList<RecentRoomTopicDto>? topics = null;
        await _host.WithDbAsync(async db =>
        {
            var service = new RecentRoomTopicService(new RoomTopicRepository(db), new RoomCategoryRepository(db));
            var result = await service.GetRecentAsync();
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
            topics = result.Data;
        });
        return topics!;
    }

    private async Task<List<string>> TitlesAsync() => (await GetAsync()).Select(t => t.Title).ToList();
}
