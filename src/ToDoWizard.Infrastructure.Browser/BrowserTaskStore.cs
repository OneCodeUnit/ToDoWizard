using Microsoft.JSInterop;
using ToDoWizard.Application;
using ToDoWizard.Domain;
using ToDoWizard.Sync;

namespace ToDoWizard.Infrastructure.Browser;

public sealed class BrowserTaskStore(IJSRuntime js) : ITaskStore, IAsyncDisposable
{
    private const string ModulePath = "./_content/ToDoWizard.Infrastructure.Browser/task-store.js";
    private DotNetObjectReference<BrowserTaskStore>? callback;
    private IJSObjectReference? module;
    private Task<IJSObjectReference>? connection;
    private bool disposed;

    public event Action? Changed;
    public event Action? Activity;
    public bool RequiresReload { get; private set; }

    public Task<TaskWorkspace> LoadAsync() => CallAsync<TaskWorkspace>("load");

    public Task<long> SaveListAsync(TaskList list, long? expectedRevision = null, long profileToken = 0) =>
        WriteAsync("lists", list.Id, list, expectedRevision, profileToken);

    public Task<long> SaveTaskAsync(TaskItem task, long? expectedRevision = null, long profileToken = 0) =>
        WriteAsync("tasks", task.Id, task, expectedRevision, profileToken);

    public Task<long> SaveCompletionAsync(TaskCompletion completion, long expectedRevision, long profileToken) =>
        WriteAsync("tasks", completion.Completed.Id, completion.Completed, expectedRevision, profileToken,
            next: completion.Next);

    public Task<long> RestoreTaskAsync(TaskItem task, long profileToken) =>
        WriteAsync("tasks", task.Id, task, null, profileToken, restore: true);

    public Task DeleteListAsync(Guid id, long expectedRevision, long profileToken = 0) =>
        WriteAsync("lists", id, null, expectedRevision, profileToken);

    public Task DeleteTaskAsync(Guid id, long expectedRevision, long profileToken = 0) =>
        WriteAsync("tasks", id, null, expectedRevision, profileToken);

    public Task<BrowserProfile> ReadProfileAsync() => CallAsync<BrowserProfile>("profile");
    public Task<Guid> ReadDeviceAsync() => CallAsync<Guid>("device");
    public Task<bool> IsOnlineAsync() => CallAsync<bool>("online");
    public Task<bool?> HasVaultProfileAsync(Guid vaultId) => CallAsync<bool?>("hasVaultProfile", vaultId);
    public Task<BootstrapRecord?> ReadBootstrapAsync(Guid vaultId) =>
        CallAsync<BootstrapRecord?>("bootstrap", vaultId, null);

    public Task<BootstrapRecord> RememberBootstrapAsync(Guid vaultId, BootstrapRecord candidate) =>
        CallAsync<BootstrapRecord>("bootstrap", vaultId, candidate);

    public async Task<BrowserProfile> SelectProfileAsync(long token, BrowserProfile profile, bool importGuest = false,
        BootstrapSeed? seed = null)
    {
        var selected = await CallAsync<BrowserProfile>("selectProfile", token, profile, importGuest, seed);
        Changed?.Invoke();
        return selected;
    }

    public Task<BrowserSyncSnapshot> ReadSyncAsync(long token) => CallAsync<BrowserSyncSnapshot>("syncSnapshot", token);

    public async Task CommitSyncAsync(long token, long stamp, BrowserSyncCommit update)
    {
        await CallAsync<bool>("commitSync", token, stamp, update);
        if (update.Tasks.Length != 0 || update.Lists.Length != 0)
        {
            Changed?.Invoke();
        }
    }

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
        Activity?.Invoke();
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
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

    private async Task<long> WriteAsync(string store, Guid id, object? value, long? expectedRevision, long profileToken,
        bool restore = false, TaskItem? next = null)
    {
        var revision = await CallAsync<long>("write", store, id, value, expectedRevision, Guid.NewGuid(), profileToken,
            restore, next);
        Activity?.Invoke();
        return revision;
    }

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
