using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using ToDoWizard.Application;
using ToDoWizard.Cryptography;
using ToDoWizard.Sync;

namespace ToDoWizard.Infrastructure.Browser;

public sealed class BrowserSynchronization : IAsyncDisposable
{
    private readonly BrowserTaskStore store;
    private readonly BrowserSyncApi api;
    private readonly BrowserSyncExchange exchange;
    private readonly OperationCipher cipher;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly SemaphoreSlim wake = new(0, 1);
    private readonly CancellationTokenSource stopped = new();
    private readonly Task worker;
    private VaultKey? key;
    private PendingVaultSetup? setup;
    private string? accountName;
    private bool blocked;
    private int failures;
    private DateTimeOffset retryAt;

    public BrowserSynchronization(BrowserTaskStore store, BrowserSyncApi api, BrowserSyncExchange exchange, OperationCipher cipher)
    {
        this.store = store;
        this.api = api;
        this.exchange = exchange;
        this.cipher = cipher;
        store.Activity += Wake;
        worker = RunAsync();
    }

    public event Action? Changed;
    public BrowserProfile Profile { get; private set; } = new();
    public BrowserSession? Session { get; private set; }
    public bool CanInitialize { get; private set; }
    public bool IsUnlocked => key is not null;
    public string? RecoveryCode { get; private set; }
    public string Status { get; private set; } = "Сохранено локально";
    public string? Error { get; private set; }
    public string? SnapshotMessage { get; private set; }
    public bool JournalChanged { get; private set; }

    public Task InspectAsync() => ExecuteAsync(async token =>
    {
        if (key is not null || !await store.IsOnlineAsync()) return;
        try
        {
            var session = await api.SessionAsync(token);
            if (Profile.VaultId is null || Profile.VaultId == session.VaultId)
            {
                Session = session;
                await InspectJournalAsync(session, token);
            }
        }
        catch (BrowserSyncApiException exception) when (exception.Status is HttpStatusCode.Unauthorized or HttpStatusCode.NotFound)
        {
            Session = null;
        }
    });

    public Task LoginAsync(string name, string password, string deviceName, bool register) => ExecuteAsync(async token =>
    {
        if (register) await api.RegisterAsync(name, password, token);
        var session = await api.LoginAsync(name, password, await store.ReadDeviceAsync(), deviceName, token);
        ClearSecrets();
        if (Profile.VaultId is { } currentVault && currentVault != session.VaultId)
        {
            Profile = await store.SelectProfileAsync(Profile.Token, new());
        }
        Session = session;
        accountName = name;
        await InspectJournalAsync(session, token);
    });

    public Task BeginSetupAsync() => ExecuteAsync(async token =>
    {
        var session = await RequireSessionAsync(token);
        await InspectJournalAsync(session, token);
        if (!CanInitialize) return;
        setup?.Dispose();
        setup = PendingVaultSetup.Begin(session.VaultId);
        RecoveryCode = setup.GetRecoveryCode();
    });

    public Task CancelSetupAsync() => ExecuteAsync(_ =>
    {
        ClearSetup();
        return Task.CompletedTask;
    });

    public Task ConfirmSetupAsync(string code, bool importGuest) => ExecuteAsync(async token =>
    {
        var session = await RequireSessionAsync(token);
        if (setup is null) return;
        VaultKey? candidate = setup.ConfirmSaved(code);
        ClearSetup();
        try
        {
            // Reserve the first encrypted record without creating a visible list or task.
            var marker = new SyncOperation(Guid.NewGuid(), new(1, session.DeviceId),
                new(EntityKind.List, Guid.NewGuid(), Delete: true));
            var envelope = await cipher.SealAsync(candidate, marker);
            var saved = await store.RememberBootstrapAsync(session.VaultId, new(envelope, importGuest));
            CanInitialize = false;
            if (saved.Envelope.OperationId != envelope.OperationId)
            {
                throw new SyncProtocolException("A recovery key was already saved for this browser.");
            }
            var epoch = await InitializeJournalAsync(session, saved, token);
            await ActivateAsync(session, candidate, saved.ImportGuest, new(new(epoch, 1), marker));
            candidate = null;
        }
        finally
        {
            candidate?.Dispose();
        }
    });

