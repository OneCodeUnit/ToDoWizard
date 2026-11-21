using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Security.Cryptography;
using ToDoWizard.Sync;

namespace ToDoWizard.Cryptography;

public readonly record struct OperationAeadContext(byte[] Salt, byte[] KeyInfo, byte[] Nonce, byte[] AssociatedData);

public interface IOperationAead
{
    ValueTask<byte[]> SealAsync(byte[] rootKey, OperationAeadContext context, byte[] plaintext);
    ValueTask<byte[]?> OpenAsync(byte[] rootKey, OperationAeadContext context, byte[] ciphertext);
}

public sealed class OperationAuthenticationException() : CryptographicException("The operation could not be authenticated with this vault key.");

public sealed class OperationCipher(IOperationAead aead)
{
    public const int NonceSize = 12;
    public const int TagSize = 16;

    public async ValueTask<VaultKey> RecoverAsync(Guid vaultId, string recoveryCode, OperationEnvelope verificationEnvelope)
    {
        var key = RecoveryCode.Import(vaultId, recoveryCode);
        try
        {
            await OpenAsync(key, verificationEnvelope);
            return key;
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    public async ValueTask<OperationEnvelope> SealAsync(VaultKey key, SyncOperation operation)
    {
        var plaintext = OperationPayload.Encode(operation);
        byte[]? secret = null;
        try
        {
            if (plaintext.Length > SyncProtocol.MaxCiphertextBytes - TagSize)
            {
                throw new SyncProtocolException("Operation body exceeds the ciphertext limit.");
            }

            var nonce = RandomNumberGenerator.GetBytes(NonceSize);
            var context = CreateContext(SyncProtocol.Version, key.VaultId, operation.Id,
                operation.Version.DeviceId, key.Version, nonce);
            secret = key.CopySecret();
            var cipher = await aead.SealAsync(secret, context, plaintext);
            if (cipher.Length != plaintext.Length + TagSize)
            {
                throw new CryptographicException("Unexpected AES-GCM output length.");
            }

            return new OperationEnvelope(SyncProtocol.Version, key.VaultId, operation.Id, operation.Version.DeviceId,
                key.Version, nonce.ToImmutableArray(), cipher.ToImmutableArray());
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
            if (secret is not null) CryptographicOperations.ZeroMemory(secret);
        }
    }

    public async ValueTask<SyncOperation> OpenAsync(VaultKey key, OperationEnvelope envelope)
    {
        envelope.Validate(key.VaultId);
        if (envelope.KeyVersion != key.Version || envelope.Nonce.Length != NonceSize || envelope.Ciphertext.Length <= TagSize)
        {
            throw new OperationAuthenticationException();
        }

        var context = CreateContext(envelope.ProtocolVersion, envelope.VaultId, envelope.OperationId,
            envelope.DeviceId, envelope.KeyVersion, envelope.Nonce.ToArray());
        var secret = key.CopySecret();
        byte[]? plaintext = null;
        try
        {
            plaintext = await aead.OpenAsync(secret, context, envelope.Ciphertext.ToArray());
            if (plaintext is null || plaintext.Length != envelope.Ciphertext.Length - TagSize)
            {
                throw new OperationAuthenticationException();
            }

            return OperationPayload.Decode(envelope, plaintext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
            if (plaintext is not null) CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static OperationAeadContext CreateContext(int protocolVersion, Guid vaultId, Guid operationId,
        Guid deviceId, int keyVersion, byte[] nonce)
    {
        var aadPrefix = "ToDoWizard/operation/v1\0"u8;
        var infoPrefix = "ToDoWizard/operation-key/v1\0"u8;
        var aad = new byte[aadPrefix.Length + 56];
        aadPrefix.CopyTo(aad);

        var header = aad.AsSpan(aadPrefix.Length);
        BinaryPrimitives.WriteInt32BigEndian(header, protocolVersion);
        vaultId.TryWriteBytes(header[4..20], bigEndian: true, out _);
        operationId.TryWriteBytes(header[20..36], bigEndian: true, out _);
        deviceId.TryWriteBytes(header[36..52], bigEndian: true, out _);
        BinaryPrimitives.WriteInt32BigEndian(header[52..], keyVersion);

        var info = new byte[infoPrefix.Length + aad.Length];
        infoPrefix.CopyTo(info);
        aad.CopyTo(info.AsSpan(infoPrefix.Length));
        return new OperationAeadContext(header[4..20].ToArray(), info, nonce, aad);
    }
}
