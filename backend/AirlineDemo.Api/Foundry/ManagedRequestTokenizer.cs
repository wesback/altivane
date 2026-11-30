using System.Collections.Concurrent;
using Microsoft.ML.Tokenizers;

namespace AirlineDemo.Api.Foundry;

public interface IManagedRequestTokenizer
{
    int CountTokens(string modelName, string serializedRequest);
}

public sealed class ManagedWorkflowException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

public sealed class ModelManagedRequestTokenizer : IManagedRequestTokenizer
{
    private readonly ConcurrentDictionary<string, Lazy<Tokenizer>> _tokenizers = new(StringComparer.Ordinal);

    public int CountTokens(string modelName, string serializedRequest)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);
        ArgumentNullException.ThrowIfNull(serializedRequest);
        try
        {
            var tokenizer = _tokenizers.GetOrAdd(modelName, name =>
                new Lazy<Tokenizer>(() => TiktokenTokenizer.CreateForModel(name), LazyThreadSafetyMode.ExecutionAndPublication)).Value;
            return tokenizer.CountTokens(serializedRequest);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or
                                           NotSupportedException or KeyNotFoundException)
        {
            throw new ManagedWorkflowException("tokenizer_unavailable");
        }
    }
}
