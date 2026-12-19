using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ToDoWizard.Domain.Tests;

[TestClass]
public sealed class TaskRecurrenceTests
{
    private static readonly TestClock Clock = new(new DateTimeOffset(2029, 6, 1, 0, 0, 0, TimeSpan.Zero));

    [TestMethod]
    public void DailyIntervalFollowsThePlannedDateEvenWhenCompletionIsLate()
    {
        var task = Repeat(TaskDue.On(new(2028, 1, 1)), RecurrenceFrequency.Daily, interval: 3);
        var first = task.CompleteOccurrence(Clock);
        Assert.AreEqual(Clock.Now, first.Completed.CompletedAt);
        Assert.IsTrue(first.Completed.HasAdvanced);
        Assert.AreEqual(new DateOnly(2028, 1, 4), first.Next?.Due?.Date);
        Assert.AreEqual(TaskRecurrence.SuccessorId(task.Id), first.Next?.Id);
        Assert.AreEqual(task.Id, first.Next?.PredecessorId);
        Assert.IsNull(first.Completed.CompleteOccurrence(Clock).Next);
        Assert.IsNull(first.Completed.Reopen().CompleteOccurrence(Clock).Next);
    }

    [TestMethod]
    public void WeeklyIntervalCountsFromMondayAndKeepsSelectedDaysWithinTheWeek()
    {
        var task = Repeat(TaskDue.On(new(2028, 1, 31)), RecurrenceFrequency.Weekly, interval: 2,
            days: RecurrenceDays.Wednesday | RecurrenceDays.Friday, until: new(2028, 2, 16));
        var wednesday = task.CompleteOccurrence(Clock).Next!;
        var friday = wednesday.CompleteOccurrence(Clock).Next!;
        var nextWeek = friday.CompleteOccurrence(Clock).Next!;
        Assert.AreEqual(new DateOnly(2028, 2, 2), wednesday.Due?.Date);
        Assert.AreEqual(new DateOnly(2028, 2, 4), friday.Due?.Date);
        Assert.AreEqual(new DateOnly(2028, 2, 16), nextWeek.Due?.Date);
        Assert.IsNull(nextWeek.CompleteOccurrence(Clock).Next);
    }

    [DataRow(2027, 28)]
    [DataRow(2028, 29)]
    [TestMethod]
    public void MonthlyRepeatClampsFebruaryAndReturnsToTheOriginalDay(int year, int february)
    {
        var task = Repeat(TaskDue.On(new(year, 1, 31)), RecurrenceFrequency.Monthly, until: new(year, 3, 31));
        var next = task.CompleteOccurrence(Clock).Next!;
        var last = next.CompleteOccurrence(Clock).Next!;
        Assert.AreEqual(new DateOnly(year, 2, february), next.Due?.Date);
        Assert.AreEqual(new DateOnly(year, 3, 31), last.Due?.Date);
        Assert.IsNull(last.CompleteOccurrence(Clock).Next);
        Assert.IsNull(Repeat(TaskDue.On(DateOnly.MaxValue), RecurrenceFrequency.Monthly).CompleteOccurrence(Clock).Next);
    }

    [TestMethod]
    public void TimedRecurrenceKeepsTheZoneAndWallClockAcrossBothClockChanges()
    {
        var newYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var spring = Repeat(TaskDue.AtLocal(new(2028, 3, 11), new(2, 30), newYork), RecurrenceFrequency.Daily);
        var gap = spring.CompleteOccurrence(Clock).Next!;
        var following = gap.CompleteOccurrence(Clock).Next!;
        Assert.AreEqual(new DateTimeOffset(2028, 3, 12, 7, 0, 0, TimeSpan.Zero), gap.Due?.Instant);
        Assert.AreEqual(new TimeOnly(2, 30), gap.Recurrence?.Time);
        Assert.AreEqual(new DateTimeOffset(2028, 3, 13, 6, 30, 0, TimeSpan.Zero), following.Due?.Instant);
        Assert.AreEqual("America/New_York", following.Due?.TimeZoneId);

        var autumn = Repeat(TaskDue.AtLocal(new(2028, 11, 4), new(1, 30), newYork), RecurrenceFrequency.Daily);
        var overlap = autumn.CompleteOccurrence(Clock).Next!;
        Assert.AreEqual(new DateTimeOffset(2028, 11, 5, 5, 30, 0, TimeSpan.Zero), overlap.Due?.Instant);

        var maximum = Repeat(TaskDue.AtLocal(new(9999, 12, 30), new(23, 30), newYork), RecurrenceFrequency.Daily);
        Assert.IsNull(maximum.CompleteOccurrence(Clock).Next);
    }

    [TestMethod]
    public void EditingOneOccurrenceDoesNotChangeTheTemplateOrScheduledDate()
    {
        var task = Repeat(TaskDue.On(new(2028, 1, 31)), RecurrenceFrequency.Monthly);
        var otherList = Guid.NewGuid();
        var overrideOnly = task.Edit("Разовая правка", "Разовая заметка", TaskDue.On(new(2028, 2, 2)), true)
            .MoveTo(otherList, 3);
        var next = overrideOnly.CompleteOccurrence(Clock).Next!;
        Assert.AreEqual(task.Title, next.Title);
        Assert.AreEqual(task.ListId, next.ListId);
        Assert.AreEqual(task.Note, next.Note);
        Assert.AreEqual(new DateOnly(2028, 2, 29), next.Due?.Date);

        var revised = overrideOnly.SetRecurrence(TaskRecurrence.Configure(overrideOnly, RecurrenceFrequency.Monthly,
            2, RecurrenceDays.None, null, keepSchedule: false));
        var revisedNext = revised.CompleteOccurrence(Clock).Next!;
        Assert.AreEqual(overrideOnly.Title, revisedNext.Title);
        Assert.AreEqual(otherList, revisedNext.ListId);
        Assert.AreEqual(new DateOnly(2028, 4, 2), revisedNext.Due?.Date);
        Assert.AreEqual(next.Id, revisedNext.Id);
    }

    [TestMethod]
    public void ASeriesRequiresADueDateAndValidSettings()
    {
        var task = TaskItem.Create(Guid.NewGuid(), "Без срока", 0);
        Assert.ThrowsExactly<ArgumentException>(() => TaskRecurrence.Configure(task, RecurrenceFrequency.Daily,
            1, RecurrenceDays.None, null, keepSchedule: false));
        Assert.ThrowsExactly<ArgumentException>(() => Repeat(TaskDue.On(new(2028, 1, 1)), RecurrenceFrequency.Weekly));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Repeat(TaskDue.On(new(2028, 1, 1)),
            RecurrenceFrequency.Daily, interval: 0));
        Assert.ThrowsExactly<ArgumentException>(() => Repeat(TaskDue.On(new(2028, 1, 1)), RecurrenceFrequency.Daily,
            until: new(2027, 12, 31)));
    }

    private static TaskItem Repeat(TaskDue due, RecurrenceFrequency frequency, int interval = 1,
        RecurrenceDays days = RecurrenceDays.None, DateOnly? until = null)
    {
        var task = TaskItem.Create(Guid.NewGuid(), "Задача", 0, "Заметка серии", due);
        return task.SetRecurrence(TaskRecurrence.Configure(task, frequency, interval, days, until, keepSchedule: false));
    }
}
