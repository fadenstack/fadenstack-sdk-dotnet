using System.Text.Json;
using System.Text.Json.Nodes;
using Fadenstack.Chat;
using Microsoft.Extensions.AI;

namespace Fadenstack.Endpoints;

/// <summary>
/// The chat request for a person's own endpoint: <see cref="ChatWire"/>'s OpenAI shape, without anything that is the
/// gateway's (review R2: <c>ChatWire</c> writes <c>faden.session_id</c> and <c>faden.skills</c> as <c>session_id</c> and
/// <c>skills</c>, and copies unprefixed keys into the body), and in the endpoint's dialect.
/// </summary>
internal static class EndpointWire
{
    /// <summary>
    /// The extra request fields an app may pass through <c>ChatOptions.AdditionalProperties</c>: sampling knobs that many
    /// servers know. Nothing else goes to the endpoint; in particular never a field that switches a watermark off (F10).
    /// </summary>
    internal static readonly IReadOnlyCollection<string> PassThrough = ["top_k", "min_p", "repetition_penalty", "parallel_tool_calls"];

    public static JsonObject Request(IEnumerable<ChatMessage> messages, ChatOptions? options, string model, bool stream,
        EndpointDialect dialect)
    {
        var unread = IsUnread(options);
        var body = ChatWire.Request(messages, Clean(options), model, stream);
        if (!dialect.StreamUsage)
        {
            body.Remove("stream_options");
        }
        if (dialect.MaxTokens == MaxTokensField.MaxCompletionTokens && body["max_tokens"] is { } max)
        {
            body.Remove("max_tokens");
            body["max_completion_tokens"] = max.DeepClone();
        }
        var effort = body["reasoning_effort"]?.GetValue<string>();
        body.Remove("reasoning_effort");
        if (effort is not null)
        {
            switch (dialect.Thinking)
            {
                case ThinkingSwitch.ReasoningEffort:
                    var levels = dialect.EffortLevels != false;
                    if (effort == "none")
                    {
                        // A model that thinks when told "none" (gpt-oss) has "low" as its lowest level: Off sends that. One with
                        // no levels (qwen3 on Ollama) cannot stop: Off sends no field, so the server keeps the reasoning out of
                        // the answer text.
                        if (!dialect.ThinksWhenOff)
                        {
                            body["reasoning_effort"] = "none";
                        }
                        else if (levels)
                        {
                            body["reasoning_effort"] = "low";
                        }
                    }
                    else if (levels)
                    {
                        body["reasoning_effort"] = effort == "xhigh" && !dialect.ExtraHighEffort ? "high" : effort;
                    }
                    // No levels: a level sends no field, and the model thinks as it does by default.
                    break;
                case ThinkingSwitch.ChatTemplateKwargs:
                    body["chat_template_kwargs"] = new JsonObject { ["enable_thinking"] = effort != "none" };
                    // A level also goes as reasoning_effort, for a model that reads one (gpt-oss on vLLM and SGLang); a chat
                    // template that does not (Qwen3) ignores it. These servers know low, medium and high: xhigh goes as high.
                    // Off is the switch alone.
                    if (effort != "none" && dialect.EffortLevels != false)
                    {
                        body["reasoning_effort"] = effort == "xhigh" ? "high" : effort;
                    }
                    break;
            }
        }
        if (body["messages"] is JsonArray list)
        {
            foreach (var message in list.OfType<JsonObject>())
            {
                message.Remove("name"); // the person's name stays on the device (data minimisation)
            }
        }
        // Text people read: the mark is asked for where the server takes a request, and never switched off. Only an answer
        // nobody reads (the caller said so) may go without it, and only where the server has the switch (F10).
        if (!unread && dialect.RequestWatermark)
        {
            body["watermark"] = new JsonObject { ["enabled"] = true };
        }
        else if (unread && dialect.WatermarkSwitchOff == WatermarkSwitchOff.WatermarkingFalse)
        {
            body["watermarking"] = false;
        }
        else if (unread && dialect.WatermarkSwitchOff == WatermarkSwitchOff.WatermarkEnabledFalse)
        {
            body["watermark"] = new JsonObject { ["enabled"] = false };
        }
        return body;
    }

    /// <summary>Whether the caller said no person reads this answer (<see cref="FadenstackChatOptions.Unread"/>, exactly <c>true</c>).</summary>
    public static bool IsUnread(ChatOptions? options) =>
        options?.AdditionalProperties?.TryGetValue(FadenstackChatOptions.Unread, out var value) == true && value is true;

    /// <summary>The options without the gateway's keys and without any extra key that is not passed through.</summary>
    private static ChatOptions? Clean(ChatOptions? options)
    {
        if (options?.AdditionalProperties is not { Count: > 0 } extra)
        {
            return options;
        }
        var clean = options.Clone();
        clean.AdditionalProperties = new AdditionalPropertiesDictionary();
        foreach (var pair in extra)
        {
            if (PassThrough.Contains(pair.Key))
            {
                clean.AdditionalProperties[pair.Key] = pair.Value;
            }
        }
        return clean;
    }

    /// <summary>
    /// Whether the request's sampling is deterministic (temperature 0, top-k 1), which defeats a text watermark (F10): the
    /// record then says the endpoint's mark may not apply.
    /// </summary>
    public static bool Deterministic(ChatOptions? options) =>
        options?.Temperature == 0f
        || (options?.AdditionalProperties is { } extra && extra.TryGetValue("top_k", out var k) && k is not null
            && double.TryParse(Convert.ToString(k, System.Globalization.CultureInfo.InvariantCulture), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var topK) && topK == 1);
}

/// <summary>
/// What an endpoint's answer says about its text watermark (part of D18), on the answer's
/// <c>AdditionalProperties[FadenstackChatOptions.EndpointMarking]</c>: whether the request asked for it, whether the server
/// confirmed it (xAI's <c>x-watermark</c> header, the only per-answer confirmation found), and whether the sampling was
/// deterministic, which defeats it.
/// </summary>
public sealed record EndpointMarking
{
    /// <summary>The request asked the server for its watermark (SGLang's per-request setting).</summary>
    public bool Requested { get; init; }

    /// <summary>The server said whether this answer is watermarked (<c>x-watermark</c>); null when it said nothing.</summary>
    public bool? Confirmed { get; init; }

    /// <summary>Temperature 0 or top-k 1: a watermark may not apply to this answer.</summary>
    public bool Deterministic { get; init; }

    internal static bool? Header(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        null or "" => null,
        "true" or "1" or "yes" or "on" or "watermarked" or "applied" => true,
        "false" or "0" or "no" or "off" or "none" or "not_applied" => false,
        _ => null,
    };
}
