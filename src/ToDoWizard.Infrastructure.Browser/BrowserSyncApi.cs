using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using ToDoWizard.Domain;
using ToDoWizard.Sync;

namespace ToDoWizard.Infrastructure.Browser;

public sealed record BrowserSession(Guid VaultId, Guid DeviceId);

public sealed class BrowserSyncApi(HttpClient http)
{
    private static readonly BrowserSyncJson Json = new(new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        AllowDuplicateProperties = false,
        Converters = { new DecimalInt64Converter() },
    });

    public async Task RegisterAsync(string name, string password, CancellationToken token)
    {
        using var response = await PostAsync("api/auth/register",
            JsonContent.Create(new Registration(name, password), Json.Registration), token);
    }

    public async Task<BrowserSession> LoginAsync(string name, string password, Guid deviceId, string deviceName,
        CancellationToken token)
    {
        using var response = await PostAsync("api/auth/login",
            JsonContent.Create(new Login(name, password, deviceId, deviceName), Json.Login), token);
        return await ReadAsync(response, Json.BrowserSession, token);
    }

    public async Task<BrowserSession> SessionAsync(CancellationToken token)
    {
        using var response = await http.GetAsync("api/auth/session", token);
        return await ReadAsync(response, Json.BrowserSession, token);
    }

    public async Task LogoutAsync(CancellationToken token)
    {
        using var response = await PostAsync("api/auth/logout", null, token);
    }

    public async Task<DownloadPage> ReadPageAsync(Guid vaultId, BrowserJournal journal, int limit, CancellationToken token)
    {
        var path = VaultPath(vaultId, $"changes?after={journal.Cursor.ToString(CultureInfo.InvariantCulture)}&limit={limit}");
        if (journal.Epoch is { } epoch) path += $"&epoch={epoch:D}";
        using var response = await http.GetAsync(path, token);
        var page = await ReadAsync(response, Json.DownloadPage, token);
        page.ValidateEntries();
        return page;
    }

    public async Task<UploadReceipt> UploadAsync(Guid vaultId, Guid? epoch, OperationEnvelope[] envelopes,
        bool initialize, CancellationToken token)
    {
        using var response = await PostAsync(VaultPath(vaultId, "changes"),
            JsonContent.Create(new Upload(epoch, envelopes, initialize), Json.Upload), token);
        var receipt = await ReadAsync(response, Json.UploadReceipt, token);
        receipt.ValidateOperations();
        return receipt;
    }

    public async Task AcknowledgeAsync(Guid vaultId, BrowserJournal journal, CancellationToken token)
    {
        using var response = await PostAsync(VaultPath(vaultId, "cursor"), JsonContent.Create(
            new CursorUpdate(journal.Epoch!.Value, journal.Cursor), Json.CursorUpdate), token, HttpMethod.Put);
    }

    public async Task<JournalSnapshot?> ReadSnapshotAsync(Guid vaultId, CancellationToken token)
    {
        using var response = await http.GetAsync(
            VaultPath(vaultId, $"snapshots/latest?formatVersion={SnapshotProtocol.FormatVersion}"), token);
        try { return await ReadAsync(response, Json.JournalSnapshot, token); }
        catch (BrowserSyncApiException exception) when (exception.Code == "snapshot_not_found") { return null; }
    }

    public async Task PublishSnapshotAsync(JournalSnapshot snapshot, CancellationToken token)
    {
        using var response = await PostAsync(VaultPath(snapshot.Envelope.VaultId, "snapshots"),
            JsonContent.Create(snapshot, Json.JournalSnapshot), token);
    }

    private async Task<HttpResponseMessage> PostAsync(string path, HttpContent? payload, CancellationToken token,
        HttpMethod? method = null)
    {
        using var request = new HttpRequestMessage(method ?? HttpMethod.Post, path) { Content = payload };
        using var csrfResponse = await http.GetAsync("api/auth/csrf", token);
        var csrf = await ReadAsync(csrfResponse, Json.Csrf, token);
        request.Headers.Add("X-CSRF-Token", csrf.Token);
        var response = await http.SendAsync(request, token);
        try
        {
            await CheckAsync(response, token);
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type, CancellationToken token)
    {
        await CheckAsync(response, token);
        if (response.Content.Headers.ContentType?.MediaType == "text/html")
        {
            throw new BrowserSyncApiException(HttpStatusCode.NotFound, "", null);
        }
        return await response.Content.ReadFromJsonAsync(type, token)
            ?? throw new SyncProtocolException("The response body is missing.");
    }

    private static async Task CheckAsync(HttpResponseMessage response, CancellationToken token)
    {
        if (response.IsSuccessStatusCode) return;

        var code = "";
        if (response.Content.Headers.ContentType?.MediaType == "application/json")
        {
            try { code = (await response.Content.ReadFromJsonAsync(Json.ApiError, token))?.Code ?? ""; }
            catch (JsonException) { }
        }
        var retry = response.Headers.RetryAfter?.Delta ??
            response.Headers.RetryAfter?.Date - DateTimeOffset.UtcNow;
        throw new BrowserSyncApiException(response.StatusCode, code, retry);
    }

    private static string VaultPath(Guid vaultId, string suffix) => $"api/sync/v1/vaults/{vaultId:D}/{suffix}";

    internal sealed record Registration(string UserName, string Password);
    internal sealed record Login(string UserName, string Password, Guid DeviceId, string DeviceName);
    internal sealed record Csrf(string Token);
    internal sealed record ApiError(string Code);
    internal sealed record Upload(Guid? Epoch, OperationEnvelope[] Changes, bool Initialize);
    internal sealed record CursorUpdate(Guid Epoch, long Position);
}

public sealed class BrowserSyncApiException(HttpStatusCode status, string code, TimeSpan? retryAfter)
    : Exception($"Synchronization API returned HTTP {(int)status}.")
{
    public HttpStatusCode Status { get; } = status;
    public string Code { get; } = code;
    public TimeSpan? RetryAfter { get; } = retryAfter;
    public bool IsTemporary => (int)Status >= 500 || Status is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout;
}

[JsonSerializable(typeof(BrowserSession))]
[JsonSerializable(typeof(BrowserSyncApi.Registration))]
[JsonSerializable(typeof(BrowserSyncApi.Login))]
[JsonSerializable(typeof(BrowserSyncApi.Csrf))]
[JsonSerializable(typeof(BrowserSyncApi.ApiError))]
[JsonSerializable(typeof(BrowserSyncApi.Upload))]
[JsonSerializable(typeof(BrowserSyncApi.CursorUpdate))]
[JsonSerializable(typeof(DownloadPage))]
[JsonSerializable(typeof(UploadReceipt))]
[JsonSerializable(typeof(JournalSnapshot))]
[JsonSerializable(typeof(TaskItem))]
[JsonSerializable(typeof(TaskList))]
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
internal sealed partial class BrowserSyncJson : JsonSerializerContext;
