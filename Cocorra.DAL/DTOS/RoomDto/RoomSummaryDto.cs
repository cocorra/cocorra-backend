using System;
using System.Text.Json.Serialization;
using Cocorra.DAL.Enums;

namespace Cocorra.DAL.DTOS.RoomDto
{
    public class RoomSummaryDto
    {
        public Guid Id { get; set; }
        public string RoomTitle { get; set; } = string.Empty;
        public string? Description { get; set; }

        public RoomStatus Status { get; set; }
        public DateTime? ScheduledStartDate { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public double? ActualDurationSeconds { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public double? CompletionPercent { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? CompletionStatus { get; set; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? InitialBookedDurationMinutes { get; set; }
        public int DurationHours { get; set; }
        public RoomCategory Category { get; set; }
        public string CategoryName { get; set; } = string.Empty;
        public int CategoryId { get; set; }
        public string CategoryNameAr { get; set; } = string.Empty;
        public string CategoryNameEn { get; set; } = string.Empty;

        public int ListenersCount { get; set; }

        public bool IsReminderSetByMe { get; set; }

        /// <summary>Link-only room. The invite token is never part of this DTO.</summary>
        public bool IsPrivate { get; set; }

        // Host info
        public Guid HostId { get; set; }
        public string HostName { get; set; } = string.Empty;
        public string? HostProfilePicture { get; set; }

        // Room image
        public string? RoomImage { get; set; }
    }
}
