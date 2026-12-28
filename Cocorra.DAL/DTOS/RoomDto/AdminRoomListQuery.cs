using System;
using Cocorra.DAL.Enums;

namespace Cocorra.DAL.DTOS.RoomDto
{
    public sealed record AdminRoomListQuery(
        AdminRoomScope Scope,
        string? Search,
        RoomCategory? Category,
        Guid? HostId,
        DateTime? From,
        DateTime? To,
        bool? HasFeedback,
        AdminRoomSortField SortBy,
        SortDirection SortDir,
        int PageNumber,
        int PageSize)
    {
        public RoomCompletion? CompletionStatus { get; init; }
        /// <summary>Null lists every room; true only private ones, false only public ones.</summary>
        public bool? IsPrivate { get; init; }
        /// <summary>Matches the room's effective category id; takes precedence over <see cref="Category"/> when both are supplied.</summary>
        public int? RoomCategoryId { get; init; }
    }
}
