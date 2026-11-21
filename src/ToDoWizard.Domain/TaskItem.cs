namespace ToDoWizard.Domain;

public sealed record TaskItem
{
    public const int MaxTitleLength = 200;
    public const int MaxNoteLength = 10_000;

    public Guid Id { get; }
    public Guid ListId { get; }
    public string Title { get; }
    public string Note { get; }
    public TaskDue? Due { get; }
    public bool IsImportant { get; }
    public int Position { get; }
    public DateTimeOffset? CompletedAt { get; }
    public bool IsCompleted => CompletedAt.HasValue;

    public TaskItem(Guid id, Guid listId, string title, string note, TaskDue? due, bool isImportant,
        int position, DateTimeOffset? completedAt)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(id, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfEqual(listId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfNegative(position);

        Id = id;
        ListId = listId;
        Title = TaskText.Required(title, MaxTitleLength, nameof(title));
        Note = TaskText.Bounded(note, MaxNoteLength, nameof(note));
        Due = due;
        IsImportant = isImportant;
        Position = position;
        CompletedAt = completedAt?.ToUniversalTime();
    }

    public static TaskItem Create(Guid listId, string title, int position, string note = "",
        TaskDue? due = null, bool isImportant = false) =>
        new(Guid.NewGuid(), listId, title, note, due, isImportant, position, null);

    public TaskItem Edit(string title, string note, TaskDue? due, bool isImportant) =>
        new(Id, ListId, title, note, due, isImportant, Position, CompletedAt);

    public TaskItem MoveTo(Guid listId, int position) =>
        new(Id, listId, Title, Note, Due, IsImportant, position, CompletedAt);

    public TaskItem Complete(TimeProvider clock) => IsCompleted
        ? this
        : new(Id, ListId, Title, Note, Due, IsImportant, Position, clock.GetUtcNow());

    public TaskItem Reopen() => IsCompleted
        ? new(Id, ListId, Title, Note, Due, IsImportant, Position, null)
        : this;
}
