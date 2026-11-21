using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ToDoWizard.Domain;
using ToDoWizard.Sync;

namespace ToDoWizard.Cryptography.Tests;

[TestClass]
public sealed class OperationCipherTests
{
    private static readonly OperationCipher Cipher = new(new NativeOperationAead());

    [TestMethod]
    public async Task FixedVectorMatchesNativeEncryptionAndCanBeOpenedFromRecoveryCode()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "TestData", "operation-crypto-v1.json");
        var vector = JsonSerializer.Deserialize<Vector>(File.ReadAllBytes(path), JsonSerializerOptions.Web)!;
        var envelope = new OperationEnvelope(1, vector.VaultId, vector.OperationId, vector.DeviceId, 1,
            Bytes(vector.Nonce).ToImmutableArray(), Bytes(vector.Ciphertext).ToImmutableArray());
        using var key = await Cipher.RecoverAsync(vector.VaultId, vector.RecoveryCode, envelope);

        var opened = await Cipher.OpenAsync(key, envelope);
        Assert.AreEqual(vector.OperationId, opened.Id);
        Assert.AreEqual(new LogicalVersion(7, vector.DeviceId), opened.Version);
        Assert.AreEqual("Fixture title", opened.Mutation.Task?.Title);

        var context = new OperationAeadContext(Bytes(vector.Salt), Bytes(vector.KeyInfo), Bytes(vector.Nonce), Bytes(vector.AssociatedData));
        var ciphertext = await new NativeOperationAead().SealAsync(Bytes(vector.Root), context, Encoding.UTF8.GetBytes(vector.Plaintext));
        CollectionAssert.AreEqual(Bytes(vector.Ciphertext), ciphertext);
    }

    [TestMethod]
    public async Task RecoveryOnAnotherDeviceOpensTheOperationBeforeItIsApplied()
    {
        var vault = Guid.NewGuid();
        var first = new SyncReplica(vault, Guid.NewGuid());
        var second = new SyncReplica(vault, Guid.NewGuid());
        var id = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var listId = Guid.NewGuid();
        var due = TaskDue.On(new DateOnly(2027, 1, 1));
        var task = new TaskPatch("Private fixture title", new NoteChange("Private fixture note", []),
            new TaskPlacement(listId, 0), new DueChange(due), true, new CompletionChange(null));
        var pending = first.Queue(id, new EntityMutation(EntityKind.Task, taskId, Task: task)).Pending[id];

        using var setup = PendingVaultSetup.Begin(vault);
        var code = setup.GetRecoveryCode();
        using var authorKey = setup.ConfirmSaved(code);
        var sealedOperation = await Cipher.SealAsync(authorKey, pending);
        using var recoveredKey = await Cipher.RecoverAsync(vault, code, sealedOperation);
        var downloaded = await Cipher.OpenAsync(recoveredKey, sealedOperation);
        var page = new DownloadPage(vault, Guid.NewGuid(), 0, 1, [new JournalEntry(1, sealedOperation)]);
        var committed = second.ApplyPage(page, _ => downloaded);
        var result = committed.Projection.FindTask(taskId)!.Task;

        Assert.AreEqual("Private fixture title", result.Title);
        Assert.AreEqual("Private fixture note", result.Note);
        Assert.AreEqual(due, result.Due);
        Assert.AreEqual(1L, committed.Cursor);
        Assert.AreEqual(0L, second.Cursor);
        Assert.HasCount(OperationCipher.NonceSize, sealedOperation.Nonce);
        Assert.IsLessThanOrEqualTo(SyncProtocol.MaxCiphertextBytes, sealedOperation.Ciphertext.Length);
        Assert.AreEqual(-1, sealedOperation.Ciphertext.AsSpan().IndexOf("Private fixture"u8));
        var serialized = JsonSerializer.Serialize(sealedOperation);
        Assert.DoesNotContain("Private fixture", serialized);
        Assert.DoesNotContain(code, serialized);
        using var json = JsonDocument.Parse(serialized);
        Assert.DoesNotContain("=", json.RootElement.GetProperty("ciphertext").GetString()!);
        Assert.IsFalse(json.RootElement.TryGetProperty("WireSizeBound", out _));
        var received = JsonSerializer.Deserialize<OperationEnvelope>(serialized)!;
        Assert.AreEqual(downloaded.Mutation.Task?.Title, (await Cipher.OpenAsync(recoveredKey, received)).Mutation.Task?.Title);
    }

    [TestMethod]
    public async Task WrongKeyAndAlteredCiphertextOrMetadataAreRejected()
    {
        var vault = Guid.NewGuid();
        var operation = new SyncOperation(Guid.NewGuid(), new LogicalVersion(1, Guid.NewGuid()),
            new EntityMutation(EntityKind.Task, Guid.NewGuid(), Task: new TaskPatch(Title: "Sensitive test title")));
        using var setup = PendingVaultSetup.Begin(vault);
        var code = setup.GetRecoveryCode();
        using var key = setup.ConfirmSaved(code);
        using var otherSetup = PendingVaultSetup.Begin(vault);
        var wrongCode = otherSetup.GetRecoveryCode();
        using var wrongKey = otherSetup.ConfirmSaved(wrongCode);
        var envelope = await Cipher.SealAsync(key, operation);

        await Assert.ThrowsExactlyAsync<OperationAuthenticationException>(() => Cipher.RecoverAsync(vault, wrongCode, envelope).AsTask());
        var error = await Assert.ThrowsExactlyAsync<OperationAuthenticationException>(() => Cipher.OpenAsync(wrongKey, envelope).AsTask());
        Assert.DoesNotContain("Sensitive test title", error.ToString());
        Assert.DoesNotContain(code, error.ToString());

        var mutations = new[]
        {
            envelope with { OperationId = Guid.NewGuid() },
            envelope with { DeviceId = Guid.NewGuid() },
            envelope with { KeyVersion = 2 },
            envelope with { Nonce = Flip(envelope.Nonce, 0) },
            envelope with { Ciphertext = Flip(envelope.Ciphertext, 0) },
            envelope with { Ciphertext = Flip(envelope.Ciphertext, envelope.Ciphertext.Length - 1) },
            envelope with { Nonce = [1] },
            envelope with { Ciphertext = [1] },
        };
        foreach (var changed in mutations)
        {
            await Assert.ThrowsExactlyAsync<OperationAuthenticationException>(() => Cipher.OpenAsync(key, changed).AsTask());
        }

        await Assert.ThrowsExactlyAsync<SyncProtocolException>(() => Cipher.OpenAsync(key,
            envelope with { VaultId = Guid.NewGuid() }).AsTask());
        await Assert.ThrowsExactlyAsync<SyncProtocolException>(() => Cipher.OpenAsync(key,
            envelope with { ProtocolVersion = 2 }).AsTask());
    }

    [TestMethod]
    public async Task EachSealProducesASeparateNonceAndCanBeRead()
    {
        using var setup = PendingVaultSetup.Begin(Guid.NewGuid());
        using var key = setup.ConfirmSaved(setup.GetRecoveryCode());
        var change = new SyncOperation(Guid.NewGuid(), new LogicalVersion(1, Guid.NewGuid()),
            new EntityMutation(EntityKind.List, Guid.NewGuid(), List: new ListPatch("Дом", "#17654E", "list", 0)));
        var first = await Cipher.SealAsync(key, change);
        var next = await Cipher.SealAsync(key, change with { Id = Guid.NewGuid() });

        Assert.IsFalse(first.Nonce.AsSpan().SequenceEqual(next.Nonce.AsSpan()));
        Assert.AreEqual(change, await Cipher.OpenAsync(key, first));
        Assert.AreEqual(next.OperationId, (await Cipher.OpenAsync(key, next)).Id);
    }

    private static byte[] Bytes(string hex) => Convert.FromHexString(hex);

    private static ImmutableArray<byte> Flip(ImmutableArray<byte> bytes, int index) =>
        bytes.SetItem(index, (byte)(bytes[index] ^ 0x80));

    private sealed record Vector(Guid VaultId, Guid OperationId, Guid DeviceId, string Nonce, string RecoveryCode,
        string Root, string Salt, string AssociatedData, string KeyInfo, string Plaintext, string Ciphertext);
}
