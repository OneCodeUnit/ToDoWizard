using System.Collections.Immutable;

namespace ToDoWizard.Sync;

// An immutable model. A storage adapter commits the returned state and cursor together.
public sealed record SyncReplica
{
    public Guid VaultId { get; }
    public Guid DeviceId { get; }
    public Guid? Epoch { get; private init; }
    public long Cursor { get; private init; }
    public long Counter { get; private init; }
    public VaultProjection Projection { get; private init; } = new();
    public ImmutableDictionary<Guid, SyncOperation> Pending { get; private init; } = ImmutableDictionary<Guid, SyncOperation>.Empty;

    private ImmutableDictionary<Guid, LogicalVersion> Applied { get; init; } = ImmutableDictionary<Guid, LogicalVersion>.Empty;
    private ImmutableDictionary<LogicalVersion, Guid> UsedVersions { get; init; } = ImmutableDictionary<LogicalVersion, Guid>.Empty;

    public SyncReplica(Guid vaultId, Guid deviceId)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(vaultId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfEqual(deviceId, Guid.Empty);
        VaultId = vaultId;
        DeviceId = deviceId;
    }

    public static SyncReplica Restore(Guid vaultId, Guid deviceId, Guid? epoch, long cursor,
        IEnumerable<SyncOperation> operations, IReadOnlySet<Guid> pendingIds)
    {
        var replica = new SyncReplica(vaultId, deviceId) { Epoch = epoch, Cursor = cursor };
        foreach (var operation in operations)
        {
            replica = replica.Apply(operation);
            if (pendingIds.Contains(operation.Id))
            {
                replica = replica with { Pending = replica.Pending.Add(operation.Id, operation) };
            }
        }
        return replica;
    }

    public SyncReplica Queue(Guid id, EntityMutation mutation)
    {
        if (id == Guid.Empty || Applied.ContainsKey(id))
        {
            throw new SyncProtocolException("A local change requires a new operation ID.");
        }

        if (Projection.IsDeleted(mutation.Entity, mutation.EntityId))
        {
            throw new SyncProtocolException("A locally deleted entity requires a new ID to be restored.");
        }

        var operation = new SyncOperation(id, new LogicalVersion(checked(Counter + 1), DeviceId), mutation);
        return Apply(operation) with { Pending = Pending.Add(id, operation) };
    }

    public SyncReplica Confirm(UploadReceipt receipt)
    {
        RequireJournal(receipt.VaultId, receipt.Epoch);
        if (receipt.Operations.IsDefaultOrEmpty || receipt.Operations.Length > SyncProtocol.MaxChanges ||
            receipt.Operations.Select(item => item.OperationId).Distinct().Count() != receipt.Operations.Length)
        {
            throw new SyncProtocolException("Invalid confirmation batch.");
        }

        var pending = Pending;
        foreach (var operation in receipt.Operations)
        {
            if (operation.Position <= 0 || !Applied.TryGetValue(operation.OperationId, out var version) || version.DeviceId != DeviceId)
            {
                throw new SyncProtocolException("Confirmation is not for an operation from this device.");
            }

            pending = pending.Remove(operation.OperationId);
        }

        return this with { Epoch = receipt.Epoch, Pending = pending };
    }

    public SyncReplica ApplyPage(DownloadPage page, Func<OperationEnvelope, SyncOperation> decode)
    {
        RequireJournal(page.VaultId, page.Epoch);
        if (page.Entries.IsDefault || page.Entries.Length > SyncProtocol.MaxChanges || page.After < 0 ||
            page.Head < page.After || page.Entries.Length > page.Head - page.After ||
            (page.Entries.IsEmpty && page.Head != page.After))
        {
            throw new SyncProtocolException("Invalid journal page.");
        }

        var position = page.After;
        var payloadSize = 512;
        foreach (var entry in page.Entries)
        {
            entry.Envelope.Validate(VaultId);
            payloadSize += entry.Envelope.WireSizeBound;
            if (entry.Position != ++position || payloadSize > SyncProtocol.MaxBodyBytes)
            {
                throw new SyncProtocolException("Journal page is not contiguous or exceeds its size limit.");
            }
        }

        if (page.After < Cursor && position <= Cursor)
        {
            return this;
        }
        if (page.After != Cursor)
        {
            throw new SyncProtocolException("Journal page does not begin at the committed cursor.");
        }

        var next = this;
        foreach (var entry in page.Entries)
        {
            var operation = decode(entry.Envelope);
            if (operation.Id != entry.Envelope.OperationId || operation.Version.DeviceId != entry.Envelope.DeviceId)
            {
                throw new SyncProtocolException("Operation identity does not match its envelope.");
            }

            next = next.Apply(operation);
        }

        return next with { Cursor = position, Epoch = page.Epoch };
    }

    private SyncReplica Apply(SyncOperation operation)
    {
        operation.Mutation.Validate(operation.Version);
        if (Applied.TryGetValue(operation.Id, out var previous))
        {
            return previous == operation.Version ? this : throw new SyncProtocolException("Operation ID was reused.");
        }
        if (UsedVersions.ContainsKey(operation.Version))
        {
            throw new SyncProtocolException("Device reused a logical version.");
        }

        return this with
        {
            Counter = Math.Max(Counter, operation.Version.Counter),
            Applied = Applied.Add(operation.Id, operation.Version),
            UsedVersions = UsedVersions.Add(operation.Version, operation.Id),
            Projection = Projection.Apply(operation),
        };
    }

    private void RequireJournal(Guid vaultId, Guid epoch)
    {
        if (vaultId != VaultId || epoch == Guid.Empty || Epoch is { } current && current != epoch)
        {
            throw new SyncProtocolException("Journal identity changed. Local state must be kept for recovery.");
        }
    }
}
