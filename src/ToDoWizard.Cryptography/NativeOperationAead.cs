using System.Security.Cryptography;

namespace ToDoWizard.Cryptography;

public sealed class NativeOperationAead : IOperationAead
{
    public ValueTask<byte[]> SealAsync(byte[] rootKey, OperationAeadContext context, byte[] plaintext)
    {
        if (!AesGcm.IsSupported) throw new PlatformNotSupportedException("Use Web Crypto in the browser.");

        Span<byte> workingKey = stackalloc byte[VaultKey.SecretSize];
        try
        {
            HKDF.DeriveKey(HashAlgorithmName.SHA256, rootKey, workingKey, context.Salt, context.KeyInfo);
            using var aes = new AesGcm(workingKey, OperationCipher.TagSize);
            var output = new byte[plaintext.Length + OperationCipher.TagSize];
            aes.Encrypt(context.Nonce, plaintext, output.AsSpan(0, plaintext.Length), output.AsSpan(plaintext.Length), context.AssociatedData);
            return ValueTask.FromResult(output);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(workingKey);
        }
    }

    public ValueTask<byte[]?> OpenAsync(byte[] rootKey, OperationAeadContext context, byte[] ciphertext)
    {
        if (!AesGcm.IsSupported) throw new PlatformNotSupportedException("Use Web Crypto in the browser.");

        Span<byte> workingKey = stackalloc byte[VaultKey.SecretSize];
        var withoutTag = ciphertext.Length - OperationCipher.TagSize;
        var plaintext = new byte[withoutTag];
        var authenticated = false;
        try
        {
            HKDF.DeriveKey(HashAlgorithmName.SHA256, rootKey, workingKey, context.Salt, context.KeyInfo);
            using var aes = new AesGcm(workingKey, OperationCipher.TagSize);
            aes.Decrypt(context.Nonce, ciphertext.AsSpan(0, withoutTag), ciphertext.AsSpan(withoutTag), plaintext, context.AssociatedData);
            authenticated = true;
            return ValueTask.FromResult<byte[]?>(plaintext);
        }
        catch (AuthenticationTagMismatchException)
        {
            return ValueTask.FromResult<byte[]?>(null);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(workingKey);
            if (!authenticated) CryptographicOperations.ZeroMemory(plaintext);
        }
    }
}
