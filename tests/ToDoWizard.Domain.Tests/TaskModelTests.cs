using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ToDoWizard.Domain.Tests;

[TestClass]
public sealed class TaskModelTests
{
    [TestMethod]
    [DataRow("")]
    [DataRow(" \t\n ")]
    public void BlankNamesAreRejected(string name)
    {
        Assert.ThrowsExactly<ArgumentException>(() => TaskList.Create(name, "#667788", "list", 0));
        Assert.ThrowsExactly<ArgumentException>(() => TaskItem.Create(Guid.NewGuid(), name, 0));
    }

    [TestMethod]
    public void NamesAreTrimmedAndNotesPreserveWhitespace()
    {
        var list = TaskList.Create(" Дом ", "#aabbcc", "list", 0);
        var task = TaskItem.Create(list.Id, " Книги ", 0, " Строка\n");

        Assert.AreEqual("Дом", list.Name);
        Assert.AreEqual("#AABBCC", list.Color);
        Assert.AreEqual("Книги", task.Title);
        Assert.AreEqual(" Строка\n", task.Note);
        Assert.ThrowsExactly<ArgumentException>(() => task.Edit("Книги", new string('a', 10001), null, false));
    }

    [TestMethod]
    public void CompletionKeepsFirstTimestampUntilReopened()
    {
        var now = new DateTimeOffset(2026, 11, 21, 15, 0, 0, TimeSpan.FromHours(3));
        var clock = new TestClock(now);
        var task = TaskItem.Create(Guid.NewGuid(), "Книги", 0);
        var completed = task.Complete(clock);
        clock.Now = now.AddHours(1);

        Assert.IsTrue(completed.IsCompleted);
        Assert.AreEqual(now.UtcDateTime, completed.CompletedAt?.UtcDateTime);
        Assert.AreEqual(TimeSpan.Zero, completed.CompletedAt?.Offset);
        Assert.AreEqual(completed, completed.Complete(clock));
        Assert.AreEqual(task, completed.Reopen());
        Assert.AreEqual(clock.Now.UtcDateTime, completed.Reopen().Complete(clock).CompletedAt?.UtcDateTime);
    }

    [TestMethod]
    public void MovePreservesIdentityAndTaskDetails()
    {
        var due = TaskDue.On(new DateOnly(2026, 11, 22));
        var task = TaskItem.Create(Guid.NewGuid(), "Книги", 0, "Заметка", due, isImportant: true)
            .Complete(new TestClock(DateTimeOffset.UnixEpoch));
        var targetList = Guid.NewGuid();
        var moved = task.MoveTo(targetList, 4);

        Assert.AreEqual(targetList, moved.ListId);
        Assert.AreEqual(4, moved.Position);
        Assert.AreEqual(task, moved.MoveTo(task.ListId, task.Position));
    }
}

internal sealed class TestClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;

    public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();
}
