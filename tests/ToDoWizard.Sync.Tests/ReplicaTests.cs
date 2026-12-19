using System.Collections.Immutable;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ToDoWizard.Domain;

namespace ToDoWizard.Sync.Tests;

[TestClass]
public sealed class ReplicaTests
{
    private static readonly Guid Vault = Guid.Parse("10000000-0000-4000-8000-000000000000");
    private static readonly Guid First = Guid.Parse("01000000-0000-4000-8000-000000000000");
    private static readonly Guid Second = Guid.Parse("80000000-0000-4000-8000-000000000000");
    private static readonly Guid Inbox = Guid.Parse("11000000-0000-4000-8000-000000000000");
    private static readonly Guid Item = Guid.Parse("12000000-0000-4000-8000-000000000000");

    [TestMethod]
    public void OfflineEditsMergePerFieldInEitherUploadOrder()
    {
        foreach (var firstDevice in new[] { First, Second })
        {
            var setup = new Scenario();
            setup.Seed();
            var left = setup.Left.Queue(Guid.NewGuid(), TaskChange(new TaskPatch(Title: "Новый заголовок", Important: false)));
            var right = setup.Right.Queue(Guid.NewGuid(), TaskChange(new TaskPatch(Important: true,
                Due: new DueChange(TaskDue.On(new DateOnly(2027, 1, 1))))));
            var senders = firstDevice == First ? new[] { left, right } : [right, left];
            var firstReceipt = setup.Upload(senders[0]);
            var secondReceipt = setup.Upload(senders[1]);

            var a = setup.Pull(left.Confirm(firstDevice == First ? firstReceipt : secondReceipt), setup.Journal, limit: 1);
            var b = setup.Pull(right.Confirm(firstDevice == First ? secondReceipt : firstReceipt), setup.Journal);
            var merged = a.Projection.FindTask(Item)!.Task;
            Assert.AreEqual(merged, b.Projection.FindTask(Item)!.Task);
            Assert.AreEqual("Новый заголовок", merged.Title);
            Assert.IsTrue(merged.IsImportant);
            Assert.AreEqual(new DateOnly(2027, 1, 1), merged.Due?.Date);
            Assert.AreEqual(left.Counter, right.Counter);
        }
    }

    [TestMethod]
    public void ConcurrentNotesSurviveAndExplicitResolutionConvergesEvenWhenDeliveredFirst()
    {
        var setup = new Scenario();
        setup.Seed();
        var parent = setup.Left.Projection.FindTask(Item)!.NoteHeads.Single().Version;
        var left = setup.Left.Queue(Guid.NewGuid(), TaskChange(new TaskPatch(Note: new NoteChange("Левый", [parent]))));
        var right = setup.Right.Queue(Guid.NewGuid(), TaskChange(new TaskPatch(Note: new NoteChange("Правый", [parent]))));
        var leftEdit = left.Pending.Values.Single();
        var rightEdit = right.Pending.Values.Single();
        var a = setup.Wire.Seal(leftEdit);
        var b = setup.Wire.Seal(rightEdit);
        setup.Journal.Append(First, setup.Journal.Epoch, [a]);
        setup.Journal.Append(Second, setup.Journal.Epoch, [b]);

        var merged = setup.Pull(left, setup.Journal);
        var heads = merged.Projection.FindTask(Item)!.NoteHeads;
        CollectionAssert.AreEqual(new[] { "Правый", "Левый" }, heads.Select(head => head.Text).ToArray());
        var singleEdit = merged.Queue(Guid.NewGuid(), TaskChange(new TaskPatch(Note: new NoteChange("Правый 2", [heads[0].Version]))));
        CollectionAssert.AreEqual(new[] { "Правый 2", "Левый" }, singleEdit.Projection.FindTask(Item)!.NoteHeads.Select(head => head.Text).ToArray());

        var allParents = singleEdit.Projection.FindTask(Item)!.NoteHeads.Select(head => head.Version).ToImmutableArray();
        var resolutionId = Guid.NewGuid();
        var resolved = singleEdit.Queue(resolutionId, TaskChange(new TaskPatch(Note: new NoteChange("Объединено", allParents))));
        var single = setup.Wire.Seal(singleEdit.Pending.Values.Single(operation => operation.Id != leftEdit.Id));
        var resolution = setup.Wire.Seal(resolved.Pending[resolutionId]);
        var reversed = new ModelJournal(Vault, First, Second);
        reversed.Append(First, null, [resolution, single, a]);
        reversed.Append(Second, null, [b]);
        reversed.Append(First, null, setup.SeedEnvelopes);

        var result = setup.Pull(new SyncReplica(Vault, Second), reversed);
        var finalTask = result.Projection.FindTask(Item)!;
        Assert.AreEqual("Объединено", finalTask.Task.Note);
        Assert.AreEqual(1, finalTask.NoteHeads.Length);
        Assert.AreEqual(resolved.Counter, result.Counter);
    }

