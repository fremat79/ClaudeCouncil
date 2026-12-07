using System.Text.Json;
using System.Text.Json.Serialization;

namespace CouncilMesh.Core.Protocol;

/// <summary>
/// One protocol message. Every hop (console ↔ hub ↔ node) carries envelopes as single WebSocket
/// text messages. <see cref="Id"/> is unique per message and makes resends idempotent;
/// <see cref="Corr"/> ties a reply (ack, error, result) to the request it answers.
/// </summary>
public sealed record Envelope
{
    public const int CurrentVersion = 1;

    public int V { get; init; } = CurrentVersion;
    public string Id { get; init; } = NewId();
    public required string Type { get; init; }
    public DateTimeOffset Ts { get; init; } = DateTimeOffset.UtcNow;
    public string? From { get; init; }
    public string? To { get; init; }
    public string? Council { get; init; }
    public string? Corr { get; init; }
    public JsonElement? Body { get; init; }

    public static string NewId() => Guid.NewGuid().ToString("N");

    public static Envelope Create<T>(string type, T body, string? corr = null, string? council = null, string? from = null, string? to = null) => new()
    {
        Type = type,
        Body = JsonSerializer.SerializeToElement(body, MeshJson.Options),
        Corr = corr,
        Council = council,
        From = from,
        To = to,
    };

    /// <summary>The body as <typeparamref name="T"/>; throws <see cref="ProtocolException"/> when missing or malformed.</summary>
    public T BodyAs<T>()
    {
        if (Body is not { } body) throw new ProtocolException("bad_request", $"'{Type}' has no body.");
        try
        {
            return body.Deserialize<T>(MeshJson.Options)
                   ?? throw new ProtocolException("bad_request", $"'{Type}' has an empty body.");
        }
        catch (JsonException ex)
        {
            throw new ProtocolException("bad_request", $"'{Type}' has a malformed body: {ex.Message}");
        }
    }

    /// <summary>A reply to this envelope (its <see cref="Id"/> becomes the reply's <see cref="Corr"/>).</summary>
    public Envelope Reply<T>(string type, T body) => Create(type, body, corr: Id, council: Council);

    public Envelope ErrorReply(string code, string message) => Reply(MessageTypes.Error, new ErrorBody(code, message));

    public string Serialize() => JsonSerializer.Serialize(this, MeshJson.Options);

    public static Envelope Deserialize(string json)
    {
        Envelope? e;
        try
        {
            e = JsonSerializer.Deserialize<Envelope>(json, MeshJson.Options);
        }
        catch (JsonException ex)
        {
            throw new ProtocolException("bad_json", ex.Message);
        }
        if (e is null || string.IsNullOrEmpty(e.Type)) throw new ProtocolException("bad_json", "Envelope without a type.");
        if (e.V != CurrentVersion) throw new ProtocolException("bad_version", $"Protocol version {e.V} is not supported (expected {CurrentVersion}).");
        return e;
    }
}

public sealed class ProtocolException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public static class MeshJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };
}
