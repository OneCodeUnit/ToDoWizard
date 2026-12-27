using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ToDoWizard.Sync;

public static class SnapshotProtocol
{
    public const int FormatVersion = 1;
    public const int MaxCiphertextBytes = 4 * 1024 * 1024;
    public const int MaxRequestBytes = 6 * 1024 * 1024;
    public const int MaxOperations = 25_000;
}

public sealed record JournalSnapshot(
    [property: JsonRequired] Guid Epoch,
    [property: JsonRequired, JsonConverter(typeof(DecimalInt64Converter))] long Position,
    [property: JsonRequired] SnapshotEnvelope Envelope,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int FormatVersion = 0)
{
    public void Validate(Guid vaultId)
    {
        var maximum = FormatVersion == 0 ? SyncProtocol.MaxCiphertextBytes : SnapshotProtocol.MaxCiphertextBytes;
        if (FormatVersion is not (0 or SnapshotProtocol.FormatVersion) || Epoch == Guid.Empty || Position < 0 ||
            (FormatVersion != 0 && (Position == 0 || Position > SnapshotProtocol.MaxOperations)) ||
            Envelope is not { ProtocolVersion: SyncProtocol.Version, KeyVersion: > 0 } ||
            vaultId == Guid.Empty || Envelope.VaultId != vaultId || Envelope.OperationId == Guid.Empty ||
            Envelope.DeviceId == Guid.Empty || Envelope.Nonce.IsDefault || Envelope.Nonce.Length != 12 ||
            Envelope.Ciphertext.IsDefault || Envelope.Ciphertext.Length <= 16 || Envelope.Ciphertext.Length > maximum)
        {
            throw new SyncProtocolException("Invalid snapshot metadata or envelope.");
        }
    }
}

public sealed record SnapshotEnvelope(
    [property: JsonRequired] int ProtocolVersion,
    [property: JsonRequired] Guid VaultId,
    [property: JsonRequired] Guid OperationId,
    [property: JsonRequired] Guid DeviceId,
    [property: JsonRequired] int KeyVersion,
    [property: JsonRequired, JsonConverter(typeof(EnvelopeBytesJsonConverter))] ImmutableArray<byte> Nonce,
    [property: JsonRequired, JsonConverter(typeof(SnapshotBytesJsonConverter))] ImmutableArray<byte> Ciphertext);

public static class SnapshotPayload
{
    public static byte[]? Encode(IReadOnlyCollection<SyncOperation> operations, long position, int maximumBytes)
    {
        if (position > SnapshotProtocol.MaxOperations) return null;
        Validate(operations, position);
        using var buffer = new MemoryStream();
        try
        {
            using var writer = new Utf8JsonWriter(buffer);
            writer.WriteStartArray();
            foreach (var operation in operations)
            {
                JsonSerializer.Serialize(writer, operation, OperationPayload.Context.SyncOperation);
                writer.Flush();
                if (buffer.Length >= maximumBytes) return null;
            }
            writer.WriteEndArray();
            writer.Flush();
            return buffer.ToArray();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer.GetBuffer().AsSpan());
        }
    }

    public static ImmutableArray<SyncOperation> Decode(ReadOnlySpan<byte> plaintext, long position)
    {
        try
        {
            var operations = JsonSerializer.Deserialize(plaintext, OperationPayload.Context.ImmutableArraySyncOperation);
            if (operations.IsDefault)
            {
                throw new SyncProtocolException("The snapshot operations are missing.");
            }
            Validate(operations, position);
            return operations;
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException)
        {
            throw new SyncProtocolException("Invalid snapshot payload.", exception);
        }
    }

    private static void Validate(IReadOnlyCollection<SyncOperation> operations, long position)
    {
        if (position <= 0 || position > SnapshotProtocol.MaxOperations || operations.Count != position)
        {
            throw new SyncProtocolException("Snapshot length does not match its journal position.");
        }
        HashSet<Guid> ids = [with(capacity: operations.Count)];
        HashSet<LogicalVersion> versions = [with(capacity: operations.Count)];
        foreach (var operation in operations)
        {
            if (operation?.Mutation is null || operation.Id == Guid.Empty ||
                !ids.Add(operation.Id) || !versions.Add(operation.Version))
            {
                throw new SyncProtocolException("Invalid or duplicate snapshot operation.");
            }
            operation.Mutation.Validate(operation.Version);
        }
    }
}