    [TestMethod]
    public void TombstonesWinAgainstLateEditsAndPreserveTasksFromRemovedLists()
    {
        var setup = new Scenario();
        setup.Seed();
        var taskDeleteId = Guid.NewGuid();
        var listDeleteId = Guid.NewGuid();
        var deleting = setup.Left.Queue(taskDeleteId, new EntityMutation(EntityKind.Task, Item, Delete: true))
            .Queue(listDeleteId, new EntityMutation(EntityKind.List, Inbox, Delete: true));
        var lateEditId = Guid.NewGuid();
        var lateTaskId = Guid.NewGuid();
        var late = setup.Right.Queue(lateEditId, TaskChange(new TaskPatch(Title: "Устаревшая правка")))
            .Queue(lateTaskId, new EntityMutation(EntityKind.Task, lateTaskId, Task: FullTask("Создана офлайн")));

        foreach (var deletionFirst in new[] { true, false })
        {
            var journal = setup.ReplaySeed();
            var tail = late.Pending.Values.OrderBy(operation => operation.Version).Select(setup.Wire.Seal).ToArray();
            var deletes = deleting.Pending.Values.OrderBy(operation => operation.Version).Select(setup.Wire.Seal).ToArray();
            if (deletionFirst)
            {
                journal.Append(First, null, deletes);
                journal.Append(Second, null, tail);
            }
            else
            {
                journal.Append(Second, null, tail);
                journal.Append(First, null, deletes);
            }

            var merged = setup.Pull(new SyncReplica(Vault, First), journal);
            Assert.IsNull(merged.Projection.FindTask(Item));
            Assert.IsTrue(merged.Projection.IsDeleted(EntityKind.Task, Item));
            Assert.IsTrue(merged.Projection.IsDeleted(EntityKind.List, Inbox));
            Assert.IsTrue(merged.Projection.FindTask(lateTaskId)!.NeedsList);
            Assert.AreEqual("Создана офлайн", merged.Projection.FindTask(lateTaskId)!.Task.Title);
            Assert.ThrowsExactly<SyncProtocolException>(() => merged.Queue(Guid.NewGuid(), TaskChange(new TaskPatch(Title: "Старый ID"))));
        }
    }

    [TestMethod]
    public void LostAcknowledgementCanBeRetriedWithTheSameEnvelope()
    {
        var setup = new Scenario();
        setup.Seed();
        var id = Guid.NewGuid();
        var uploading = setup.Left.Queue(id, TaskChange(new TaskPatch(Title: "Сохранённая правка")));
        var envelope = setup.Wire.Seal(uploading.Pending[id]);
        var lost = setup.Journal.Append(First, uploading.Epoch, [envelope]);
        Assert.IsTrue(uploading.Pending.ContainsKey(id));
        Assert.IsTrue(setup.Pull(uploading, setup.Journal).Pending.ContainsKey(id));

        var retry = setup.Journal.Append(First, uploading.Epoch, [envelope, envelope]);
        Assert.AreEqual(lost.Operations.Single(), retry.Operations.Single());
        Assert.AreEqual(3L, setup.Journal.Read(First, uploading.Epoch, 0).Head);
        var confirmed = uploading.Confirm(retry).Confirm(retry);
        Assert.IsEmpty(confirmed.Pending);
        Assert.AreEqual(uploading.Cursor, confirmed.Cursor);
        Assert.AreEqual("Сохранённая правка", setup.Pull(setup.Right, setup.Journal).Projection.FindTask(Item)!.Task.Title);
    }

