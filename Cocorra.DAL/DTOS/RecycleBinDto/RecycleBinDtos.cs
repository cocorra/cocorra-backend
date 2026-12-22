using System;
using System.ComponentModel.DataAnnotations;

namespace Cocorra.DAL.DTOS.RecycleBinDto
{
    public class RecycleBinItemDto
    {
        /// <summary>The entity's own key as a string: a Guid, or a numeric id for chat messages.</summary>
        public string Id { get; set; } = string.Empty;
        public string EntityType { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string? Subtitle { get; set; }
        public DateTime DeletedAt { get; set; }
        public Guid? DeletedById { get; set; }
        public string? DeletedByName { get; set; }
        public string? DeleteReason { get; set; }
    }

    public class RecycleBinQueryDto
    {
        /// <summary>Required: one of the values listed by the Summary endpoint.</summary>
        public string? Type { get; set; }
        public string? Search { get; set; }
        public Guid? DeletedById { get; set; }
        public DateTime? From { get; set; }
        public DateTime? To { get; set; }
        public Cocorra.DAL.Enums.SortDirection SortDir { get; set; } = Cocorra.DAL.Enums.SortDirection.Desc;
        public int PageNumber { get; set; } = 1;
        public int PageSize { get; set; } = 20;
    }

    public class RecycleBinPurgeDto
    {
        [MaxLength(1000)]
        public string? Reason { get; set; }
    }

    public class RecycleBinTypeCountDto
    {
        public string EntityType { get; set; } = string.Empty;
        public int Count { get; set; }
    }
}
