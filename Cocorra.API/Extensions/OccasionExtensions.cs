using Cocorra.BLL.Services.Occasions;
using Microsoft.Extensions.Options;

namespace Cocorra.API.Extensions;

public static class OccasionExtensions
{
    public static IServiceCollection AddOccasionDates(
        this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<OccasionOptions>(configuration.GetSection(OccasionOptions.SectionName));
        return services.AddSingleton<IValidateOptions<OccasionOptions>, OccasionOptionsValidator>();
    }
}
