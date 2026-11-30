using Azure.Core;

namespace AirlineDemo.Api.Security;

internal sealed class DeferredTokenCredential(Func<TokenCredential> credentialFactory) : TokenCredential
{
    private readonly Lazy<TokenCredential> _credential = new(credentialFactory);

    public override AccessToken GetToken(
        TokenRequestContext requestContext,
        CancellationToken cancellationToken) =>
        _credential.Value.GetToken(requestContext, cancellationToken);

    public override ValueTask<AccessToken> GetTokenAsync(
        TokenRequestContext requestContext,
        CancellationToken cancellationToken) =>
        _credential.Value.GetTokenAsync(requestContext, cancellationToken);
}
