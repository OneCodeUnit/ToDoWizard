using ToDoWizard.Domain;

namespace ToDoWizard.Application;

public interface ITaskStore
{
    event Action? Changed;
    bool RequiresReload { get; }

    Task<TaskWorkspace> LoadAsync();
    Task<long> SaveListAsync(TaskList list, long? expectedRevision = null);
    Task<long> SaveTaskAsync(TaskItem task, long? expectedRevision = null);
    Task DeleteListAsync(Guid id, long expectedRevision);
    Task DeleteTaskAsync(Guid id, long expectedRevision);
    Task SaveThemeAsync(string theme);
    Task<bool?> RequestPersistenceAsync();
}

public sealed record Versioned<T>(T Value, long Revision);

public sealed record TaskWorkspace(Versioned<TaskList>[] Lists, Versioned<TaskItem>[] Tasks, string Theme);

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
