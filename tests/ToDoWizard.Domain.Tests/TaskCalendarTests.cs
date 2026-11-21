using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ToDoWizard.Domain.Tests;

[TestClass]
public sealed class TaskCalendarTests
{
    private static readonly DateOnly Day = new(2026, 11, 21);
    private static readonly TimeZoneInfo Moscow = TimeZoneInfo.FindSystemTimeZoneById("Europe/Moscow");
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
    private static readonly DateTimeOffset EveningUtc = new(2026, 11, 21, 20, 59, 0, TimeSpan.Zero);

    [TestMethod]
    public void CalendarDateStaysFixedThroughZoneChangeAndBecomesOverdueAtLocalMidnight()
    {
        var due = TaskDue.On(Day);
        var task = TaskWithDue(due);
        var clock = new TestClock(EveningUtc);
        var before = new TaskCalendar(clock, Moscow);
        clock.Now = EveningUtc.AddMinutes(1);
        var after = new TaskCalendar(clock, Moscow);
        var otherZone = new TaskCalendar(clock, NewYork);

        Assert.IsFalse(before.IsOverdue(task));
        Assert.IsTrue(after.IsOverdue(task));
        Assert.IsTrue(after.Includes(TaskOverview.Today, task));
        Assert.IsFalse(otherZone.IsOverdue(task));
        Assert.AreEqual(Day, after.DueDate(due));
        Assert.AreEqual(Day, otherZone.DueDate(due));
    }

    [TestMethod]
    public void TimedDuePreservesItsInstantAndGroupsByViewingZone()
    {
        var due = TaskDue.AtLocal(Day.AddDays(1), new TimeOnly(0, 1), Moscow);
        var task = TaskWithDue(due);
        var clock = new TestClock(EveningUtc);
        var moscow = new TaskCalendar(clock, Moscow);
        var newYork = new TaskCalendar(clock, NewYork);

        Assert.AreEqual("Europe/Moscow", due.TimeZoneId);
        Assert.AreEqual(EveningUtc.AddMinutes(2), due.Instant);
        Assert.IsFalse(moscow.Includes(TaskOverview.Today, task));
        Assert.IsTrue(newYork.Includes(TaskOverview.Today, task));
        Assert.IsFalse(newYork.IsOverdue(task));
        clock.Now = due.Instant!.Value;
        Assert.IsTrue(new TaskCalendar(clock, NewYork).IsOverdue(task));
        Assert.IsTrue(new TaskCalendar(clock, Moscow).IsOverdue(task));
    }

    [TestMethod]
    public void OverviewsExcludeCompletedTasksFromActiveViews()
    {
        var clock = new TestClock(EveningUtc);
        var calendar = new TaskCalendar(clock, Moscow);
        var undated = TaskWithDue(null);
        var planned = TaskWithDue(TaskDue.On(Day.AddDays(1)));
        var completed = TaskWithDue(TaskDue.On(Day.AddDays(-1))).Complete(clock);

        Assert.IsTrue(calendar.Includes(TaskOverview.All, undated));
        Assert.IsFalse(calendar.Includes(TaskOverview.Today, undated));
        Assert.IsFalse(calendar.Includes(TaskOverview.Scheduled, undated));
        Assert.IsTrue(calendar.Includes(TaskOverview.Scheduled, planned));
        Assert.IsFalse(calendar.Includes(TaskOverview.Today, planned));
        Assert.IsTrue(calendar.Includes(TaskOverview.Completed, completed));
        Assert.IsFalse(calendar.Includes(TaskOverview.Scheduled, completed));
        Assert.IsFalse(calendar.Includes(TaskOverview.All, completed));
        Assert.IsFalse(calendar.IsOverdue(completed));
    }

    [TestMethod]
    public void ClockChangeGapsAndOverlapsAreRejected()
    {
        Assert.ThrowsExactly<ArgumentException>(() =>
            TaskDue.AtLocal(new DateOnly(2026, 3, 8), new TimeOnly(2, 30), NewYork));
        Assert.ThrowsExactly<ArgumentException>(() =>
            TaskDue.AtLocal(new DateOnly(2026, 11, 1), new TimeOnly(1, 30), NewYork));
    }

    private static TaskItem TaskWithDue(TaskDue? due) => TaskItem.Create(Guid.NewGuid(), "Книги", 0, due: due);
}
