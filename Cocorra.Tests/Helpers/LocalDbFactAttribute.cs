using Microsoft.Data.SqlClient;

namespace Cocorra.Tests.Helpers;

/// <summary>
/// A fact that needs a real SQL Server, because SQLite does not reproduce SQL Server's FK
/// semantics (NO ACTION vs cascade paths). Skipped, not failed, where LocalDB is not installed,
/// e.g. on Linux CI runners.
/// </summary>
public sealed class LocalDbFactAttribute : FactAttribute
{
    public const string ServerConnectionString =
        @"Server=(localdb)\MSSQLLocalDB;Database=master;Trusted_Connection=True;TrustServerCertificate=True;Connect Timeout=15";

    private static readonly Lazy<bool> Available = new(() =>
    {
        if (!OperatingSystem.IsWindows())
            return false;

        try
        {
            using var connection = new SqlConnection(ServerConnectionString);
            connection.Open();
            return true;
        }
        catch (SqlException)
        {
            return false;
        }
    });

    public LocalDbFactAttribute()
    {
        if (!Available.Value)
            Skip = "SQL Server LocalDB (MSSQLLocalDB) is not available.";
    }
}
