using AirlineDemo.Api.Security;
using Azure.Core;
using Azure.Storage.Blobs;

namespace AirlineDemo.Api.Foundry;

public static class FoundryAssuranceRegistration
{
    public static IServiceCollection AddFoundryAssurance(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        var containerUri = configuration["Assurance:EvidenceContainerUri"];
        if (string.IsNullOrWhiteSpace(containerUri))
        {
            services.AddSingleton<IFoundryAssuranceEvidenceSource, UnavailableFoundryAssuranceEvidenceSource>();
        }
        else
        {
            if (!Uri.TryCreate(containerUri, UriKind.Absolute, out var uri)
                || uri.Scheme != Uri.UriSchemeHttps
                || uri.Query.Length > 0
                || uri.UserInfo != "")
                throw new InvalidOperationException("Assurance:EvidenceContainerUri must be an https container URI without credentials or a query.");

            services.AddSingleton<IFoundryAssuranceEvidenceSource>(provider =>
                new FoundryAssuranceEvidenceSource(
                    new BlobContainerClient(
                        uri,
                        new DeferredTokenCredential(provider.GetRequiredService<Func<TokenCredential>>()))));
        }

        services.AddSingleton<FoundryAssuranceService>();
        return services;
    }
}
