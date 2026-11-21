namespace ToDoWizard.Domain;

public enum TaskOverview
{
    Today,
    Scheduled,
    All,
    Completed,
}

public sealed class TaskCalendar(TimeProvider clock, TimeZoneInfo timeZone)
{
    private readonly DateTimeOffset now = clock.GetUtcNow();

    public DateOnly Today => LocalDate(now);

    public DateOnly DueDate(TaskDue due) => due.Date ?? LocalDate(due.Instant!.Value);

    public bool IsOverdue(TaskItem task) => !task.IsCompleted && task.Due is { } due &&
        (due.Date is { } date ? date < Today : due.Instant <= now);

    public bool Includes(TaskOverview overview, TaskItem task) => overview switch
    {
        TaskOverview.Today => !task.IsCompleted && task.Due is { } due &&
            (DueDate(due) == Today || IsOverdue(task)),
        TaskOverview.Scheduled => !task.IsCompleted && task.Due is not null,
        TaskOverview.All => !task.IsCompleted,
        TaskOverview.Completed => task.IsCompleted,
        _ => throw new ArgumentOutOfRangeException(nameof(overview)),
    };

    private DateOnly LocalDate(DateTimeOffset instant) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, timeZone).DateTime);
}
