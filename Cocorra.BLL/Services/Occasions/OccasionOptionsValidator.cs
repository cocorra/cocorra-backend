using Cocorra.DAL.DTOS.OccasionDto;
using Microsoft.Extensions.Options;

namespace Cocorra.BLL.Services.Occasions;

/// <summary>
/// Not checked at startup on purpose: a wrong date must never keep the API from starting.
/// A test checks the committed settings before every deploy.
/// </summary>
public class OccasionOptionsValidator : IValidateOptions<OccasionOptions>
{
    private const int LongestOccasionInDays = 30;

    // Shared with the Occasion enum of the app. The other occasions have fixed dates.
    private static readonly HashSet<string> MovableOccasions =
        ["ramadan", "eidFitr", "shamNessim", "eidAdha"];

    public ValidateOptionsResult Validate(string? name, OccasionOptions options)
    {
        var failures = options.CorrectedDates.Select(ProblemWith).OfType<string>().ToList();
        return failures.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(failures);
    }

    private static string? ProblemWith(OccasionDatesDto dates)
    {
        if (!MovableOccasions.Contains(dates.Occasion))
            return $"'{dates.Occasion}' is not one of: {string.Join(", ", MovableOccasions)}.";

        var days = dates.LastDay.DayNumber - dates.FirstDay.DayNumber + 1;
        return days is < 1 or > LongestOccasionInDays
            ? $"{dates.Occasion} from {dates.FirstDay:O} to {dates.LastDay:O} must last 1 to {LongestOccasionInDays} days."
            : null;
    }
}
