using Microsoft.VisualStudio.TestTools.UnitTesting;
using ToDoWizard.Domain;

namespace ToDoWizard.Sync.Tests;

[TestClass]
public sealed class RecurringReplicaTests
{
    [TestMethod]
    public void LateDuplicateOccurrencePreservesItsEditsCompletionAndTombstone()
    {
        var vault = Guid.NewGuid();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var list = TaskList.Create("Список", "#123456", "list", 0);
        var source = TaskItem.Create(list.Id, "Запланировано", 0, "Заметка серии", TaskDue.On(new(2028, 1, 31)));
        source = source.SetRecurrence(TaskRecurrence.Configure(source, RecurrenceFrequency.Monthly,
            1, RecurrenceDays.None, null, keepSchedule: false));

        var left = source.CompleteOccurrence(TimeProvider.System);
        var right = source.Edit("Другая заготовка", "Другая заметка", source.Due, true);
        right = right.SetRecurrence(TaskRecurrence.Configure(right, RecurrenceFrequency.Monthly,
            1, RecurrenceDays.None, null, keepSchedule: true));
        var duplicate = right.CompleteOccurrence(TimeProvider.System);
        var occurrence = left.Next!;
        Assert.AreEqual(occurrence.Id, duplicate.Next!.Id);

        var completed = occurrence.Edit("Разовое изменение", "Моя заметка", TaskDue.On(new(2028, 3, 1)), false)
            .CompleteOccurrence(TimeProvider.System).Completed;
        var seed = Mutation(occurrence, null, 4, first);
        var laterSeed = Mutation(duplicate.Next, null, 100, second);
        var edit = new SyncOperation(Guid.NewGuid(), new(5, first), LocalOperation.Task(occurrence.Id, occurrence, completed,
            new SyncedTask(occurrence, false, [new NoteVersion(seed.Version, occurrence.Note)]))!);
        var reopen = Mutation(completed.Reopen(), completed, 6, first);
        var delete = new SyncOperation(Guid.NewGuid(), new(7, first), LocalOperation.Task(occurrence.Id, completed, null, null)!);

        foreach (var order in new[] { new[] { seed, edit, laterSeed }, [laterSeed, edit, seed], [edit, laterSeed, seed] })
        {
            var replica = Restore(vault, first, order);
            var task = replica.Projection.FindTask(occurrence.Id)!;
            Assert.AreEqual("Разовое изменение", task.Task.Title);
            Assert.AreEqual("Моя заметка", task.Task.Note);
            Assert.IsTrue(task.Task.IsCompleted);
            Assert.IsTrue(task.Task.HasAdvanced);
            Assert.AreEqual(new DateOnly(2028, 3, 1), task.Task.Due?.Date);
            Assert.AreEqual(1, task.NoteHeads.Length);
            var reopened = Restore(vault, first, [.. order, reopen]).Projection.FindTask(occurrence.Id)!.Task;
            Assert.IsFalse(reopened.IsCompleted);
            Assert.IsNull(reopened.CompleteOccurrence(TimeProvider.System).Next);
            Assert.IsTrue(Restore(vault, first, [delete, .. order]).Projection.IsDeleted(EntityKind.Task, occurrence.Id));
        }

        Assert.ThrowsExactly<SyncProtocolException>(() => OperationPayload.Encode(laterSeed with
        {
            Mutation = laterSeed.Mutation with { EntityId = Guid.NewGuid() },
        }));
    }

    private static SyncReplica Restore(Guid vault, Guid device, SyncOperation[] operations) =>
        SyncReplica.Restore(vault, device, null, 0, operations, new HashSet<Guid>());

    private static SyncOperation Mutation(TaskItem after, TaskItem? before, long counter, Guid device) =>
        new(Guid.NewGuid(), new(counter, device), LocalOperation.Task(after.Id, before, after, null)!);
}