    [TestMethod]
    public void PageAndCursorAreCommittedTogetherAfterDecodingAllOperations()
    {
        var setup = new Scenario();
        setup.Seed();
        var previous = new SyncReplica(Vault, Second);
        var page = setup.Journal.Read(Second, null, 0);

        Assert.ThrowsExactly<InvalidOperationException>(() => previous.ApplyPage(page, envelope =>
            envelope.OperationId == page.Entries[1].Envelope.OperationId ? throw new InvalidOperationException("Simulated interruption") : setup.Wire.Decode(envelope)));
        Assert.AreEqual(0L, previous.Cursor);
        Assert.AreEqual(0L, previous.Counter);
        Assert.IsNull(previous.Projection.FindList(Inbox));

        var future = page with { Entries = page.Entries.SetItem(1, page.Entries[1] with
        {
            Envelope = page.Entries[1].Envelope with { ProtocolVersion = SyncProtocol.Version + 1 },
        }) };
        Assert.ThrowsExactly<SyncProtocolException>(() => previous.ApplyPage(future, setup.Wire.Decode));
        Assert.IsNull(previous.Epoch);
        var committed = previous.ApplyPage(page, setup.Wire.Decode);
        Assert.AreSame(committed, committed.ApplyPage(page, setup.Wire.Decode));
        Assert.AreEqual(2L, committed.Cursor);
        Assert.IsNotNull(committed.Projection.FindTask(Item));
    }

    [TestMethod]
    public void WrongCursorAndGapsDoNotApplyAnyPageEntries()
    {
        var setup = new Scenario();
        setup.Seed();
        var previous = new SyncReplica(Vault, Second);
        var page = setup.Journal.Read(Second, null, 0);

        var wrongCursor = setup.Journal.Read(Second, page.Epoch, 1);
        Assert.ThrowsExactly<SyncProtocolException>(() => previous.ApplyPage(wrongCursor, setup.Wire.Decode));

        var gap = page with { Head = 3, Entries = page.Entries.SetItem(1, page.Entries[1] with { Position = 3 }) };
        Assert.ThrowsExactly<SyncProtocolException>(() => previous.ApplyPage(gap, setup.Wire.Decode));
        Assert.AreEqual(0L, previous.Cursor);
        Assert.IsNull(previous.Projection.FindList(Inbox));
        Assert.ThrowsExactly<SyncProtocolException>(() => previous.ApplyPage(page with { Entries = [null!] }, setup.Wire.Decode));
        Assert.ThrowsExactly<SyncProtocolException>(() => previous.ApplyPage(page with { Entries = [new(1, null!)] }, setup.Wire.Decode));
    }

    [TestMethod]
    public void MalformedConfirmationDoesNotRemoveAnyOfThePendingBatch()
    {
        var setup = new Scenario();
        setup.Seed();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var uploading = setup.Left.Queue(first, TaskChange(new TaskPatch(Title: "Новая задача")))
            .Queue(second, TaskChange(new TaskPatch(Important: true)));
        var receipt = setup.Journal.Append(First, uploading.Epoch, [setup.Wire.Seal(uploading.Pending[first])]);
        var invalid = receipt with { Operations = receipt.Operations.Add(new ConfirmedOperation(Guid.NewGuid(), 4)) };

        Assert.ThrowsExactly<SyncProtocolException>(() => uploading.Confirm(invalid));
        Assert.ThrowsExactly<SyncProtocolException>(() => uploading.Confirm(receipt with { Operations = [null!] }));
        var duplicatePosition = receipt with { Operations = [receipt.Operations[0], new(second, receipt.Operations[0].Position)] };
        Assert.ThrowsExactly<SyncProtocolException>(() => uploading.Confirm(duplicatePosition));
        Assert.AreEqual(2, uploading.Pending.Count);
        CollectionAssert.AreEqual(new[] { second }, uploading.Confirm(receipt).Pending.Keys.ToArray());
    }

