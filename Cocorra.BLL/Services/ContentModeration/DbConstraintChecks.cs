using System;
using Microsoft.Data.SqlClient;

namespace Cocorra.BLL.Services.ContentModeration
{
    internal static class DbConstraintChecks
    {
        /// <summary>
        /// Accepts a <c>DbUpdateException</c> from SaveChanges as well as the raw provider exception
        /// that <c>ExecuteUpdate</c> throws.
        /// </summary>
        public static bool IsUniqueViolation(Exception ex)
        {
            for (Exception? current = ex; current is not null; current = current.InnerException)
            {
                if (current is SqlException sqlEx)
                    return sqlEx.Number is 2601 or 2627;

                // SQLite (used by unit tests) has no compile-time assembly reference in BLL.
                var message = current.Message;
                if (message.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("duplicate key", StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        public static bool IsForeignKeyViolation(Exception ex)
        {
            for (Exception? current = ex; current is not null; current = current.InnerException)
            {
                if (current is SqlException sqlEx)
                    return sqlEx.Number == 547;

                // SQLite (used by unit tests) has no compile-time assembly reference in BLL.
                if (current.Message.Contains("FOREIGN KEY constraint failed", StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }
    }
}
