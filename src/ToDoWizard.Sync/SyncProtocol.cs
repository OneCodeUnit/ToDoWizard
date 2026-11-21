using System.Collections.Immutable;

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
    int ProtocolVersion, Guid VaultId, Guid OperationId, Guid DeviceId, int KeyVersion,
    ImmutableArray<byte> Nonce, ImmutableArray<byte> Ciphertext)
{
    // Upper bound for a base64url envelope in compact JSON, including separators.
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
public sealed record DownloadPage(Guid VaultId, Guid Epoch, long After, long Head, ImmutableArray<JournalEntry> Entries);
public sealed record ConfirmedOperation(Guid OperationId, long Position);
public sealed record UploadReceipt(Guid VaultId, Guid Epoch, ImmutableArray<ConfirmedOperation> Operations);

public sealed class SyncProtocolException(string message, Exception? innerException = null) : Exception(message, innerException);
