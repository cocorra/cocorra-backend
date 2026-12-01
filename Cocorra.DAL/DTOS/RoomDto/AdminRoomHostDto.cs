using System;

namespace Cocorra.DAL.DTOS.RoomDto
{
    public class AdminRoomHostDto
    {
        public Guid HostId { get; set; }
        public string HostName { get; set; } = string.Empty;
        public int RoomCount { get; set; }
    }
}
