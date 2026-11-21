using System.Buffers.Binary;
using System.Buffers.Text;
using System.Security.Cryptography;

namespace ToDoWizard.Cryptography;

public sealed class VaultKey : IDisposable
{
    internal const int SecretSize = 32;
    private readonly byte[] secret;
    private bool disposed;

    internal VaultKey(Guid vaultId, int version, ReadOnlySpan<byte> secret)
    {
        VaultId = vaultId;
        Version = version;
        this.secret = secret.ToArray();
    }

    public Guid VaultId { get; }
    public int Version { get; }

    internal byte[] CopySecret()
    {
        lock (secret)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return (byte[])secret.Clone();
        }
    }

    public void Dispose()
    {
        lock (secret)
        {
            CryptographicOperations.ZeroMemory(secret);
            disposed = true;
        }
    }
}

public sealed class PendingVaultSetup : IDisposable
{
    private readonly object gate = new();
    private VaultKey? pendingKey;

    private PendingVaultSetup(VaultKey key) => pendingKey = key;

    public static PendingVaultSetup Begin(Guid vaultId)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(vaultId, Guid.Empty);
        Span<byte> secret = stackalloc byte[VaultKey.SecretSize];
        try
        {
            RandomNumberGenerator.Fill(secret);
            return new PendingVaultSetup(new VaultKey(vaultId, 1, secret));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
        }
    }

    public string GetRecoveryCode()
    {
        lock (gate)
        {
            return RecoveryCode.Export(GetPendingKey());
        }
    }

    public VaultKey ConfirmSaved(string reenteredCode)
    {
        lock (gate)
        {
            var key = GetPendingKey();
            using var candidate = RecoveryCode.Import(key.VaultId, reenteredCode);
            var expected = key.CopySecret();
            var provided = candidate.CopySecret();
            try
            {
                if (candidate.Version != key.Version || !CryptographicOperations.FixedTimeEquals(expected, provided))
                {
                    throw new InvalidRecoveryCodeException();
                }

                pendingKey = null;
                return key;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(expected);
                CryptographicOperations.ZeroMemory(provided);
            }
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            pendingKey?.Dispose();
            pendingKey = null;
        }
    }

    private VaultKey GetPendingKey() => pendingKey ?? throw new InvalidOperationException("Key setup has ended.");
}

public sealed class InvalidRecoveryCodeException() : CryptographicException("Invalid recovery code for this vault.");

internal static class RecoveryCode
{
    private const string Prefix = "TDW1-";
    private const int VaultSize = 16;
    private const int VersionSize = 4;
    private const int BodySize = VaultSize + VersionSize + VaultKey.SecretSize;
    private const int ChecksumSize = 4;
    private const int CodeSize = BodySize + ChecksumSize;

    public static string Export(VaultKey key)
    {
        Span<byte> bytes = stackalloc byte[CodeSize];
        var secret = key.CopySecret();
        try
        {
            key.VaultId.TryWriteBytes(bytes, bigEndian: true, out _);
            BinaryPrimitives.WriteInt32BigEndian(bytes[VaultSize..], key.Version);
            secret.CopyTo(bytes[(VaultSize + VersionSize)..]);
            WriteChecksum(bytes[..BodySize], bytes[BodySize..]);
            return Prefix + Base64Url.EncodeToString(bytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    public static VaultKey Import(Guid expectedVaultId, string code)
    {
        var text = code.AsSpan().Trim();
        var encodedLength = Base64Url.GetEncodedLength(CodeSize);
        if (expectedVaultId == Guid.Empty || text.Length != Prefix.Length + encodedLength ||
            !text.StartsWith(Prefix, StringComparison.Ordinal))
        {
            throw new InvalidRecoveryCodeException();
        }

        Span<byte> bytes = stackalloc byte[CodeSize];
        Span<char> canonical = stackalloc char[encodedLength];
        Span<byte> checksum = stackalloc byte[ChecksumSize];
        try
        {
            var encoded = text[Prefix.Length..];
            if (!Base64Url.TryDecodeFromChars(encoded, bytes, out var length) || length != CodeSize ||
                !Base64Url.TryEncodeToChars(bytes, canonical, out var written) || !encoded.SequenceEqual(canonical[..written]))
            {
                throw new InvalidRecoveryCodeException();
            }

            WriteChecksum(bytes[..BodySize], checksum);
            var vaultId = new Guid(bytes[..VaultSize], bigEndian: true);
            var version = BinaryPrimitives.ReadInt32BigEndian(bytes[VaultSize..]);
            if (vaultId != expectedVaultId || version <= 0 || !CryptographicOperations.FixedTimeEquals(bytes[BodySize..], checksum))
            {
                throw new InvalidRecoveryCodeException();
            }

            return new VaultKey(vaultId, version, bytes[(VaultSize + VersionSize)..BodySize]);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            CryptographicOperations.ZeroMemory(checksum);
            canonical.Clear();
        }
    }

    private static void WriteChecksum(ReadOnlySpan<byte> body, Span<byte> checksum)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        try
        {
            SHA256.HashData(body, hash);
            hash[..ChecksumSize].CopyTo(checksum);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(hash);
        }
    }
}
