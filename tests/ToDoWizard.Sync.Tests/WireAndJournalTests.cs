using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ToDoWizard.Sync.Tests;

[TestClass]
public sealed class WireAndJournalTests
{
    private static readonly Guid Vault = Guid.NewGuid();
    private static readonly Guid Device = Guid.NewGuid();

    [TestMethod]
    public void PayloadRoundTripsExactCountersAndExplicitClears()
    {
        const long counter = 9_007_199_254_740_993;
        var version = new LogicalVersion(counter, Device);
        var envelope = Envelope();
        var operation = new SyncOperation(envelope.OperationId, version, new EntityMutation(EntityKind.Task, Guid.NewGuid(),
            Task: new TaskPatch(Due: new DueChange(null), Completion: new CompletionChange(null))));
        var encoded = OperationPayload.Encode(operation);
        using var document = JsonDocument.Parse(encoded);
        var task = document.RootElement.GetProperty("mutation").GetProperty("task");
        Assert.AreEqual("9007199254740993", document.RootElement.GetProperty("counter").GetString());
        Assert.AreEqual(JsonValueKind.Null, task.GetProperty("due").GetProperty("value").ValueKind);
        Assert.IsFalse(task.TryGetProperty("title", out _));
        Assert.AreEqual(operation, OperationPayload.Decode(envelope, encoded));
    }

    [TestMethod]
    public void UnknownFieldsDuplicateKeysAndNumericCountersAreRejected()
    {
        var envelope = Envelope();
        var id = Guid.NewGuid();
        foreach (var body in new[]
        {
            """{"counter":"1","mutation":{"entity":"task","entityId":"ENTITY_ID","task":{"futureField":true}}}""",
            """{"counter":"1","counter":"2","mutation":{"entity":"task","entityId":"ENTITY_ID","delete":true}}""",
            """{"counter":1,"mutation":{"entity":"task","entityId":"ENTITY_ID","delete":true}}""",
            """{"counter":"01","mutation":{"entity":"task","entityId":"ENTITY_ID","delete":true}}""",
            """{"counter":"1","mutation":{"entity":"task","entityId":"ENTITY_ID","task":{"due":{}}}}""",
        })
        {
            var input = Encoding.UTF8.GetBytes(body.Replace("ENTITY_ID", id.ToString("D"), StringComparison.Ordinal));
            Assert.ThrowsExactly<SyncProtocolException>(() => OperationPayload.Decode(envelope, input));
        }
    }

    [TestMethod]
    public void CommitOrderAndRollbackLeaveAContiguousJournal()
    {
        var journal = new ModelJournal(Vault, Device);
        Assert.ThrowsExactly<InvalidOperationException>(() => journal.Append(Device, null, [Envelope()],
            beforeCommit: () => throw new InvalidOperationException("Simulated rollback")));
        Assert.AreEqual(0L, journal.Read(Device, null, 0).Head);

        var positions = Enumerable.Range(0, 32).AsParallel().Select(_ =>
            journal.Append(Device, journal.Epoch, [Envelope()]).Operations.Single().Position).Order().ToArray();
        CollectionAssert.AreEqual(Enumerable.Range(1, 32).Select(value => (long)value).ToArray(), positions);
        var first = journal.Read(Device, null, 0, 17);
        var rest = journal.Read(Device, first.Epoch, first.Entries[^1].Position);
        CollectionAssert.AreEqual(positions, first.Entries.Concat(rest.Entries).Select(entry => entry.Position).ToArray());
    }

    [TestMethod]
    public void ChangedEnvelopeCannotReuseOperationIdAndRejectsTheWholeBatch()
    {
        var journal = new ModelJournal(Vault, Device);
        var envelope = Envelope();
        journal.Append(Device, null, [envelope]);
        var changed = envelope with { Ciphertext = [9] };
        Assert.ThrowsExactly<SyncProtocolException>(() => journal.Append(Device, journal.Epoch, [Envelope(), changed]));
        Assert.AreEqual(1L, journal.Read(Device, null, 0).Head);
        Assert.AreEqual(2L, journal.Append(Device, journal.Epoch, [Envelope()]).Operations.Single().Position);
    }

    [TestMethod]
    public void UploadAndDownloadHonorCountAndByteLimits()
    {
        var journal = new ModelJournal(Vault, Device);
        var large = new byte[SyncProtocol.MaxCiphertextBytes].ToImmutableArray();
        var batch = Enumerable.Range(0, 8).Select(_ => Envelope() with { Ciphertext = large }).ToArray();
        Assert.ThrowsExactly<SyncProtocolException>(() => journal.Append(Device, null, batch));
        Assert.ThrowsExactly<SyncProtocolException>(() => journal.Append(Device, null,
            Enumerable.Range(0, SyncProtocol.MaxChanges + 1).Select(_ => Envelope()).ToArray()));
        Assert.ThrowsExactly<SyncProtocolException>(() => journal.Append(Device, null,
            [Envelope() with { Ciphertext = new byte[SyncProtocol.MaxCiphertextBytes + 1].ToImmutableArray() }]));
        Assert.AreEqual(0L, journal.Read(Device, null, 0).Head);
        journal.Append(Device, null, batch[..4]);
        journal.Append(Device, journal.Epoch, batch[4..]);
        var first = journal.Read(Device, null, 0);
        var rest = journal.Read(Device, first.Epoch, first.Entries[^1].Position);
        Assert.IsLessThan(8, first.Entries.Length);
        Assert.AreEqual(8, first.Entries.Length + rest.Entries.Length);
    }

    [TestMethod]
    public void RetryDelayHasJitterAndAStableCeiling()
    {
        var random = new Random(17);
        var initial = Enumerable.Range(0, 16).Select(_ => SyncProtocol.RetryDelay(0, random)).ToArray();
        Assert.IsTrue(initial.All(delay => delay is { TotalMilliseconds: >= 0 and <= 500 }));
        Assert.IsGreaterThan(1, initial.Distinct().Count());
        Assert.IsLessThanOrEqualTo(TimeSpan.FromSeconds(30), SyncProtocol.RetryDelay(int.MaxValue, random));
    }

    private static OperationEnvelope Envelope() => new(SyncProtocol.Version, Vault, Guid.NewGuid(), Device, 1, [1], [2]);
}
