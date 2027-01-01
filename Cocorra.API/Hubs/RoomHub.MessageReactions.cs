using Cocorra.DAL.Enums;
using Cocorra.DAL.Models;
using Microsoft.AspNetCore.SignalR;

namespace Cocorra.API.Hubs;

public partial class RoomHub
{
    /// <summary>
    /// Named keys rather than emoji characters, because one emoji can be encoded in several ways.
    /// Mobile maps each key to its picture.
    /// </summary>
    private static readonly HashSet<string> MessageReactionKeys =
        new(StringComparer.Ordinal) { "flower", "love", "laugh", "wow", "sad", "pray" };

    /// <summary>
    /// Sets the caller's single reaction to a group message. Like the messages themselves,
    /// reactions are relayed and never stored, so the server cannot tell whether
    /// <paramref name="messageId"/> exists and clients ignore an id they do not hold.
    /// </summary>
    /// <remarks>
    /// Every refusal is a <see cref="HubException"/>. Clients read <c>SendMessageError</c> as
    /// "the chat message I just sent failed", so it must not be raised here.
    /// </remarks>
    public async Task SetRoomMessageReaction(string roomId, string messageId, string reaction)
    {
        if (!MessageReactionKeys.Contains(reaction))
            throw new HubException("Unknown reaction.");

        await RelayMessageReactionAsync(roomId, messageId, reaction);
    }

    /// <summary>
    /// Takes the caller's reaction back. Its own method because the app's SignalR client cannot
    /// send a null argument.
    /// </summary>
    public Task RemoveRoomMessageReaction(string roomId, string messageId) =>
        RelayMessageReactionAsync(roomId, messageId, reaction: null);

    private async Task RelayMessageReactionAsync(string roomId, string messageId, string? reaction)
    {
        var userId = GetUserId();
        var roomGuid = ParseGuidSafe(roomId, "Room ID");
        var messageGuid = ParseGuidSafe(messageId, "Message ID");

        var participant = await _roomRepo.GetParticipantAsync(roomGuid, userId);
        if (participant?.Status != ParticipantStatus.Active)
            throw new HubException("You are not an active member of this room.");

        await Clients.Group(roomId).SendAsync("RoomMessageReactionChanged", new
        {
            RoomId = roomGuid,
            MessageId = messageGuid,
            UserId = userId,
            Name = ChatNameOf(participant),
            Reaction = reaction
        });
    }

    private static string ChatNameOf(RoomParticipant participant)
    {
        var name = $"{participant.User?.FirstName} {participant.User?.LastName}".Trim();
        return string.IsNullOrEmpty(name) ? "Unknown" : name;
    }
}