    public Task UnlockAsync(string code) => ExecuteAsync(async token =>
    {
        var session = await RequireSessionAsync(token);
        var first = await ReadFirstAsync(session, token);
        var local = await store.ReadBootstrapAsync(session.VaultId);
        var envelope = first.Entries.IsEmpty ? local?.Envelope : first.Entries[0].Envelope;
        if (envelope is null)
        {
            if (await store.HasVaultProfileAsync(session.VaultId) == true)
            {
                throw new RestoredJournalMismatchException();
            }
            CanInitialize = true;
            return;
        }

        VaultKey? recovered = await cipher.RecoverAsync(session.VaultId, code, envelope);
        try
        {
            var matchesBootstrap = local?.Envelope.OperationId == envelope.OperationId;
            BootstrapSeed? seed = null;
            if (matchesBootstrap)
            {
                var epoch = first.Entries.IsEmpty ? await InitializeJournalAsync(session, local!, token) : first.Epoch;
                var marker = await cipher.OpenAsync(recovered, envelope);
                seed = new(new(epoch, 1), marker);
            }
            await ActivateAsync(session, recovered, matchesBootstrap && local!.ImportGuest, seed);
            recovered = null;
        }
        finally
        {
            recovered?.Dispose();
        }
    });

    public Task LogoutAsync() => ExecuteAsync(async token =>
    {
        try { await api.LogoutAsync(token); }
        catch (BrowserSyncApiException exception) when (exception.Status == HttpStatusCode.Unauthorized) { }
        Profile = await store.SelectProfileAsync(Profile.Token, new());
        ResetSession();
        Status = "Сохранено локально";
    });

    public void Retry()
    {
        blocked = false;
        retryAt = default;
        Wake();
    }

    public Task PublishSnapshotAsync() => ExecuteAsync(async token =>
    {
        SnapshotMessage = null;
        if (key is null || JournalChanged) return;
        if (Profile.Pending != 0 || Status != "Синхронизировано")
        {
            SnapshotMessage = "Дождитесь завершения синхронизации, чтобы создать снимок.";
            return;
        }
        SnapshotMessage = await exchange.PublishSnapshotAsync(Profile, key, token)
            ? "Зашифрованный снимок сохранён."
            : "Для этого объёма данных восстановление выполняется по журналу.";
    });

    public Task RebindAfterRestoreAsync() => ExecuteAsync(async token =>
    {
        if (key is null || !JournalChanged) return;
        await exchange.RebindAfterRestoreAsync(Profile, key, token);
        JournalChanged = false;
        Retry();
    });

    public async ValueTask DisposeAsync()
    {
        store.Activity -= Wake;
        await stopped.CancelAsync();
        await worker;
        ClearSecrets();
        stopped.Dispose();
        wake.Dispose();
        gate.Dispose();
    }

    private void Wake()
    {
        if (!stopped.IsCancellationRequested && wake.CurrentCount == 0) wake.Release();
    }

