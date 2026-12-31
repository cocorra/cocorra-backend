namespace Cocorra.DAL.DTOS.OccasionDto;

/// <summary>The first and the last day on which the app shows the look of an occasion.</summary>
public sealed record OccasionDatesDto(string Occasion, DateOnly FirstDay, DateOnly LastDay);
