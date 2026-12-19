using ToDoWizard.Domain;

namespace ToDoWizard.Application;

public interface ITaskStore
{
    event Action? Changed;
    bool RequiresReload { get; }

    Task<TaskWorkspace> LoadAsync();
    Task<long> SaveListAsync(TaskList list, long? expectedRevision = null, long profileToken = 0);
    Task<long> SaveTaskAsync(TaskItem task, long? expectedRevision = null, long profileToken = 0);
    Task<long> SaveCompletionAsync(TaskCompletion completion, long expectedRevision, long profileToken);
    Task<long> RestoreTaskAsync(TaskItem task, long profileToken);
    Task DeleteListAsync(Guid id, long expectedRevision, long profileToken = 0);
    Task DeleteTaskAsync(Guid id, long expectedRevision, long profileToken = 0);
    Task SaveThemeAsync(string theme);
    Task<bool?> RequestPersistenceAsync();
}

public sealed record Versioned<T>(T Value, long Revision, string[]? AlternateNotes = null);

public sealed record TaskWorkspace(Versioned<TaskList>[] Lists, Versioned<TaskItem>[] Tasks, string Theme,
    long ProfileToken = 0, bool IsSyncedProfile = false);

public enum StoreError
{
    Unavailable,
    QuotaExceeded,
    Conflict,
    ListMissing,
    ListNotEmpty,
    UpgradeRequired,
}

public sealed class TaskStoreException(StoreError error, Exception? innerException = null)
    : Exception($"Local task storage failed ({error}).", innerException)
{
    public StoreError Error { get; } = error;
}
