using AirlineDemo.Api.Foundry;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AirlineDemo.Api.Tests;

public sealed class RetiredRuntimeTests
{
    [Fact]
    public void GivenProductionHost_WhenServicesResolve_NoDirectModelRuntimeIsRegistered()
    {
        using var host = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?> { ["Demo:SeedCases"] = "false" }));
        });

        Assert.NotNull(host.Services.GetRequiredService<IManagedProjectClient>());
        Assert.Null(host.Services.GetService<Microsoft.Extensions.AI.IChatClient>());
        Assert.Null(host.Services.GetService<Func<AirlineDemo.Api.Investigation.ApprovedModelManifest, Microsoft.Extensions.AI.IChatClient>>());
    }
}
