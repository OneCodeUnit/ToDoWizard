using System.Text.Json;
using ToDoWizard.Cryptography;
using ToDoWizard.Sync;

namespace ToDoWizard.Infrastructure.Browser;

public sealed class BrowserSyncExchange(BrowserTaskStore store, BrowserSyncApi api, OperationCipher cipher)
{
    private (Guid VaultId, BrowserJournal Journal)? acknowledged;

    public async Task<bool> StepAsync(BrowserProfile profile, VaultKey key, CancellationToken token)
    {
        var snapshot = await store.ReadSyncAsync(profile.Token);
        var vaultId = profile.VaultId!.Value;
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
            await store.CommitSyncAsync(profile.Token, snapshot.Stamp, new(Journal(replica), [], [], [.. expected], [], []));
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
        var journal = Journal(next);
        if (journal != snapshot.Journal)
        {
            var known = snapshot.Operations.Select(operation => operation.Id).ToHashSet();
            var operations = decoded.Values.Where(operation => !known.Contains(operation.Id)).ToArray();
            var tasks = ChangedEntities(replica, next, operations, EntityKind.Task)
                .Select(id => TaskRow(next.Projection, id)).ToArray();
            var lists = ChangedEntities(replica, next, operations, EntityKind.List)
                .Select(id => new BrowserProjectionRow<Domain.TaskList>(id, next.Projection.FindList(id))).ToArray();
            await store.CommitSyncAsync(profile.Token, snapshot.Stamp, new(journal, operations, [], [], tasks, lists));
        }
        if (journal.Cursor < page.Head) return true;

        if (journal.Cursor > 0 && acknowledged != (vaultId, journal))
        {
            await api.AcknowledgeAsync(vaultId, journal, token);
            acknowledged = (vaultId, journal);
        }
        return false;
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

    private static BrowserJournal Journal(SyncReplica replica) => new(replica.Epoch, replica.Cursor);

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
