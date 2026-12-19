using ToDoWizard.Domain;

namespace ToDoWizard.Sync;

public static class LocalOperation
{
    public static EntityMutation? List(Guid id, TaskList? before, TaskList? after)
    {
        if (after is null)
        {
            return new(EntityKind.List, id, Delete: true);
        }

        var patch = new ListPatch(
            before?.Name != after.Name ? after.Name : null,
            before?.Color != after.Color ? after.Color : null,
            before?.Icon != after.Icon ? after.Icon : null,
            before?.Position != after.Position ? after.Position : null);
        return patch == new ListPatch() ? null : new(EntityKind.List, id, List: patch);
    }

    public static EntityMutation? Task(Guid id, TaskItem? before, TaskItem? after, SyncedTask? observed)
    {
        if (after is null)
        {
            return new(EntityKind.Task, id, Delete: true);
        }

        var predecessor = before is null ? after.PredecessorId : null;
        var patch = new TaskPatch(
            before?.Title != after.Title ? after.Title : null,
            before?.Note != after.Note
                ? new NoteChange(after.Note, predecessor is null && observed is { NoteHeads.IsEmpty: false }
                    ? [observed.NoteHeads[0].Version] : [])
                : null,
            before?.ListId != after.ListId || before.Position != after.Position ? new(after.ListId, after.Position) : null,
            before is null || before.Due != after.Due ? new DueChange(after.Due) : null,
            before?.IsImportant != after.IsImportant ? after.IsImportant : null,
            before is null || before.CompletedAt != after.CompletedAt ? new CompletionChange(after.CompletedAt) : null,
            before?.Recurrence != after.Recurrence || predecessor.HasValue ? new RecurrenceChange(after.Recurrence) : null,
            predecessor,
            after.HasAdvanced && before?.HasAdvanced != true);
        return patch == new TaskPatch() ? null : new(EntityKind.Task, id, Task: patch);
    }
}
