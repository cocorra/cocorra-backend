using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Xunit;

namespace Cocorra.Tests.PrivateRooms;

public sealed class RoomCreationSuggestionServiceTests : IDisposable
{
    private readonly PrivateRoomTestHost _host = new();

    public void Dispose() => _host.Dispose();

    [Fact]
    public async Task GetSuggestionsAsync_HostWithNoRooms_ReturnsEmptyListOk()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Empty", "Host");

        var result = await _host.WithSuggestionServiceAsync(s => s.GetSuggestionsAsync(host.Id, isPrivate: null));

        Assert.True(result.Succeeded);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.Empty(result.Data!);
    }

    [Fact]
    public async Task GetSuggestionsAsync_IsolatesPerHostIncludingPrivateRooms()
    {
        var hostA = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Alpha");
        var hostB = await _host.CreateUserAsync(AppRoles.Coach, "Host", "Beta");
        var baseTime = new DateTime(2026, 10, 1, 10, 0, 0, DateTimeKind.Utc);

        await _host.SeedRoomAsync(hostA.Id, title: "Alpha Secret Room", isPrivate: true, createdAt: baseTime);
        await _host.SeedRoomAsync(hostA.Id, title: "Alpha Public Room", isPrivate: false, leaveTokenNull: true, createdAt: baseTime.AddHours(1));
        await _host.SeedRoomAsync(hostB.Id, title: "Beta Own Room", isPrivate: true, createdAt: baseTime.AddHours(2));

        var hostBSuggestions = await _host.WithSuggestionServiceAsync(s => s.GetSuggestionsAsync(hostB.Id, isPrivate: null));

        Assert.True(hostBSuggestions.Succeeded);
        var single = Assert.Single(hostBSuggestions.Data!);
        Assert.Equal("Beta Own Room", single.Title);
    }

    [Fact]
    public async Task GetSuggestionsAsync_GroupsIgnoringCaseAndWhitespaceUsesLatestMetadataAndCountsAccurately()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Coach", "Grouping");
        var t1 = new DateTime(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc);
        var t2 = t1.AddDays(5);
        var t3 = t1.AddDays(10);
        var t4 = t1.AddDays(15);

        await _host.SeedRoomAsync(
            host.Id,
            title: "First Ever Session",
            description: "Opening circle",
            isPrivate: true,
            category: RoomCategory.Others,
            durationHours: 2,
            createdAt: t1);

        await _host.SeedRoomAsync(
            host.Id,
            title: "  Weekly   Sync  ",
            description: "  team   check in ",
            isPrivate: true,
            category: RoomCategory.Others,
            durationHours: 2,
            createdAt: t2);

        await _host.SeedRoomAsync(
            host.Id,
            title: "weekly\tsync",
            description: "TEAM CHECK IN",
            isPrivate: true,
            category: RoomCategory.MentalHealth,
            durationHours: 3,
            createdAt: t3);

        await _host.SeedRoomAsync(
            host.Id,
            title: "Weekly Sync",
            description: "Team check in",
            isPrivate: false,
            leaveTokenNull: true,
            category: RoomCategory.Relationships,
            durationHours: 2,
            createdAt: t4);

        var result = await _host.WithSuggestionServiceAsync(s => s.GetSuggestionsAsync(host.Id, isPrivate: null));

        Assert.True(result.Succeeded);
        var items = result.Data!;
        Assert.Equal(3, items.Count);

        Assert.Equal("First Ever Session", items[0].Title);
        Assert.True(items[0].IsFirstRoom);
        Assert.Equal(1, items[0].UseCount);

        Assert.Equal("Weekly Sync", items[1].Title);
        Assert.False(items[1].IsPrivate);
        Assert.False(items[1].IsFirstRoom);
        Assert.Equal(1, items[1].UseCount);
        Assert.Equal(t4, items[1].LastUsedAt);

        var groupedPrivate = items[2];
        Assert.Equal("weekly\tsync", groupedPrivate.Title);
        Assert.Equal("TEAM CHECK IN", groupedPrivate.Description);
        Assert.True(groupedPrivate.IsPrivate);
        Assert.False(groupedPrivate.IsFirstRoom);
        Assert.Equal(2, groupedPrivate.UseCount);
        Assert.Equal(t2, groupedPrivate.FirstUsedAt);
        Assert.Equal(t3, groupedPrivate.LastUsedAt);
        Assert.Equal(RoomCategory.MentalHealth, groupedPrivate.Category);
        Assert.Equal(nameof(RoomCategory.MentalHealth), groupedPrivate.CategoryName);
        Assert.Equal(3, groupedPrivate.DurationHours);
    }

    [Fact]
    public async Task GetSuggestionsAsync_PinsFirstRoomEvenWhenOlderThan500NewerRoomsAndCapsAt10()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Prolific", "Host");
        var baseTime = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        await _host.WithDbAsync(async db =>
        {
            var rooms = new List<Room>(506)
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    HostId = host.Id,
                    RoomTitle = "Origin Room",
                    Description = "Very first room",
                    IsPrivate = false,
                    ShowInPublicFeed = true,
                    RequireHostApproval = false,
                    Status = RoomStatus.Ended,
                    Category = RoomCategory.MentalHealth,
                    DurationHours = 2,
                    TotalCapacity = 50,
                    StageCapacity = 5,
                    DefaultSpeakerDurationMinutes = 5,
                    CreatedAt = baseTime,
                    StartDate = baseTime
                }
            };

            for (var i = 1; i <= 505; i++)
            {
                var createdAt = baseTime.AddHours(i);
                rooms.Add(new Room
                {
                    Id = Guid.NewGuid(),
                    HostId = host.Id,
                    RoomTitle = $"Room #{i}",
                    Description = $"Desc {i}",
                    IsPrivate = false,
                    ShowInPublicFeed = true,
                    RequireHostApproval = false,
                    Status = RoomStatus.Ended,
                    Category = RoomCategory.Others,
                    DurationHours = 2,
                    TotalCapacity = 50,
                    StageCapacity = 5,
                    DefaultSpeakerDurationMinutes = 5,
                    CreatedAt = createdAt,
                    StartDate = createdAt
                });
            }

            db.Rooms.AddRange(rooms);
            await db.SaveChangesAsync();
        });

        var result = await _host.WithSuggestionServiceAsync(s => s.GetSuggestionsAsync(host.Id, isPrivate: null));

        Assert.True(result.Succeeded);
        var items = result.Data!;
        Assert.Equal(10, items.Count);
        Assert.Equal("Origin Room", items[0].Title);
        Assert.True(items[0].IsFirstRoom);
        Assert.Equal(baseTime, items[0].FirstUsedAt);

        var expectedRecent = Enumerable.Range(0, 9).Select(offset => $"Room #{505 - offset}").ToArray();
        Assert.Equal(expectedRecent, items.Skip(1).Select(i => i.Title).ToArray());
        Assert.All(items.Skip(1), i => Assert.False(i.IsFirstRoom));
    }

    [Fact]
    public async Task GetSuggestionsAsync_FiltersByIsPrivateTrueFalseAndNullWithMatchingFirstRoom()
    {
        var host = await _host.CreateUserAsync(AppRoles.Coach, "Filter", "Host");
        var t0 = new DateTime(2026, 9, 1, 10, 0, 0, DateTimeKind.Utc);

        await _host.SeedRoomAsync(host.Id, title: "Public First", isPrivate: false, leaveTokenNull: true, createdAt: t0);
        await _host.SeedRoomAsync(host.Id, title: "Private First", isPrivate: true, createdAt: t0.AddDays(1));
        await _host.SeedRoomAsync(host.Id, title: "Public Newer", isPrivate: false, leaveTokenNull: true, createdAt: t0.AddDays(2));
        await _host.SeedRoomAsync(host.Id, title: "Private Newer", isPrivate: true, createdAt: t0.AddDays(3));

        var privateOnly = await _host.WithSuggestionServiceAsync(s => s.GetSuggestionsAsync(host.Id, isPrivate: true));
        Assert.Equal(new[] { "Private First", "Private Newer" }, privateOnly.Data!.Select(i => i.Title).ToArray());
        Assert.True(privateOnly.Data![0].IsFirstRoom);
        Assert.All(privateOnly.Data!, i => Assert.True(i.IsPrivate));

        var publicOnly = await _host.WithSuggestionServiceAsync(s => s.GetSuggestionsAsync(host.Id, isPrivate: false));
        Assert.Equal(new[] { "Public First", "Public Newer" }, publicOnly.Data!.Select(i => i.Title).ToArray());
        Assert.True(publicOnly.Data![0].IsFirstRoom);
        Assert.All(publicOnly.Data!, i => Assert.False(i.IsPrivate));

        var all = await _host.WithSuggestionServiceAsync(s => s.GetSuggestionsAsync(host.Id, isPrivate: null));
        Assert.Equal(
            new[] { "Public First", "Private Newer", "Public Newer", "Private First" },
            all.Data!.Select(i => i.Title).ToArray());
        Assert.True(all.Data![0].IsFirstRoom);
        Assert.All(all.Data!.Skip(1), i => Assert.False(i.IsFirstRoom));
    }
}