    private async Task RunAsync()
    {
        try
        {
            var token = stopped.Token;
            while (!token.IsCancellationRequested)
            {
                await gate.WaitAsync(token);
                try
                {
                    await RefreshProfileAsync();
                    if (key is not null && !blocked && DateTimeOffset.UtcNow >= retryAt && await store.IsOnlineAsync())
                    {
                        if (Profile.Pending != 0) Status = "Ожидает отправки";
                        Changed?.Invoke();
                        var more = await exchange.StepAsync(Profile, key, token);
                        failures = 0;
                        retryAt = default;
                        Error = null;
                        await RefreshProfileAsync();
                        Status = more ? (Profile.Pending != 0 ? "Ожидает отправки" : "Синхронизация…") : "Синхронизировано";
                        if (more) Wake();
                    }
                    else if (!blocked)
                    {
                        SetLocalStatus();
                    }
                }
                catch (TaskStoreException exception) when (exception.Error == StoreError.Conflict)
                {
                    Wake();
                }
                catch (Exception exception) when (IsExpected(exception, token))
                {
                    HandleExchangeError(exception);
                }
                finally
                {
                    gate.Release();
                    Changed?.Invoke();
                }
                var interval = TimeSpan.FromSeconds(8);
                var remaining = retryAt - DateTimeOffset.UtcNow;
                await wake.WaitAsync(remaining > TimeSpan.Zero && remaining < interval ? remaining : interval, token);
            }
        }
        catch (OperationCanceledException) when (stopped.IsCancellationRequested) { }
    }

    private async Task ExecuteAsync(Func<CancellationToken, Task> action)
    {
        var token = stopped.Token;
        await gate.WaitAsync(token);
        try
        {
            Error = null;
            await RefreshProfileAsync();
            await action(token);
        }
        catch (Exception exception) when (IsExpected(exception, token))
        {
            Error = Describe(exception);
            if (exception is BrowserSyncApiException { Code: "vault_initialized" }) CanInitialize = false;
            if (exception is BrowserSyncApiException { Code: "journal_changed" }) JournalChanged = true;
            if (exception is BrowserSyncApiException { Status: HttpStatusCode.Unauthorized, Code: "unauthorized" }) ResetSession();
        }
        finally
        {
            gate.Release();
            Changed?.Invoke();
            Wake();
        }
    }

    private async Task RefreshProfileAsync()
    {
        var current = await store.ReadProfileAsync();
        if (Profile.Token != current.Token) ResetSession();
        Profile = current;
    }

    private async Task InspectJournalAsync(BrowserSession session, CancellationToken token)
    {
        var first = await ReadFirstAsync(session, token);
        CanInitialize = first.Entries.IsEmpty && await store.HasVaultProfileAsync(session.VaultId) != true &&
            await store.ReadBootstrapAsync(session.VaultId) is null;
    }

    private async Task<DownloadPage> ReadFirstAsync(BrowserSession session, CancellationToken token)
    {
        var page = await api.ReadPageAsync(session.VaultId, new(null, 0), 1, token);
        if (page.VaultId != session.VaultId || page.Epoch == Guid.Empty || page.After != 0 || page.Entries.IsDefault ||
            page.Entries.Length > 1 || (page.Entries.IsEmpty ? page.Head != 0 : page.Head < 1 || page.Entries[0].Position != 1))
        {
            throw new SyncProtocolException("Invalid first journal entry.");
        }
        return page;
    }

    private async Task<BrowserSession> RequireSessionAsync(CancellationToken token)
    {
        var actual = await api.SessionAsync(token);
        if (Session != actual)
        {
            ResetSession();
            throw new SyncProtocolException("The selected account session changed.");
        }
        return actual;
    }

    private async Task<Guid> InitializeJournalAsync(BrowserSession session, BootstrapRecord candidate, CancellationToken token)
    {
        var receipt = await api.UploadAsync(session.VaultId, null, [candidate.Envelope], true, token);
        if (receipt.VaultId != session.VaultId || receipt.Epoch == Guid.Empty ||
            receipt.Operations.IsDefault || receipt.Operations.Length != 1 ||
            receipt.Operations[0] != new ConfirmedOperation(candidate.Envelope.OperationId, 1))
        {
            throw new SyncProtocolException("Invalid acknowledgement for the first journal entry.");
        }
        return receipt.Epoch;
    }

    private async Task ActivateAsync(BrowserSession session, VaultKey candidate, bool importGuest, BootstrapSeed? seed)
    {
        Profile = await store.SelectProfileAsync(Profile.Token,
            new(VaultId: session.VaultId, DeviceId: session.DeviceId, Name: accountName ?? Profile.Name), importGuest, seed);
        key?.Dispose();
        key = candidate;
        CanInitialize = false;
        Status = "Синхронизация…";
        Retry();
    }

