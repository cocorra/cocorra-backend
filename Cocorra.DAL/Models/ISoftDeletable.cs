using System;

namespace Cocorra.DAL.Models
{
    /// <summary>
    /// A row that is moved to the Recycle Bin instead of being removed. It stays restorable until
    /// an Admin purges it; nothing purges it automatically.
    /// </summary>
    public interface ISoftDeletable
    {
        bool IsDeleted { get; set; }

        /// <summary>UTC.</summary>
        DateTime? DeletedAt { get; set; }

        Guid? DeletedById { get; set; }

        string? DeleteReason { get; set; }
    }
}
