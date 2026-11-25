using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using NovelTranslator.Core.Settings;

namespace NovelTranslator.Core.Llm;

public class ChatMessage
{
    public ChatMessage() { }

    public ChatMessage(string role, string content)
    {
        Role = role;
        Content = content;
    }

    [JsonPropertyName("role")]
    public string Role { get; set; } = "user"; // "system", "user", "assistant"

    [JsonPropertyName("content")]
    public string Content { get; set; } = string.Empty;
}

public class ModelInfo
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;
}

public interface ILlmClient
{
    IAsyncEnumerable<string> StreamChatAsync(
        IEnumerable<ChatMessage> messages,
        float temperature,
        CancellationToken cancellationToken = default);

    IAsyncEnumerable<string> StreamChatAsync(
        IEnumerable<ChatMessage> messages,
        float temperature,
        string? modelOverride,
        CancellationToken cancellationToken = default)
        => StreamChatAsync(messages, temperature, cancellationToken);

    IAsyncEnumerable<string> StreamChatAsync(
        IEnumerable<ChatMessage> messages,
        float temperature,
        string? modelOverride,
        ReasoningEffortMode? reasoningEffortOverride,
        CancellationToken cancellationToken = default)
        => StreamChatAsync(messages, temperature, modelOverride, cancellationToken);

    IAsyncEnumerable<string> StreamChatAsync(
        IEnumerable<ChatMessage> messages,
        float temperature,
        string? modelOverride,
        ReasoningEffortMode? reasoningEffortOverride,
        Action<int>? onReasoningProgress,
        CancellationToken cancellationToken = default)
        => StreamChatAsync(messages, temperature, modelOverride, reasoningEffortOverride, cancellationToken);

    Task<List<ModelInfo>> GetModelsAsync(CancellationToken cancellationToken = default);

    Task<(bool Success, string Message)> TestConnectionAsync(CancellationToken cancellationToken = default);

    async Task<(bool Success, string Message, List<ModelInfo> Models)> TestConnectionWithModelsAsync(CancellationToken cancellationToken = default)
    {
        var (ok, msg) = await TestConnectionAsync(cancellationToken);
        var models = ok ? await GetModelsAsync(cancellationToken) : new List<ModelInfo>();
        return (ok, msg, models);
    }
}