    private void ResetSession()
    {
        ClearSecrets();
        Session = null;
        accountName = null;
        CanInitialize = false;
        JournalChanged = false;
        SnapshotMessage = null;
        blocked = false;
        failures = 0;
        retryAt = default;
    }

    private void ClearSecrets()
    {
        key?.Dispose();
        key = null;
        ClearSetup();
    }

    private void ClearSetup()
    {
        setup?.Dispose();
        setup = null;
        RecoveryCode = null;
    }

    private void SetLocalStatus() => Status = Profile.Pending != 0 ? "Ожидает отправки"
        : Profile.VaultId is not null && key is null ? "Синхронизация заблокирована" : "Сохранено локально";

    private void HandleExchangeError(Exception exception)
    {
        if (exception is BrowserSyncApiException { Status: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden })
        {
            ResetSession();
        }
        if (exception is HttpRequestException or OperationCanceledException or BrowserSyncApiException { IsTemporary: true })
        {
            var delay = SyncProtocol.RetryDelay(failures, Random.Shared);
            failures = Math.Min(6, failures + 1);
            if (exception is BrowserSyncApiException { RetryAfter: { } retry } && retry > delay) delay = retry;
            retryAt = DateTimeOffset.UtcNow + delay;
        }
        else
        {
            blocked = true;
        }
        Error = Describe(exception);
        if (exception is BrowserSyncApiException { Code: "journal_changed" }) JournalChanged = true;
        Status = Profile.Pending != 0 ? "Ожидает отправки" : "Ошибка синхронизации";
    }

    private static bool IsExpected(Exception exception, CancellationToken token) =>
        exception is BrowserSyncApiException or HttpRequestException or TaskStoreException or SyncProtocolException or
            RestoredJournalMismatchException or CryptographicException or JsonException ||
            exception is OperationCanceledException && !token.IsCancellationRequested;

    private static string Describe(Exception exception) => exception switch
    {
        InvalidRecoveryCodeException or OperationAuthenticationException => "Не удалось подтвердить ключ восстановления.",
        TaskStoreException { Error: StoreError.Conflict } => "Данные или профиль изменились в другой вкладке. Повторите действие.",
        TaskStoreException { Error: StoreError.QuotaExceeded } => "Недостаточно места для сохранения синхронизации.",
        TaskStoreException => "Не удалось сохранить состояние синхронизации в браузере.",
        BrowserSyncApiException { Code: "registration_closed" } => "Регистрация на сервере закрыта.",
        BrowserSyncApiException { Code: "registration_rejected" } => "Проверьте имя и пароль. Возможно, аккаунт уже существует.",
        BrowserSyncApiException { Code: "device_revoked" } => "Доступ этого устройства отозван.",
        BrowserSyncApiException { Code: "vault_initialized" } => "Хранилище уже настроено. Введите его ключ восстановления.",
        BrowserSyncApiException { Code: "journal_changed" } => "Серверный журнал изменился. Локальные данные сохранены.",
        RestoredJournalMismatchException =>
            "В резервной копии отсутствуют подтверждённые изменения этого профиля. Локальные данные и очередь сохранены.",
        BrowserSyncApiException { Status: HttpStatusCode.TooManyRequests } => "Слишком много запросов. Повторите позже.",
        BrowserSyncApiException { Code: "invalid_credentials" } => "Проверьте имя пользователя и пароль.",
        BrowserSyncApiException { Status: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } => "Сессия завершена. Войдите снова.",
        BrowserSyncApiException { Status: HttpStatusCode.NotFound } => "Сервер синхронизации недоступен по этому адресу.",
        BrowserSyncApiException { IsTemporary: true } or HttpRequestException or OperationCanceledException =>
            "Нет связи с сервером. Изменения сохранены на устройстве.",
        _ => "Не удалось применить данные синхронизации. Локальные изменения сохранены.",
    };
}
