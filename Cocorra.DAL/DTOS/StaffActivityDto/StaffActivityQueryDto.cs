using System;

namespace Cocorra.DAL.DTOS.StaffActivityDto
{
    public class StaffActivityQueryDto
    {
        public string? Category { get; set; }
        public string? ActionType { get; set; }
        public DateTime? FromUtc { get; set; }
        public DateTime? ToUtc { get; set; }
        public Guid? TargetUserId { get; set; }
        public string? Search { get; set; }
        public Cocorra.DAL.Enums.SortDirection SortDir { get; set; } = Cocorra.DAL.Enums.SortDirection.Desc;
        public int PageNumber { get; set; } = 1;
        public int PageSize { get; set; } = 25;
    }
}
