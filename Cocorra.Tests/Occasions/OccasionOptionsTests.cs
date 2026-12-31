using System.Runtime.CompilerServices;
using Cocorra.API.Extensions;
using Cocorra.BLL.Services.Occasions;
using Cocorra.DAL.DTOS.OccasionDto;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Cocorra.Tests.Occasions;

public class OccasionOptionsTests
{
    [Theory]
    [InlineData("shamNessim", "2027-05-03", "2027-05-03", true)]
    [InlineData("ramadan", "2028-01-28", "2028-02-26", true)] // 30 days
    [InlineData("ramadan", "2028-01-28", "2028-02-27", false)] // 31 days
    [InlineData("eidAdha", "2027-05-16", "2027-05-15", false)]
    [InlineData("eidFitr", "2027-03-10", "2027-03-12", true)]
    [InlineData("Ramadan", "2027-02-08", "2027-03-09", false)] // the app compares the exact name
    [InlineData("newYear", "2027-01-01", "2027-01-01", false)] // fixed date
    [InlineData("", "2027-02-08", "2027-03-09", false)]
    public void ACorrection_NeedsAMovableOccasionAndOneToThirtyDays(
        string occasion, string firstDay, string lastDay, bool isAccepted)
    {
        var options = new OccasionOptions
        {
            CorrectedDates = [new OccasionDatesDto(occasion, DateOnly.Parse(firstDay), DateOnly.Parse(lastDay))]
        };

        Assert.Equal(isAccepted, new OccasionOptionsValidator().Validate(null, options).Succeeded);
    }

    /// <summary>The pipeline runs this before a deploy, so a wrong date never reaches the server.</summary>
    [Fact]
    public void TrackedAppSettings_HoldOnlyValidCorrections()
    {
        var configuration = new ConfigurationBuilder().AddJsonFile(TrackedAppSettings()).Build();
        using var services = new ServiceCollection()
            .AddOccasionDates(configuration)
            .BuildServiceProvider();

        var options = services.GetRequiredService<IOptions<OccasionOptions>>().Value;

        Assert.Equal(
            configuration.GetSection("Occasions:CorrectedDates").GetChildren().Count(),
            options.CorrectedDates.Count);
    }

    private static string TrackedAppSettings([CallerFilePath] string thisSourceFile = "") =>
        Path.GetFullPath(Path.Combine(
            Path.GetDirectoryName(thisSourceFile)!, "..", "..", "Cocorra.API", "appsettings.json"));
}
