using Cocorra.DAL.DTOS.OccasionDto;

namespace Cocorra.BLL.Services.Occasions;

/// <summary>
/// Bound from the "Occasions" configuration section. The app has calculated dates of its own;
/// an entry here replaces them once the sighting of the moon is known.
/// </summary>
public class OccasionOptions
{
    public const string SectionName = "Occasions";

    public List<OccasionDatesDto> CorrectedDates { get; set; } = [];
}
