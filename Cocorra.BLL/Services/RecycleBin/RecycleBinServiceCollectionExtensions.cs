using Microsoft.Extensions.DependencyInjection;

namespace Cocorra.BLL.Services.RecycleBin
{
    public static class RecycleBinServiceCollectionExtensions
    {
        /// <summary>Handler registration order is the order of the Summary endpoint and the dashboard tabs.</summary>
        public static IServiceCollection AddRecycleBin(this IServiceCollection services)
        {
            services.AddScoped<IRecycleBinHandler, WordDictionaryRecycleBinHandler>();
            services.AddScoped<IRecycleBinHandler, TextRoomScheduleRecycleBinHandler>();
            services.AddScoped<IRecycleBinHandler, TextRoomMessageRecycleBinHandler>();
            services.AddScoped<IRecycleBinService, RecycleBinService>();
            return services;
        }
    }
}
