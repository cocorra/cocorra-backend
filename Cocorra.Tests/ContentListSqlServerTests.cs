using Cocorra.DAL.Enums;
using Cocorra.Tests.Helpers;
using Cocorra.Tests.ContentModeration;
using Cocorra.Tests.RecycleBin;
using Cocorra.Tests.TextRooms;

namespace Cocorra.Tests;

public sealed class ContentListSqlServerTests
{
    [LocalDbFact]
    public async Task SeverityOrderingRespectsActiveFilterAndPageSize()
    {
        foreach (var (direction, expected) in new[] { (SortDirection.Asc, "firstword"), (SortDirection.Desc, "secondword") })
        {
            await OnMigratedDatabase(host => WordDictionaryServiceTests.AssertSeverityOrderingRespectsActiveFilterAndPageSize(host, direction, expected));
        }
    }

    [LocalDbFact]
    public async Task DeletedByAndDateBoundsAreAppliedBeforePaging()
    {
        foreach (var (direction, expected) in new[] { (SortDirection.Asc, "firstterm"), (SortDirection.Desc, "secondterm") })
        {
            await OnMigratedDatabase(host => RecycleBinServiceTests.AssertDeletedByAndDateBoundsAreAppliedBeforePaging(host, direction, expected));
        }
    }

    [LocalDbFact]
    public async Task FilteredOverviewAndSchedulesOrderBeforePaging()
    {
        foreach (var (direction, expected) in new[] { (SortDirection.Asc, "Alpha"), (SortDirection.Desc, "Zulu") })
        {
            await OnMigratedDatabase(host => TextRoomAdminAuthorizationTests.AssertFilteredOverviewAndSchedulesOrderBeforePaging(host, direction, expected));
        }
    }

    private static async Task OnMigratedDatabase(Func<TextRoomTestHost, Task> scenario)
    {
        var database = new AdminRoomListSqlServerTests.SqlServerDatabase();
        try
        {
            await database.EnsureCreatedAsync();
            using var host = new TextRoomTestHost(sqlServer: database.ConnectionString);
            await scenario(host);
        }
        finally
        {
            await database.DisposeAsync();
        }
    }
}
