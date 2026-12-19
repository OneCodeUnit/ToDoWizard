using System.Text.Json.Serialization;

namespace ToDoWizard.Domain;

public sealed record TaskCompletion(TaskItem Completed, TaskItem? Next);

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
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TaskRecurrence? Recurrence { get; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? PredecessorId { get; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HasAdvanced { get; }

    public TaskItem(Guid id, Guid listId, string title, string note, TaskDue? due, bool isImportant,
        int position, DateTimeOffset? completedAt, TaskRecurrence? recurrence = null, Guid? predecessorId = null,
        bool hasAdvanced = false)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(id, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfEqual(listId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfNegative(position);
        if (predecessorId is { } previous && TaskRecurrence.SuccessorId(previous) != id)
        {
            throw new ArgumentException("The occurrence ID does not match the predecessor.", nameof(predecessorId));
        }

        Id = id;
        ListId = listId;
        Title = TaskText.Required(title, MaxTitleLength, nameof(title));
        Note = TaskText.Bounded(note, MaxNoteLength, nameof(note));
        Due = due;
        IsImportant = isImportant;
        Position = position;
        CompletedAt = completedAt?.ToUniversalTime();
        Recurrence = recurrence;
        PredecessorId = predecessorId;
        HasAdvanced = hasAdvanced;
    }

    public static TaskItem Create(Guid listId, string title, int position, string note = "",
        TaskDue? due = null, bool isImportant = false) =>
        new(Guid.NewGuid(), listId, title, note, due, isImportant, position, null);

    public TaskItem Edit(string title, string note, TaskDue? due, bool isImportant) =>
        new(Id, ListId, title, note, due, isImportant, Position, CompletedAt, Recurrence, PredecessorId, HasAdvanced);

    public TaskItem MoveTo(Guid listId, int position) =>
        new(Id, listId, Title, Note, Due, IsImportant, position, CompletedAt, Recurrence, PredecessorId, HasAdvanced);

    public TaskItem SetRecurrence(TaskRecurrence? recurrence) =>
        new(Id, ListId, Title, Note, Due, IsImportant, Position, CompletedAt, recurrence, PredecessorId, HasAdvanced);

    public TaskItem RestoreAsCopy() =>
        new(Guid.NewGuid(), ListId, Title, Note, Due, IsImportant, Position, CompletedAt, Recurrence, hasAdvanced: HasAdvanced);

    public TaskItem Complete(TimeProvider clock) => IsCompleted
        ? this
        : new(Id, ListId, Title, Note, Due, IsImportant, Position, clock.GetUtcNow(), Recurrence, PredecessorId, HasAdvanced);

    public TaskCompletion CompleteOccurrence(TimeProvider clock)
    {
        if (IsCompleted) return new(this, null);
        var next = HasAdvanced ? null : Recurrence?.Next(Id);
        var completed = new TaskItem(Id, ListId, Title, Note, Due, IsImportant, Position, clock.GetUtcNow(),
            Recurrence, PredecessorId, HasAdvanced || next is not null);
        return new(completed, next);
    }

    public TaskItem Reopen() => IsCompleted
        ? new(Id, ListId, Title, Note, Due, IsImportant, Position, null, Recurrence, PredecessorId, HasAdvanced)
        : this;
}
