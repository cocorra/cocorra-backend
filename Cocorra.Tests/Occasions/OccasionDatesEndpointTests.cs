using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Cocorra.API.Controllers;
using Cocorra.API.Extensions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Cocorra.Tests.Occasions;

public class OccasionDatesEndpointTests
{
    private const string Path = "/Api/V1/Occasions/Dates";

    [Fact]
    public async Task SignedOutApp_ReceivesTheCorrectedDaysWithoutATimeOfDay()
    {
        await using var api = await StartAsync(new()
        {
            ["Occasions:CorrectedDates:0:Occasion"] = "ramadan",
            ["Occasions:CorrectedDates:0:FirstDay"] = "2027-02-09",
            ["Occasions:CorrectedDates:0:LastDay"] = "2027-03-09",
            ["Occasions:CorrectedDates:1:Occasion"] = "eidFitr",
            ["Occasions:CorrectedDates:1:FirstDay"] = "2027-03-10",
            ["Occasions:CorrectedDates:1:LastDay"] = "2027-03-12"
        });

        var body = await GetJsonAsync(api);

        Assert.True(body.GetProperty("succeeded").GetBoolean());
        Assert.Equal(
            """[{"occasion":"ramadan","firstDay":"2027-02-09","lastDay":"2027-03-09"},{"occasion":"eidFitr","firstDay":"2027-03-10","lastDay":"2027-03-12"}]""",
            body.GetProperty("data").GetRawText());
    }

    [Fact]
    public async Task WithoutCorrections_TheListIsEmpty()
    {
        await using var api = await StartAsync([]);

        var body = await GetJsonAsync(api);

        Assert.True(body.GetProperty("succeeded").GetBoolean());
        Assert.Equal("[]", body.GetProperty("data").GetRawText());
    }

    [Fact]
    public async Task AWrongDate_FailsThisRequestButNotTheStart()
    {
        await using var api = await StartAsync(new()
        {
            ["Occasions:CorrectedDates:0:Occasion"] = "ramadan",
            ["Occasions:CorrectedDates:0:FirstDay"] = "2027-03-09",
            ["Occasions:CorrectedDates:0:LastDay"] = "2027-02-09"
        });

        using var client = ClientFor(api);
        using var response = await client.GetAsync(Path);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
    }

    private static async Task<WebApplication> StartAsync(Dictionary<string, string?> settings)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(settings);
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddOccasionDates(builder.Configuration);
        builder.Services.AddAuthentication();
        builder.Services.AddAuthorization(Cocorra.API.Authorization.AuthPolicies.Register);
        builder.Services.AddControllers().AddApplicationPart(typeof(OccasionsController).Assembly);

        var api = builder.Build();
        api.UseAuthorization();
        api.MapControllers();
        await api.StartAsync();
        return api;
    }

    private static HttpClient ClientFor(WebApplication api) =>
        new() { BaseAddress = new Uri(api.Urls.Single()) };

    private static async Task<JsonElement> GetJsonAsync(WebApplication api)
    {
        using var client = ClientFor(api);
        return await client.GetFromJsonAsync<JsonElement>(Path);
    }
}
