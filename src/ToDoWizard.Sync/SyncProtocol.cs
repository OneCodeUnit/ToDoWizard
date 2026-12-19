using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace ToDoWizard.Sync;

public static class SyncProtocol
{
    public const int Version = 1;
    public const int MaxChanges = 100;
    public const int MaxBodyBytes = 1024 * 1024;
    public const int MaxCiphertextBytes = 128 * 1024;
    public const int MaxNonceBytes = 32;
    public const int MaxNoteParents = 128;

    public static TimeSpan RetryDelay(int failureCount, Random random)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(failureCount);
        var ceiling = Math.Min(30_000, 500 * (1 << Math.Min(failureCount, 6)));
        return TimeSpan.FromMilliseconds(random.Next(ceiling + 1));
    }
}

public sealed record OperationEnvelope(
    [property: JsonPropertyName("protocolVersion"), JsonRequired] int ProtocolVersion,
    [property: JsonPropertyName("vaultId"), JsonRequired] Guid VaultId,
    [property: JsonPropertyName("operationId"), JsonRequired] Guid OperationId,
    [property: JsonPropertyName("deviceId"), JsonRequired] Guid DeviceId,
    [property: JsonPropertyName("keyVersion"), JsonRequired] int KeyVersion,
    [property: JsonPropertyName("nonce"), JsonRequired, JsonConverter(typeof(EnvelopeBytesJsonConverter))] ImmutableArray<byte> Nonce,
    [property: JsonPropertyName("ciphertext"), JsonRequired, JsonConverter(typeof(EnvelopeBytesJsonConverter))] ImmutableArray<byte> Ciphertext)
{
    // Upper bound for a base64url envelope in compact JSON, including separators.
    [JsonIgnore]
    public int WireSizeBound => 512 + (4 * (Nonce.Length + Ciphertext.Length) + 2) / 3;

    public void Validate(Guid vaultId)
    {
        if (ProtocolVersion != SyncProtocol.Version)
        {
            throw new SyncProtocolException("Unsupported protocol version.");
        }

        if (VaultId == Guid.Empty || VaultId != vaultId || OperationId == Guid.Empty || DeviceId == Guid.Empty ||
            KeyVersion <= 0 || Nonce.IsDefaultOrEmpty || Nonce.Length > SyncProtocol.MaxNonceBytes ||
            Ciphertext.IsDefaultOrEmpty || Ciphertext.Length > SyncProtocol.MaxCiphertextBytes)
        {
            throw new SyncProtocolException("Invalid operation envelope.");
        }
    }
}

public sealed record JournalEntry(long Position, OperationEnvelope Envelope);
public sealed record DownloadPage(Guid VaultId, Guid Epoch, long After, long Head, ImmutableArray<JournalEntry> Entries)
{
    public void ValidateEntries()
    {
        if (Entries.IsDefault || Entries.Length > SyncProtocol.MaxChanges ||
            Entries.Any(entry => entry?.Envelope is null))
        {
            throw new SyncProtocolException("Invalid journal entries.");
        }
    }
}
public sealed record ConfirmedOperation(Guid OperationId, long Position);
public sealed record UploadReceipt(Guid VaultId, Guid Epoch, ImmutableArray<ConfirmedOperation> Operations)
{
    public void ValidateOperations()
    {
        if (Operations.IsDefaultOrEmpty || Operations.Length > SyncProtocol.MaxChanges ||
            Operations.Any(item => item is null || item.Position <= 0 || item.OperationId == Guid.Empty) ||
            Operations.Select(item => item.OperationId).Distinct().Count() != Operations.Length ||
            Operations.Select(item => item.Position).Distinct().Count() != Operations.Length)
        {
            throw new SyncProtocolException("Invalid confirmation batch.");
        }
    }
}

public sealed class SyncProtocolException(string message, Exception? innerException = null) : Exception(message, innerException);
