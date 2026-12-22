using System;
using System.ComponentModel.DataAnnotations;
using Cocorra.DAL.Enums;
using Microsoft.AspNetCore.Http;

namespace Cocorra.DAL.DTOS.ReportDto
{
    public class SubmitReportDto
    {
        public ReportCategory Category { get; set; }

        [Required]
        public string Description { get; set; } = string.Empty;

        public bool? IsPrivateChat { get; set; }
        public Guid? ReportedUserId { get; set; }
        public Guid? ReportedRoomId { get; set; }

        public IFormFile? Screenshot { get; set; }
    }
}
