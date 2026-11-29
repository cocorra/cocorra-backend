using System;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Tasks;
using Cocorra.BLL.Base;
using Cocorra.BLL.Services.ContentModeration;
using Cocorra.BLL.Services.TextRooms;
using Cocorra.DAL.DTOS.TextRoomDto;
using Cocorra.DAL.DTOS.WordDictionaryDto;
using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Cocorra.Tests.Helpers;
using Cocorra.Tests.TextRooms;
using Xunit;

namespace Cocorra.Tests.RecycleBin;

internal static class RecycleBinTestData
{
    private static readonly JsonSerializerOptions DetailsJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static async Task<(ApplicationUser User, StaffActor Actor)> CreateAdminAsync(
        TextRoomTestHost host,
        string firstName = "Bin",
        string lastName = "Admin")
    {
        var user = await host.CreateUserAsync(AppRoles.Admin, firstName, lastName);
        return (user, TextRoomTestHost.AdminActor(user));
    }

    public static async Task<(ApplicationUser User, StaffActor Actor)> CreateModeratorAsync(
        TextRoomTestHost host,
        string firstName = "Bin",
        string lastName = "Moderator")
    {
        var user = await host.CreateUserAsync(AppRoles.Moderator, firstName, lastName);
        return (user, TextRoomTestHost.ModeratorActor(user));
    }

    public static async Task<WordDictionaryEntryDto> CreateDictionaryEntryAsync(
        TextRoomTestHost host,
        StaffActor actor,
        string term = "badword",
        WordMatchType matchType = WordMatchType.WholeWord,
        WordCategory category = WordCategory.Profanity,
        ModerationSeverity severity = ModerationSeverity.High,
        WordAction action = WordAction.BlockMessage,
        bool isActive = true,
        string? notes = null)
    {
        var created = await host.With<IWordDictionaryService, Response<WordDictionaryEntryDto>>(svc =>
            svc.CreateAsync(new WordDictionaryUpsertDto
            {
                Term = term,
                MatchType = matchType,
                Category = category,
                Severity = severity,
                Action = action,
                IsActive = isActive,
                Notes = notes
            }, actor));

        Assert.True(created.Succeeded, $"Expected dictionary creation for '{term}' to succeed, got {created.StatusCode}: {created.Message}");
        Assert.NotNull(created.Data);
        return created.Data!;
    }

    public static async Task<WordDictionaryEntryDto> BinDictionaryEntryAsync(
        TextRoomTestHost host,
        StaffActor actor,
        string term = "badword",
        WordMatchType matchType = WordMatchType.WholeWord,
        WordCategory category = WordCategory.Profanity,
        ModerationSeverity severity = ModerationSeverity.High,
        WordAction action = WordAction.BlockMessage,
        bool isActive = true,
        string? notes = null)
    {
        var entry = await CreateDictionaryEntryAsync(host, actor, term, matchType, category, severity, action, isActive, notes);
        var deleted = await host.With<IWordDictionaryService, Response<string>>(svc =>
            svc.DeleteAsync(entry.Id, actor));

        Assert.True(deleted.Succeeded, $"Expected dictionary delete for '{term}' to succeed, got {deleted.StatusCode}: {deleted.Message}");
        return entry;
    }

    public static async Task<TextRoomScheduleDto> CreateScheduleAsync(
        TextRoomTestHost host,
        StaffActor actor,
        string name = "Hourly Lounge",
        int spawnEveryMinutes = 60,
        bool isEnabled = true,
        DateTime? firstSpawnAt = null,
        bool closePreviousOnSpawn = true)
    {
        var dto = TextRoomTestFixtures.ValidScheduleDto(
            name: name,
            configure: s =>
            {
                s.SpawnEveryMinutes = spawnEveryMinutes;
                s.IsEnabled = isEnabled;
                s.ClosePreviousOnSpawn = closePreviousOnSpawn;
                s.FirstSpawnAt = firstSpawnAt ?? host.Clock.UtcNow.AddMinutes(spawnEveryMinutes);
            });

        return await TextRoomTestFixtures.CreateScheduleAsync(host, actor, dto);
    }

    public static async Task<TextRoomScheduleDto> BinScheduleAsync(
        TextRoomTestHost host,
        StaffActor actor,
        string name = "Hourly Lounge",
        int spawnEveryMinutes = 60,
        bool isEnabled = true,
        DateTime? firstSpawnAt = null,
        bool closePreviousOnSpawn = true)
    {
        var schedule = await CreateScheduleAsync(host, actor, name, spawnEveryMinutes, isEnabled, firstSpawnAt, closePreviousOnSpawn);
        var deleted = await host.With<ITextRoomAdminService, Response<string>>(svc =>
            svc.DeleteScheduleAsync(schedule.Id, actor));

        Assert.True(deleted.Succeeded, $"Expected schedule delete for '{name}' to succeed, got {deleted.StatusCode}: {deleted.Message}");
        return schedule;
    }

    public static async Task<TextRoomStaffViewDto> CreateRoomWithMemberAsync(
        TextRoomTestHost host,
        StaffActor adminActor,
        ApplicationUser member,
        string title = "Evening Lounge",
        bool memberIsStaff = false)
    {
        var room = await TextRoomTestFixtures.CreateRoomAsync(
            host,
            adminActor,
            TextRoomTestFixtures.ValidRoomDto(title: title));

        await TextRoomTestFixtures.JoinAndGoOnlineAsync(
            host,
            room.RoomId,
            member.Id,
            TextRoomTestFixtures.NewConnectionId(),
            isStaff: memberIsStaff);

        return room;
    }

    public static async Task<TextRoomMessageDto> SendMessageAsync(
        TextRoomTestHost host,
        Guid roomId,
        Guid senderId,
        string content = "Sample room message",
        bool senderIsStaff = false)
    {
        var sent = await host.With<ITextRoomService, SendTextRoomMessageResultDto>(svc =>
            svc.SendMessageAsync(roomId, senderId, content, senderIsStaff));

        Assert.Equal(SendTextRoomMessageStatus.Sent, sent.Status);
        Assert.NotNull(sent.Message);
        return sent.Message!;
    }

    public static async Task<TextRoomMessageDto> BinMessageAsync(
        TextRoomTestHost host,
        Guid roomId,
        Guid senderId,
        StaffActor deleter,
        string content = "Offending room message",
        string reason = "Policy violation",
        bool senderIsStaff = false)
    {
        var message = await SendMessageAsync(host, roomId, senderId, content, senderIsStaff);
        var deleted = await host.With<ITextRoomModerationService, Response<string>>(svc =>
            svc.DeleteMessageAsync(message.Id, reason, deleter));

        Assert.True(deleted.Succeeded, $"Expected message delete to succeed, got {deleted.StatusCode}: {deleted.Message}");
        return message;
    }

    public static string SerializeAuditDetails(object? details)
    {
        Assert.NotNull(details);
        return JsonSerializer.Serialize(details, DetailsJsonOptions);
    }
}
