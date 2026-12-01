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
        int PageSize);
}
