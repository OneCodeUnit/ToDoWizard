using Microsoft.VisualStudio.TestTools.UnitTesting;
using ToDoWizard.Sync;

namespace ToDoWizard.Cryptography.Tests;

[TestClass]
public sealed class SnapshotCipherTests
{
    [TestMethod]
    public async Task EncryptedCheckpointPreservesMergeStateAndRejectsChangedCoordinates()
    {
        var vault = Guid.NewGuid();
        var firstDevice = Guid.NewGuid();
        var secondDevice = Guid.NewGuid();
        var list = Guid.NewGuid();
        var task = Guid.NewGuid();
        var deleted = Guid.NewGuid();
        using var setup = PendingVaultSetup.Begin(vault);
        using var key = setup.ConfirmSaved(setup.GetRecoveryCode());
        var cipher = new SnapshotCipher(new NativeOperationAead());
        var originalNote = new LogicalVersion(2, firstDevice);
        SyncOperation[] operations =
        [
            new(Guid.NewGuid(), new(1, firstDevice), new(EntityKind.List, list, List: new("Личный список", "#123456", "list", 0))),
            new(Guid.NewGuid(), originalNote, new(EntityKind.Task, task, Task: new("Личная задача", new("Первая заметка", []),
                new(list, 0), new(null), false, new(null)))),
            new(Guid.NewGuid(), new(3, secondDevice), new(EntityKind.Task, task, Task: new(Note: new("Вторая заметка", [originalNote])))),
            new(Guid.NewGuid(), new(4, firstDevice), new(EntityKind.Task, task, Task: new(Note: new("Третья заметка", [originalNote])))),
            new(Guid.NewGuid(), new(5, secondDevice), new(EntityKind.Task, deleted, Delete: true)),
        ];
        var epoch = Guid.NewGuid();
        var snapshot = await cipher.TrySealAsync(key, epoch, operations.Length, firstDevice, operations);
        Assert.IsNotNull(snapshot);
        var decoded = await cipher.OpenAsync(key, snapshot);
        var restored = SyncReplica.Restore(vault, Guid.NewGuid(), epoch, snapshot.Position, decoded, new HashSet<Guid>());
        Assert.AreEqual(5L, restored.Cursor);
        Assert.AreEqual(5L, restored.Counter);
        Assert.AreEqual("Личный список", restored.Projection.FindList(list)?.Name);
        CollectionAssert.AreEqual(new[] { "Третья заметка", "Вторая заметка" },
            restored.Projection.FindTask(task)!.NoteHeads.Select(note => note.Text).ToArray());
        Assert.IsTrue(restored.Projection.IsDeleted(EntityKind.Task, deleted));
        Assert.ThrowsExactly<SyncProtocolException>(() =>
            restored.Queue(operations[0].Id, new(EntityKind.List, list, List: new(Name: "Дубликат"))));

        await Assert.ThrowsExactlyAsync<OperationAuthenticationException>(async () =>
            await cipher.OpenAsync(key, snapshot with { Position = snapshot.Position - 1 }));
        await Assert.ThrowsExactlyAsync<OperationAuthenticationException>(async () =>
            await cipher.OpenAsync(key, snapshot with { Epoch = Guid.NewGuid() }));
        await Assert.ThrowsExactlyAsync<SyncProtocolException>(async () =>
            await cipher.OpenAsync(key, snapshot with { FormatVersion = SnapshotProtocol.FormatVersion + 1 }));
        await Assert.ThrowsExactlyAsync<OperationAuthenticationException>(async () =>
            await cipher.OpenAsync(key, snapshot with
            {
                Envelope = snapshot.Envelope with { Ciphertext = snapshot.Envelope.Ciphertext.SetItem(0,
                    (byte)(snapshot.Envelope.Ciphertext[0] ^ 1)) },
            }));
        await Assert.ThrowsExactlyAsync<SyncProtocolException>(async () =>
            await cipher.TrySealAsync(key, epoch, operations.Length - 1, firstDevice, operations));
        Assert.IsNull(SnapshotPayload.Encode(operations, operations.Length, maximumBytes: 32));
    }
}
