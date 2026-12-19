using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Security.Cryptography;
using ToDoWizard.Sync;

namespace ToDoWizard.Cryptography;

public sealed class SnapshotCipher(IOperationAead aead)
{
    public async ValueTask<JournalSnapshot?> TrySealAsync(VaultKey key, Guid epoch, long position, Guid deviceId,
        IReadOnlyCollection<SyncOperation> operations)
    {
        if (epoch == Guid.Empty || deviceId == Guid.Empty)
        {
            throw new SyncProtocolException("The snapshot requires a journal and a device.");
        }
        var plaintext = SnapshotPayload.Encode(operations, position, SnapshotProtocol.MaxCiphertextBytes - OperationCipher.TagSize);
        if (plaintext is null) return null;

        byte[]? secret = null;
        try
        {
            var nonce = RandomNumberGenerator.GetBytes(OperationCipher.NonceSize);
            var envelope = new SnapshotEnvelope(SyncProtocol.Version, key.VaultId, Guid.NewGuid(), deviceId,
                key.Version, nonce.ToImmutableArray(), []);
            var snapshot = new JournalSnapshot(epoch, position, envelope, SnapshotProtocol.FormatVersion);
            secret = key.CopySecret();
            var ciphertext = await aead.SealAsync(secret, Context(snapshot), plaintext);
            if (ciphertext.Length != plaintext.Length + OperationCipher.TagSize)
            {
                throw new CryptographicException("Unexpected AES-GCM output length.");
            }
            return snapshot with { Envelope = envelope with { Ciphertext = ciphertext.ToImmutableArray() } };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            if (secret is not null) CryptographicOperations.ZeroMemory(secret);
        }
    }

    public async ValueTask<ImmutableArray<SyncOperation>> OpenAsync(VaultKey key, JournalSnapshot snapshot)
    {
        snapshot.Validate(key.VaultId);
        var envelope = snapshot.Envelope;
        if (snapshot.FormatVersion != SnapshotProtocol.FormatVersion || envelope.KeyVersion != key.Version)
        {
            throw new OperationAuthenticationException();
        }

        var secret = key.CopySecret();
        byte[]? plaintext = null;
        try
        {
            plaintext = await aead.OpenAsync(secret, Context(snapshot), envelope.Ciphertext.ToArray());
            if (plaintext is null || plaintext.Length != envelope.Ciphertext.Length - OperationCipher.TagSize)
            {
                throw new OperationAuthenticationException();
            }
            return SnapshotPayload.Decode(plaintext, snapshot.Position);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
            if (plaintext is not null) CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static OperationAeadContext Context(JournalSnapshot snapshot)
    {
        var aadPrefix = "ToDoWizard/snapshot/v1\0"u8;
        var keyPrefix = "ToDoWizard/snapshot-key/v1\0"u8;
        var aad = new byte[aadPrefix.Length + 84];
        aadPrefix.CopyTo(aad);
        var header = aad.AsSpan(aadPrefix.Length);
        var envelope = snapshot.Envelope;
        BinaryPrimitives.WriteInt32BigEndian(header, envelope.ProtocolVersion);
        BinaryPrimitives.WriteInt32BigEndian(header[4..], snapshot.FormatVersion);
        envelope.VaultId.TryWriteBytes(header[8..24], bigEndian: true, out _);
        snapshot.Epoch.TryWriteBytes(header[24..40], bigEndian: true, out _);
        BinaryPrimitives.WriteInt64BigEndian(header[40..], snapshot.Position);
        envelope.OperationId.TryWriteBytes(header[48..64], bigEndian: true, out _);
        envelope.DeviceId.TryWriteBytes(header[64..80], bigEndian: true, out _);
        BinaryPrimitives.WriteInt32BigEndian(header[80..], envelope.KeyVersion);

        var info = new byte[keyPrefix.Length + aad.Length];
        keyPrefix.CopyTo(info);
        aad.CopyTo(info.AsSpan(keyPrefix.Length));
        return new OperationAeadContext(header[8..24].ToArray(), info, envelope.Nonce.ToArray(), aad);
    }
}
