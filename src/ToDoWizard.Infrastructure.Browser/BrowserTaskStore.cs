using Microsoft.JSInterop;
using ToDoWizard.Application;
using ToDoWizard.Domain;

namespace ToDoWizard.Infrastructure.Browser;

public sealed class BrowserTaskStore(IJSRuntime js) : ITaskStore, IAsyncDisposable
{
    private const string ModulePath = "./_content/ToDoWizard.Infrastructure.Browser/task-store.js";
    private DotNetObjectReference<BrowserTaskStore>? callback;
    private IJSObjectReference? module;
    private Task<IJSObjectReference>? connection;

    public event Action? Changed;
    public bool RequiresReload { get; private set; }

    public Task<TaskWorkspace> LoadAsync() => CallAsync<TaskWorkspace>("load");

    public Task<long> SaveListAsync(TaskList list, long? expectedRevision = null) =>
        WriteAsync("lists", list.Id, list, expectedRevision);

    public Task<long> SaveTaskAsync(TaskItem task, long? expectedRevision = null) =>
        WriteAsync("tasks", task.Id, task, expectedRevision);

    public Task DeleteListAsync(Guid id, long expectedRevision) => WriteAsync("lists", id, null, expectedRevision);

    public Task DeleteTaskAsync(Guid id, long expectedRevision) => WriteAsync("tasks", id, null, expectedRevision);

    public Task SaveThemeAsync(string theme)
    {
        if (theme is not ("system" or "light" or "dark"))
        {
            throw new ArgumentOutOfRangeException(nameof(theme));
        }

        return CallAsync<bool>("saveTheme", theme);
    }

    public Task<bool?> RequestPersistenceAsync() => CallAsync<bool?>("requestPersistence");

    [JSInvokable]
    public void NotifyChanged(bool requiresReload)
    {
        RequiresReload |= requiresReload;
        Changed?.Invoke();
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (connection is { } opening)
            {
                var store = await opening;
                await store.InvokeVoidAsync("close");
                await store.DisposeAsync();
            }
        }
        catch (TaskStoreException)
        {
            // The database never opened.
        }
        finally
        {
            callback?.Dispose();
            if (module is not null)
            {
                await module.DisposeAsync();
            }
        }
    }

    private Task<long> WriteAsync(string store, Guid id, object? value, long? expectedRevision) =>
        CallAsync<long>("write", store, id, value, expectedRevision, Guid.NewGuid());

    private async Task<T> CallAsync<T>(string method, params object?[] args)
    {
        var opening = connection ??= OpenAsync();
        try
        {
            var store = await opening;
            var result = await store.InvokeAsync<StoreResult<T>>(method, args);
            ThrowIfFailed(result.Error);
            return result.Value;
        }
        catch (TaskStoreException) when (opening.IsFaulted)
        {
            if (ReferenceEquals(connection, opening))
            {
                connection = null;
            }
            throw;
        }
        catch (JSException exception)
        {
            throw new TaskStoreException(StoreError.Unavailable, exception);
        }
    }

    private async Task<IJSObjectReference> OpenAsync()
    {
        try
        {
            module ??= await js.InvokeAsync<IJSObjectReference>("import", ModulePath);
            callback ??= DotNetObjectReference.Create(this);
            return await module.InvokeAsync<IJSObjectReference>("openTaskStore", callback);
        }
        catch (JSException exception)
        {
            var error = exception.Message.Contains("UpgradeRequired", StringComparison.Ordinal)
                ? StoreError.UpgradeRequired
                : exception.Message.Contains("QuotaExceeded", StringComparison.Ordinal)
                    ? StoreError.QuotaExceeded : StoreError.Unavailable;
            RequiresReload |= error == StoreError.UpgradeRequired;
            throw new TaskStoreException(error, exception);
        }
    }

    private static void ThrowIfFailed(string? error)
    {
        if (error is not null)
        {
            throw new TaskStoreException(Enum.TryParse<StoreError>(error, out var kind) ? kind : StoreError.Unavailable);
        }
    }

    public sealed record StoreResult<T>(T Value, string? Error);
}
