using AirlineDemo.Api.Evaluation;

namespace AirlineDemo.Api.Tests;

public sealed class PrivateGatewayContractTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("http://gateway.example.invalid")]
    [InlineData("https://synthetic.openai.azure.com")]
    [InlineData("https://synthetic.openai.azure.com.")]
    [InlineData("https://openai.azure.com")]
    [InlineData("https://openai.azure.com.")]
    [InlineData("https://127.0.0.1")]
    [InlineData("https://127.0.0.1.")]
    [InlineData("https://[::1]")]
    [InlineData("https://localhost")]
    [InlineData("https://localhost.")]
    [InlineData("https://gateway.localhost")]
    [InlineData("https://gateway.localhost.")]
    [InlineData("https://project.services.ai.azure.com")]
    [InlineData("https://project.services.ai.azure.com.")]
    [InlineData("https://project.cognitiveservices.azure.com")]
    [InlineData("https://project.cognitiveservices.azure.com.")]
    [InlineData("https://project.api.cognitive.microsoft.com")]
    [InlineData("https://project.api.cognitive.microsoft.com.")]
    [InlineData("https://user:credential@gateway.example.invalid")]
    [InlineData("https://gateway.example.invalid?credential=redacted")]
    [InlineData("https://gateway.example.invalid#fragment")]
    public void GivenUnsafeGatewayConfiguration_WhenValidated_Refuses(string? endpoint)
    {
        Assert.Throws<InvalidOperationException>(() => ModelGatewayTokenomics.RequirePrivateGatewayEndpoint(endpoint));
    }

    [Fact]
    public void GivenConfiguredGateway_WhenValidated_UsesOnlyGatewayAudience()
    {
        Assert.Equal("https://gateway.example.invalid/", ModelGatewayTokenomics.RequirePrivateGatewayEndpoint(
            "https://gateway.example.invalid").AbsoluteUri);
        Assert.Equal("api://synthetic-gateway/.default", ModelGatewayTokenomics.TokenScope("api://synthetic-gateway/"));
        Assert.Equal(ModelGatewayTokenomics.DefaultAudience + "/.default", ModelGatewayTokenomics.TokenScope(null));
    }

    [Theory]
    [InlineData("SYN-EVAL-01", true)]
    [InlineData("123-45-6789", false)]
    [InlineData("person@example.invalid", false)]
    [InlineData("raw_prompt", false)]
    [InlineData("case\ninjection", false)]
    public void GivenCorrelationCase_WhenValidated_RejectsSensitiveOrUnsafeIdentifiers(string caseId, bool allowed)
    {
        var correlation = new GatewayCorrelation("records-digitisation", "run-1", "fixture-2", caseId,
            "configuration-1", "v2", "call-1");

        Assert.Equal(allowed, correlation.Validate().Count == 0);
    }
}
