using System.Collections.Immutable;

namespace ToDoWizard.Sync.Tests;

// Only test code can resolve these opaque tokens to plaintext. The journal cannot read them.
internal sealed class ModelWire(Guid vaultId)
{
    private readonly Dictionary<Guid, byte[]> plaintext = [];

    public OperationEnvelope Seal(SyncOperation operation)
    {
        var token = Guid.NewGuid();
        plaintext.Add(token, OperationPayload.Encode(operation));
        return new OperationEnvelope(SyncProtocol.Version, vaultId, operation.Id, operation.Version.DeviceId,
            1, Guid.NewGuid().ToByteArray().ToImmutableArray(), token.ToByteArray().ToImmutableArray());
    }

    public SyncOperation Decode(OperationEnvelope envelope) =>
        OperationPayload.Decode(envelope, plaintext[new Guid(envelope.Ciphertext.AsSpan())]);
}

internal sealed class ModelJournal(Guid vaultId, params Guid[] permittedDevices)
{
    private readonly object gate = new();
    private readonly HashSet<Guid> permitted = [.. permittedDevices];
    private readonly List<JournalEntry> entries = [];
    private readonly Dictionary<Guid, JournalEntry> byId = [];

    public Guid Epoch { get; } = Guid.NewGuid();

    public UploadReceipt Append(Guid sender, Guid? epoch, OperationEnvelope[] batch, Action? beforeCommit = null)
    {
        lock (gate)
        {
            Authorize(sender, epoch);
            if (batch.Length is < 1 or > SyncProtocol.MaxChanges)
            {
                throw new SyncProtocolException("Batch count exceeds the limit.");
            }

            var staged = new Dictionary<Guid, JournalEntry>();
            var acks = ImmutableArray.CreateBuilder<ConfirmedOperation>();
            var size = 512;
            foreach (var envelope in batch)
            {
                envelope.Validate(vaultId);
                size += envelope.WireSizeBound;
                if (size > SyncProtocol.MaxBodyBytes || envelope.DeviceId != sender)
                {
                    throw new SyncProtocolException("Invalid sender or oversized upload.");
                }

                var previous = byId.GetValueOrDefault(envelope.OperationId) ?? staged.GetValueOrDefault(envelope.OperationId);
                if (previous is not null)
                {
                    if (!SameEnvelope(previous.Envelope, envelope))
                    {
                        throw new SyncProtocolException("Operation ID was reused with different bytes.");
                    }
                    continue;
                }

                staged.Add(envelope.OperationId, new JournalEntry(entries.Count + 1L + staged.Count, envelope));
            }

            beforeCommit?.Invoke();
            foreach (var entry in staged.Values.OrderBy(entry => entry.Position))
            {
                entries.Add(entry);
                byId.Add(entry.Envelope.OperationId, entry);
            }

            foreach (var id in batch.Select(envelope => envelope.OperationId).Distinct())
            {
                acks.Add(new ConfirmedOperation(id, byId[id].Position));
            }

            return new UploadReceipt(vaultId, Epoch, acks.ToImmutable());
        }
    }

    public DownloadPage Read(Guid reader, Guid? epoch, long after, int limit = SyncProtocol.MaxChanges)
    {
        lock (gate)
        {
            Authorize(reader, epoch);
            if (after < 0 || after > entries.Count || limit is < 1 or > SyncProtocol.MaxChanges || epoch is null && after != 0)
            {
                throw new SyncProtocolException("Invalid cursor or page size.");
            }

            var page = ImmutableArray.CreateBuilder<JournalEntry>();
            var size = 512;
            foreach (var entry in entries.Skip((int)after).Take(limit))
            {
                size += entry.Envelope.WireSizeBound;
                if (size > SyncProtocol.MaxBodyBytes)
                {
                    break;
                }
                page.Add(entry);
            }

            return new DownloadPage(vaultId, Epoch, after, entries.Count, page.ToImmutable());
        }
    }

    public void Revoke(Guid device)
    {
        lock (gate)
        {
            permitted.Remove(device);
        }
    }

    private void Authorize(Guid device, Guid? epoch)
    {
        if (!permitted.Contains(device))
        {
            throw new UnauthorizedAccessException();
        }
        if (epoch is { } expected && expected != Epoch)
        {
            throw new SyncProtocolException("Journal was replaced. Recovery is required.");
        }
    }

    private static bool SameEnvelope(OperationEnvelope left, OperationEnvelope right) =>
        left.ProtocolVersion == right.ProtocolVersion && left.VaultId == right.VaultId &&
        left.OperationId == right.OperationId && left.DeviceId == right.DeviceId && left.KeyVersion == right.KeyVersion &&
        left.Nonce.AsSpan().SequenceEqual(right.Nonce.AsSpan()) && left.Ciphertext.AsSpan().SequenceEqual(right.Ciphertext.AsSpan());
}
