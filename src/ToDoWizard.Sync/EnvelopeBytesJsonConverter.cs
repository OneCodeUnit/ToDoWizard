using System.Buffers.Text;
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ToDoWizard.Sync;

internal sealed class EnvelopeBytesJsonConverter : JsonConverter<ImmutableArray<byte>>
{
    public override ImmutableArray<byte> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var value = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
        if (string.IsNullOrEmpty(value) || value.Length > Base64Url.GetEncodedLength(SyncProtocol.MaxCiphertextBytes) ||
            !Base64Url.IsValid(value))
        {
            throw new JsonException("Invalid binary envelope field.");
        }

        var bytes = Base64Url.DecodeFromChars(value);
        if (Base64Url.EncodeToString(bytes) != value)
        {
            throw new JsonException("Expected Base64url without padding.");
        }

        return bytes.ToImmutableArray();
    }

    public override void Write(Utf8JsonWriter writer, ImmutableArray<byte> value, JsonSerializerOptions options) =>
        writer.WriteStringValue(Base64Url.EncodeToString(value.AsSpan()));
}