    [TestMethod]
    public void RevocationAndJournalReplacementDoNotDiscardPendingWork()
    {
        var setup = new Scenario();
        setup.Seed();
        var id = Guid.NewGuid();
        var absent = setup.Right.Queue(id, TaskChange(new TaskPatch(Title: "Локальная правка")));
        var envelope = setup.Wire.Seal(absent.Pending[id]);
        setup.Journal.Revoke(Second);
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => setup.Journal.Append(Second, absent.Epoch, [envelope]));
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => setup.Journal.Read(Second, absent.Epoch, absent.Cursor));

        var replacement = new ModelJournal(Vault, First, Second);
        var serverPage = replacement.Read(Second, null, 0);
        Assert.ThrowsExactly<SyncProtocolException>(() => replacement.Append(Second, absent.Epoch, [envelope]));
        Assert.ThrowsExactly<SyncProtocolException>(() => absent.ApplyPage(serverPage, setup.Wire.Decode));
        Assert.ThrowsExactly<SyncProtocolException>(() => absent.Confirm(replacement.Append(Second, null, [envelope])));
        Assert.IsTrue(absent.Pending.ContainsKey(id));
        Assert.AreEqual("Локальная правка", absent.Projection.FindTask(Item)!.Task.Title);
    }

    private static EntityMutation TaskChange(TaskPatch patch) => new(EntityKind.Task, Item, Task: patch);

    private static TaskPatch FullTask(string title) => new(Title: title, Note: new NoteChange("Исходная", []),
        Placement: new TaskPlacement(Inbox, 0), Due: new DueChange(null), Important: false, Completion: new CompletionChange(null));

    private sealed class Scenario
    {
        public ModelWire Wire { get; } = new(Vault);
        public ModelJournal Journal { get; } = new(Vault, First, Second);
        public SyncReplica Left { get; private set; } = new(Vault, First);
        public SyncReplica Right { get; private set; } = new(Vault, Second);
        public OperationEnvelope[] SeedEnvelopes { get; private set; } = [];

        public void Seed()
        {
            var list = new EntityMutation(EntityKind.List, Inbox, List: new ListPatch("Дом", "#17654E", "list", 0));
            var task = TaskChange(FullTask("Начало"));
            Left = Left.Queue(Guid.NewGuid(), list).Queue(Guid.NewGuid(), task);
            SeedEnvelopes = Left.Pending.Values.OrderBy(change => change.Version).Select(Wire.Seal).ToArray();
            Left = Pull(Left.Confirm(Journal.Append(First, null, SeedEnvelopes)), Journal);
            Right = Pull(Right, Journal);
        }

        public ModelJournal ReplaySeed()
        {
            var journal = new ModelJournal(Vault, First, Second);
            journal.Append(First, null, SeedEnvelopes);
            return journal;
        }

        public UploadReceipt Upload(SyncReplica replica) => Journal.Append(replica.DeviceId, replica.Epoch,
            replica.Pending.Values.Select(Wire.Seal).ToArray());

        public SyncReplica Pull(SyncReplica replica, ModelJournal journal, int limit = SyncProtocol.MaxChanges)
        {
            DownloadPage page;
            do
            {
                page = journal.Read(replica.DeviceId, replica.Epoch, replica.Cursor, limit);
                replica = replica.ApplyPage(page, Wire.Decode);
            }
            while (replica.Cursor < page.Head);

            return replica;
        }
    }
}
