using System.Collections.Immutable;
using ToDoWizard.Domain;

namespace ToDoWizard.Sync;

public sealed record NoteVersion(LogicalVersion Version, string Text);

public sealed record SyncedTask(TaskItem Task, bool NeedsList, ImmutableArray<NoteVersion> NoteHeads);

public sealed class VaultProjection
{
    private readonly ImmutableDictionary<Guid, TaskState> tasks;
    private readonly ImmutableDictionary<Guid, ListState> lists;

    public VaultProjection() : this(ImmutableDictionary<Guid, TaskState>.Empty, ImmutableDictionary<Guid, ListState>.Empty) { }

    private VaultProjection(ImmutableDictionary<Guid, TaskState> tasks, ImmutableDictionary<Guid, ListState> lists)
    {
        this.tasks = tasks;
        this.lists = lists;
    }

    public SyncedTask? FindTask(Guid id)
    {
        var state = tasks.GetValueOrDefault(id);
        if (state?.Materialize(id) is not { } task)
        {
            return null;
        }

        return new SyncedTask(task, FindList(task.ListId) is null, state.Notes.Read());
    }

    public TaskList? FindList(Guid id) => lists.GetValueOrDefault(id)?.Materialize(id);

    public bool IsDeleted(EntityKind kind, Guid id) => kind switch
    {
        EntityKind.Task => tasks.GetValueOrDefault(id)?.Deleted is not null,
        EntityKind.List => lists.GetValueOrDefault(id)?.Deleted is not null,
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    internal VaultProjection Apply(SyncOperation operation)
    {
        var mutation = operation.Mutation;
        var version = operation.Version;
        var id = mutation.EntityId;
        if (mutation.Entity == EntityKind.Task)
        {
            var previous = tasks.GetValueOrDefault(id) ?? new TaskState();
            var next = mutation.Delete ? previous.Delete(version) : previous.Merge(version, mutation.Task!);
            return new VaultProjection(tasks.SetItem(id, next), lists);
        }

        var previousList = lists.GetValueOrDefault(id) ?? new ListState();
        var nextList = mutation.Delete ? previousList.Delete(version) : previousList.Merge(version, mutation.List!);
        return new VaultProjection(tasks, lists.SetItem(id, nextList));
    }

    private static Field<T> MergeField<T>(Field<T>? previous, LogicalVersion version, T value) =>
        previous is null || version.CompareTo(previous.Version) > 0 ? new Field<T>(version, value) : previous;

    private static LogicalVersion LatestDeletion(LogicalVersion? previous, LogicalVersion version) =>
        previous is { } deleted && deleted.CompareTo(version) > 0 ? deleted : version;

    private sealed record Field<T>(LogicalVersion Version, T Value);

    private sealed record TaskState
    {
        public Field<string>? Title { get; init; }
        public Field<TaskPlacement>? Placement { get; init; }
        public Field<DueChange>? Due { get; init; }
        public Field<bool>? Important { get; init; }
        public Field<CompletionChange>? Completion { get; init; }
        public NoteState Notes { get; init; } = NoteState.Empty;
        public LogicalVersion? Deleted { get; init; }

        public TaskState Delete(LogicalVersion version) => new() { Deleted = LatestDeletion(Deleted, version) };

        public TaskState Merge(LogicalVersion version, TaskPatch patch) => Deleted is not null ? this : this with
        {
            Title = patch.Title is { } title ? MergeField(Title, version, title) : Title,
            Placement = patch.Placement is { } placement ? MergeField(Placement, version, placement) : Placement,
            Due = patch.Due is { } due ? MergeField(Due, version, due) : Due,
            Important = patch.Important is { } important ? MergeField(Important, version, important) : Important,
            Completion = patch.Completion is { } completion ? MergeField(Completion, version, completion) : Completion,
            Notes = patch.Note is { } note ? Notes.Merge(version, note) : Notes,
        };

        public TaskItem? Materialize(Guid id)
        {
            if (Deleted is not null || Title is null || Placement is null || Due is null || Important is null ||
                Completion is null || Notes.Heads.IsEmpty)
            {
                return null;
            }

            var placement = Placement.Value;
            return new TaskItem(id, placement.ListId, Title.Value, Notes.Heads.Last().Value, Due.Value.Value,
                Important.Value, placement.Position, Completion.Value.Value);
        }
    }

    private sealed record ListState
    {
        public Field<string>? Name { get; init; }
        public Field<string>? Color { get; init; }
        public Field<string>? Icon { get; init; }
        public Field<int>? Position { get; init; }
        public LogicalVersion? Deleted { get; init; }

        public ListState Delete(LogicalVersion version) => new() { Deleted = LatestDeletion(Deleted, version) };

        public ListState Merge(LogicalVersion version, ListPatch patch) => Deleted is not null ? this : this with
        {
            Name = patch.Name is { } name ? MergeField(Name, version, name) : Name,
            Color = patch.Color is { } color ? MergeField(Color, version, color) : Color,
            Icon = patch.Icon is { } icon ? MergeField(Icon, version, icon) : Icon,
            Position = patch.Position is { } position ? MergeField(Position, version, position) : Position,
        };

        public TaskList? Materialize(Guid id) => Deleted is null && Name is not null && Color is not null &&
            Icon is not null && Position is not null ? new TaskList(id, Name.Value, Color.Value, Icon.Value, Position.Value) : null;
    }

    private sealed record NoteState(ImmutableSortedDictionary<LogicalVersion, string> Heads,
        ImmutableHashSet<LogicalVersion> Superseded)
    {
        public static readonly NoteState Empty = new(ImmutableSortedDictionary<LogicalVersion, string>.Empty,
            ImmutableHashSet<LogicalVersion>.Empty);

        public NoteState Merge(LogicalVersion version, NoteChange note)
        {
            var superseded = Superseded.Union(note.Parents);
            var heads = Heads.RemoveRange(note.Parents);
            if (!superseded.Contains(version))
            {
                heads = heads.Add(version, note.Text);
            }

            return new NoteState(heads, superseded);
        }

        public ImmutableArray<NoteVersion> Read() => Heads.Reverse().Select(head => new NoteVersion(head.Key, head.Value)).ToImmutableArray();
    }
}
