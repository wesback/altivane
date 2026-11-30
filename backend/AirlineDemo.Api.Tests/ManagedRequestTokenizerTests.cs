using AirlineDemo.Api.Foundry;

namespace AirlineDemo.Api.Tests;

public sealed class ManagedRequestTokenizerTests
{
    [Fact]
    public void CountsTextWithTheApprovedModelTokenizer()
    {
        var tokenizer = new ModelManagedRequestTokenizer();

        Assert.Equal(16, tokenizer.CountTokens("gpt-4.1",
            "Text tokenization is the process of splitting a string into a list of tokens."));
    }

    [Fact]
    public void CountsTextWithTheSelectedGpt5Tokenizer()
    {
        var tokenizer = new ModelManagedRequestTokenizer();

        Assert.Equal(16, tokenizer.CountTokens("gpt-5",
            "Text tokenization is the process of splitting a string into a list of tokens."));
    }

    [Fact]
    public void UnsupportedModelFailsClosed()
    {
        var tokenizer = new ModelManagedRequestTokenizer();

        Assert.Equal("tokenizer_unavailable", Assert.Throws<ManagedWorkflowException>(() =>
            tokenizer.CountTokens("gpt-6-luna", "synthetic request")).Code);
    }

    [Fact]
    public void UnsupportedNewerGpt5ModelFailsClosed()
    {
        var tokenizer = new ModelManagedRequestTokenizer();

        Assert.Equal("tokenizer_unavailable", Assert.Throws<ManagedWorkflowException>(() =>
            tokenizer.CountTokens("gpt-5.2", "synthetic request")).Code);
    }

    [Fact]
    public void UnknownModelFailsClosed()
    {
        var tokenizer = new ModelManagedRequestTokenizer();

        Assert.Equal("tokenizer_unavailable", Assert.Throws<ManagedWorkflowException>(() =>
            tokenizer.CountTokens("unapproved-model-name", "synthetic request")).Code);
    }

    [Fact]
    public void WorkflowTokenLimitsAcceptExactBoundsAndRejectOneOver()
    {
        Assert.True(ManagedWorkflowLimits.InputTokenCountsWithinLimits([8_000, 8_000, 8_000, 8_000]));
        Assert.True(ManagedWorkflowLimits.InputTokenCountsWithinLimits([6_400, 6_400, 6_400, 6_400, 6_400]));
        Assert.False(ManagedWorkflowLimits.InputTokenCountsWithinLimits([8_001]));
        Assert.False(ManagedWorkflowLimits.InputTokenCountsWithinLimits([8_000, 8_000, 8_000, 8_001]));
        Assert.False(ManagedWorkflowLimits.InputTokenCountsWithinLimits([8_000, 8_000, 8_000, 8_000, 1]));
        Assert.False(ManagedWorkflowLimits.InputTokenCountsWithinLimits([0, 0, 0, 0, 0, 0]));

        Assert.True(ManagedWorkflowLimits.OutputTokenCountsWithinLimits([1_000, 1_000, 1_000, 1_000, 1_000]));
        Assert.False(ManagedWorkflowLimits.OutputTokenCountsWithinLimits([1_001]));
        Assert.False(ManagedWorkflowLimits.OutputTokenCountsWithinLimits([1_000, 1_000, 1_000, 1_000, 1_001]));
        Assert.False(ManagedWorkflowLimits.OutputTokenCountsWithinLimits([0, 0, 0, 0, 0, 0]));
    }
}
