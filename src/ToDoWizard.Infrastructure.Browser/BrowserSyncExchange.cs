using System.Security.Cryptography;
using System.Text.Json;
using ToDoWizard.Cryptography;
using ToDoWizard.Sync;

namespace ToDoWizard.Infrastructure.Browser;

public sealed class BrowserSyncExchange(BrowserTaskStore store, BrowserSyncApi api, OperationCipher cipher,
    SnapshotCipher snapshotCipher)
{
    private const int SnapshotInterval = 100;
    private (Guid VaultId, Guid Epoch, long Position)? acknowledged;

    public async Task<bool> StepAsync(BrowserProfile profile, VaultKey key, CancellationToken token)
    {
        var snapshot = await store.ReadSyncAsync(profile.Token);
        var vaultId = profile.VaultId!.Value;
        if (snapshot.Journal.Cursor == 0 && snapshot.Operations.Length == 0 && snapshot.Pending.Length == 0 &&
            await TryRestoreSnapshotAsync(profile, key, snapshot, token))
        {
            return true;
        }
        var replica = SyncReplica.Restore(vaultId, profile.DeviceId!.Value, snapshot.Journal.Epoch, snapshot.Journal.Cursor,
            snapshot.Operations, snapshot.Pending.Where(item => item.Envelope is not null).Select(item => item.Id).ToHashSet());
        var raw = snapshot.Pending.Where(item => item.Envelope is null).Take(SyncProtocol.MaxChanges).ToArray();
        if (raw.Length != 0)
        {
            await PrepareAsync(profile.Token, key, snapshot, replica, raw, token);
            return true;
        }

        var batch = SelectBatch(snapshot.Pending);
        if (batch.Length != 0)
        {
            var receipt = await api.UploadAsync(vaultId, replica.Epoch, batch, false, token);
            var expected = batch.Select(envelope => envelope.OperationId).ToHashSet();
            if (receipt.Operations.IsDefault || receipt.Operations.Length != expected.Count ||
                !expected.SetEquals(receipt.Operations.Select(operation => operation.OperationId)))
            {
                throw new SyncProtocolException("The acknowledgement does not match the submitted batch.");
            }
            replica = replica.Confirm(receipt);
            await store.CommitSyncAsync(profile.Token, snapshot.Stamp, new(Journal(replica, snapshot.Journal), [], [], [.. expected], [], []));
            return true;
        }

        var page = await api.ReadPageAsync(vaultId, snapshot.Journal, SyncProtocol.MaxChanges, token);
        if (page.Entries.IsDefault || page.Entries.Length > SyncProtocol.MaxChanges)
        {
            throw new SyncProtocolException("Invalid journal page.");
        }
        var decoded = new Dictionary<Guid, SyncOperation>();
        foreach (var entry in page.Entries)
        {
            token.ThrowIfCancellationRequested();
            var operation = await cipher.OpenAsync(key, entry.Envelope);
            if (!decoded.TryAdd(operation.Id, operation))
            {
                throw new SyncProtocolException("An operation occurs twice on one journal page.");
            }
        }
        var next = replica.ApplyPage(page, envelope => decoded[envelope.OperationId]);
        var journal = Journal(next, snapshot.Journal);
        if (journal != snapshot.Journal)
        {
            var known = snapshot.Operations.Select(operation => operation.Id).ToHashSet();
            var operations = decoded.Values.Where(operation => !known.Contains(operation.Id)).ToArray();
            var tasks = ChangedEntities(replica, next, operations, EntityKind.Task)
                .Select(id => TaskRow(next.Projection, id)).ToArray();
            var lists = ChangedEntities(replica, next, operations, EntityKind.List)
                .Select(id => new BrowserProjectionRow<Domain.TaskList>(id, next.Projection.FindList(id))).ToArray();
            await store.CommitSyncAsync(profile.Token, snapshot.Stamp, new(journal, operations, [], [], tasks, lists));
            return true;
        }
        if (journal.Cursor > 0)
        {
            await AcknowledgeAsync(vaultId, journal, token);
            if (journal.SnapshotPosition == 0 || journal.Cursor - journal.SnapshotPosition >= SnapshotInterval)
            {
                await PublishSnapshotAsync(profile, key, snapshot, token);
            }
        }
        return false;
    }

    public async Task<bool> PublishSnapshotAsync(BrowserProfile profile, VaultKey key, CancellationToken token)
    {
        var snapshot = await store.ReadSyncAsync(profile.Token);
        if (snapshot.Journal.Cursor == 0 || snapshot.Pending.Length != 0 ||
            snapshot.Operations.LongLength != snapshot.Journal.Cursor)
        {
            throw new SyncProtocolException("A snapshot requires a fully applied journal prefix.");
        }
        return await PublishSnapshotAsync(profile, key, snapshot, token);
    }

    public async Task RebindAfterRestoreAsync(BrowserProfile profile, VaultKey key, CancellationToken token)
    {
        var snapshot = await store.ReadSyncAsync(profile.Token);
        var pendingIds = snapshot.Pending.Select(item => item.Id).ToHashSet();
        var required = snapshot.Operations.Where(item => !pendingIds.Contains(item.Id)).ToDictionary(item => item.Id);
        var old = snapshot.Journal;
        if (old.Epoch is null || required.Count != old.Cursor)
        {
            throw new RestoredJournalMismatchException();
        }

        var vaultId = profile.VaultId!.Value;
        var replica = new SyncReplica(vaultId, profile.DeviceId!.Value);
        do
        {
            var limit = (int)Math.Clamp(old.Cursor - replica.Cursor, 1, SyncProtocol.MaxChanges);
            var page = await api.ReadPageAsync(vaultId, Journal(replica, old with { SnapshotPosition = 0 }), limit, token);
            if (page.Epoch == old.Epoch || page.Head < old.Cursor || page.Entries.IsDefault ||
                page.Entries.Length > limit)
            {
                throw new RestoredJournalMismatchException();
            }
            var decoded = new Dictionary<Guid, SyncOperation>();
            foreach (var entry in page.Entries)
            {
                var operation = await cipher.OpenAsync(key, entry.Envelope);
                if (entry.Position <= old.Cursor &&
                    (!required.Remove(operation.Id, out var previous) || !SameOperation(previous, operation)))
                {
                    throw new RestoredJournalMismatchException();
                }
                if (!decoded.TryAdd(operation.Id, operation))
                {
                    throw new SyncProtocolException("An operation occurs twice on one journal page.");
                }
            }
            replica = replica.ApplyPage(page, envelope => decoded[envelope.OperationId]);
        } while (replica.Cursor < old.Cursor);

        if (required.Count != 0) throw new RestoredJournalMismatchException();
        var rebound = new BrowserJournal(replica.Epoch, old.Cursor);
        await store.CommitSyncAsync(profile.Token, snapshot.Stamp, new(rebound, [], [], [], [], []));
    }

    private async Task<bool> TryRestoreSnapshotAsync(BrowserProfile profile, VaultKey key, BrowserSyncSnapshot local,
        CancellationToken token)
    {
        var vaultId = profile.VaultId!.Value;
        JournalSnapshot? saved;
        try { saved = await api.ReadSnapshotAsync(vaultId, token); }
        catch (JsonException) { return false; }
        if (saved is null || local.Journal.Epoch is { } epoch && saved.Epoch != epoch) return false;

        SyncOperation[] operations;
        SyncReplica restored;
        try
        {
            operations = (await snapshotCipher.OpenAsync(key, saved)).ToArray();
            restored = SyncReplica.Restore(vaultId, profile.DeviceId!.Value, saved.Epoch, saved.Position, operations,
                new HashSet<Guid>());
        }
        catch (Exception exception) when (exception is SyncProtocolException or OperationAuthenticationException)
        {
            // The complete journal remains available if a snapshot cannot be authenticated or read.
            return false;
        }
        var journal = new BrowserJournal(saved.Epoch, saved.Position, saved.Position);
        try
        {
            var head = await api.ReadPageAsync(vaultId, journal, 1, token);
            if (head.VaultId != vaultId || head.Epoch != journal.Epoch || head.After != journal.Cursor ||
                head.Head < journal.Cursor)
            {
                return false;
            }
        }
        catch (BrowserSyncApiException exception) when (exception.Code is "invalid_request" or "journal_changed")
        {
            return false;
        }
        var tasks = operations.Where(operation => operation.Mutation.Entity == EntityKind.Task)
            .Select(operation => operation.Mutation.EntityId).Distinct().Select(id => TaskRow(restored.Projection, id)).ToArray();
        var lists = operations.Where(operation => operation.Mutation.Entity == EntityKind.List)
            .Select(operation => operation.Mutation.EntityId).Distinct()
            .Select(id => new BrowserProjectionRow<Domain.TaskList>(id, restored.Projection.FindList(id))).ToArray();
        await store.CommitSyncAsync(profile.Token, local.Stamp, new(journal, operations, [], [], tasks, lists));
        return true;
    }

    private async Task<bool> PublishSnapshotAsync(BrowserProfile profile, VaultKey key, BrowserSyncSnapshot snapshot,
        CancellationToken token)
    {
        var journal = snapshot.Journal;
        var saved = await snapshotCipher.TrySealAsync(key, journal.Epoch!.Value, journal.Cursor, profile.DeviceId!.Value,
            snapshot.Operations);
        if (saved is not null)
        {
            await AcknowledgeAsync(key.VaultId, journal, token);
            await api.PublishSnapshotAsync(saved, token);
        }
        await store.CommitSyncAsync(profile.Token, snapshot.Stamp,
            new(journal with { SnapshotPosition = journal.Cursor }, [], [], [], [], []));
        return saved is not null;
    }

    private async Task AcknowledgeAsync(Guid vaultId, BrowserJournal journal, CancellationToken token)
    {
        var receipt = (vaultId, journal.Epoch!.Value, journal.Cursor);
        if (acknowledged == receipt) return;
        await api.AcknowledgeAsync(vaultId, journal, token);
        acknowledged = receipt;
    }

    private static bool SameOperation(SyncOperation left, SyncOperation right)
    {
        if (left.Version != right.Version) return false;
        var first = OperationPayload.Encode(left);
        var second = OperationPayload.Encode(right);
        try { return first.AsSpan().SequenceEqual(second); }
        finally
        {
            CryptographicOperations.ZeroMemory(first);
            CryptographicOperations.ZeroMemory(second);
        }
    }

    private async Task PrepareAsync(long profileToken, VaultKey key, BrowserSyncSnapshot snapshot, SyncReplica replica,
        BrowserOutboxEntry[] raw, CancellationToken token)
    {
        var prepared = new List<BrowserPreparedOperation>(raw.Length);
        var operations = new List<SyncOperation>(raw.Length);
        foreach (var item in raw)
        {
            token.ThrowIfCancellationRequested();
            var mutation = item.Store switch
            {
                "lists" => LocalOperation.List(item.EntityId, item.Before?.Deserialize(BrowserSyncJson.Default.TaskList),
                    item.After?.Deserialize(BrowserSyncJson.Default.TaskList)),
                "tasks" => LocalOperation.Task(item.EntityId, item.Before?.Deserialize(BrowserSyncJson.Default.TaskItem),
                    item.After?.Deserialize(BrowserSyncJson.Default.TaskItem), replica.Projection.FindTask(item.EntityId)),
                _ => throw new SyncProtocolException("Unknown local operation."),
            };
            OperationEnvelope? envelope = null;
            if (mutation is not null)
            {
                replica = replica.Queue(item.Id, mutation);
                var operation = replica.Pending[item.Id];
                envelope = await cipher.SealAsync(key, operation);
                operations.Add(operation);
            }
            prepared.Add(new(item.Id, item.Revision, envelope));
        }
        await store.CommitSyncAsync(profileToken, snapshot.Stamp,
            new(snapshot.Journal, [.. operations], [.. prepared], [], [], []));
    }

    private static BrowserJournal Journal(SyncReplica replica, BrowserJournal previous) =>
        previous with { Epoch = replica.Epoch, Cursor = replica.Cursor };

    private static OperationEnvelope[] SelectBatch(IEnumerable<BrowserOutboxEntry> pending)
    {
        var batch = new List<OperationEnvelope>();
        var size = 512;
        foreach (var item in pending)
        {
            var envelope = item.Envelope!;
            size += envelope.WireSizeBound;
            if (size > SyncProtocol.MaxBodyBytes || batch.Count == SyncProtocol.MaxChanges) break;
            batch.Add(envelope);
        }
        return [.. batch];
    }

    private static IEnumerable<Guid> ChangedEntities(SyncReplica before, SyncReplica after, SyncOperation[] operations, EntityKind kind)
    {
        foreach (var id in operations.Where(operation => operation.Mutation.Entity == kind)
                     .Select(operation => operation.Mutation.EntityId).Distinct())
        {
            if (kind == EntityKind.List)
            {
                if (before.Projection.FindList(id) != after.Projection.FindList(id)) yield return id;
                continue;
            }
            var previous = before.Projection.FindTask(id);
            var next = after.Projection.FindTask(id);
            if (previous?.Task != next?.Task ||
                previous is not null && next is not null && !previous.NoteHeads.SequenceEqual(next.NoteHeads))
            {
                yield return id;
            }
        }
    }

    private static BrowserProjectionRow<Domain.TaskItem> TaskRow(VaultProjection projection, Guid id)
    {
        var entry = projection.FindTask(id);
        return new(id, entry?.Task, entry?.NoteHeads.Skip(1).Select(note => note.Text).ToArray());
    }
}

public sealed class RestoredJournalMismatchException() : Exception("The restored journal does not contain all locally confirmed operations.");
