using System;

namespace Cocorra.DAL.DTOS.AdminDto
{
    public class BlockDeviceAndEmailResultDto
    {
        public Guid UserId { get; set; }
        public string Email { get; set; } = null!;

        /// <summary>
        /// Always true when this result is present, including on a failed response: the ban is saved
        /// first, so the account can be banned although blocking its devices failed.
        /// </summary>
        public bool AccountBanned { get; set; }

        /// <summary>
        /// How many of the user's registered devices are now blocked. Zero is a legitimate
        /// outcome (the user never registered or logged in from a client that sends X-Device-Id) and the
        /// dashboard must surface it rather than implying devices were blocked.
        /// </summary>
        public int DevicesBlocked { get; set; }
    }
}
