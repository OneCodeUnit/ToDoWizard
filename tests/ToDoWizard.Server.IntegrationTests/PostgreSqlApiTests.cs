using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Npgsql;
using ToDoWizard.Cryptography;
using ToDoWizard.Sync;

namespace ToDoWizard.Server.IntegrationTests;

[TestClass]
public sealed class PostgreSqlApiTests
{
    private const string Password = "Only-for-this-test-78!";
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
    {
        Converters = { new DecimalInt64Converter() },
    };

    private readonly CaptureLog logs = new();
    private WebApplicationFactory<Program>? factory;
    private string? adminConnection;
    private string? schema;
    private string testConnection = "";

    [TestInitialize]
    public async Task InitializeAsync()
    {
        adminConnection = Environment.GetEnvironmentVariable("TDW_TEST_POSTGRES");
        if (string.IsNullOrWhiteSpace(adminConnection))
        {
            Assert.Inconclusive("Set TDW_TEST_POSTGRES to run against PostgreSQL.");
            return;
        }

        var name = $"tdw_{Guid.NewGuid():N}";
        await using var connection = new NpgsqlConnection(adminConnection);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"CREATE SCHEMA {name}", connection);
        await command.ExecuteNonQueryAsync();
        schema = name;
        testConnection = new NpgsqlConnectionStringBuilder(adminConnection) { SearchPath = schema, Pooling = false }.ConnectionString;

        factory = CreateFactory(registration: true);
        await using var scope = factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ServerDb>().Database.MigrateAsync();
    }

    [TestCleanup]
    public async Task CleanupAsync()
    {
        if (factory is not null) await factory.DisposeAsync();
        if (schema is null) return;

        await using var connection = new NpgsqlConnection(adminConnection);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"DROP SCHEMA {schema} CASCADE", connection);
        await command.ExecuteNonQueryAsync();
    }

    [TestMethod]
    public async Task RegistrationToggleAuthenticationAndCsrfAreEnforced()
    {
        using var anonymous = CreateClient(factory!);
        using var absent = await anonymous.GetAsync("/api/auth/session");
        Assert.AreEqual(HttpStatusCode.Unauthorized, absent.StatusCode);
        Assert.AreEqual("nosniff", absent.Headers.GetValues("X-Content-Type-Options").Single());
        StringAssert.Contains(absent.Headers.GetValues("Content-Security-Policy").Single(), "frame-ancestors 'none'");
        await ExpectError(await anonymous.PostAsJsonAsync("/api/auth/register", new { userName = "owner", password = Password }),
            HttpStatusCode.BadRequest, "invalid_csrf");
        await ExpectError(await anonymous.GetAsync("http://localhost/api/auth/csrf"), HttpStatusCode.BadRequest, "https_required");

        using var owner = await RegisterAsync("owner");
        var session = await owner.Client.GetFromJsonAsync<LoginResponse>("/api/auth/session", Wire);
        Assert.AreEqual(owner.Vault, session!.VaultId);
        using var staleCookie = CreateClient(factory!, handleCookies: false);
        staleCookie.DefaultRequestHeaders.Add("Cookie", owner.SessionCookie);
        Assert.AreEqual(HttpStatusCode.OK, (await staleCookie.GetAsync("/api/auth/session")).StatusCode);

        using var closed = CreateFactory(registration: false);
        using var closedClient = CreateClient(closed);
        await ExpectError(await SendAsync(closedClient, HttpMethod.Post, "/api/auth/register",
            new { userName = "later", password = Password }), HttpStatusCode.Forbidden, "registration_closed");

        Assert.AreEqual(HttpStatusCode.NoContent,
            (await SendAsync(owner.Client, HttpMethod.Post, "/api/auth/logout", new { })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await staleCookie.GetAsync("/api/auth/session")).StatusCode);
    }

    [TestMethod]
    public async Task AuthenticationRejectsInvalidNamesAndOversizedBodies()
    {
        using var client = CreateClient(factory!);
        await ExpectError(await SendAsync(client, HttpMethod.Post, "/api/auth/login",
            new { userName = "bad\0name", password = Password, deviceId = Guid.NewGuid(), deviceName = "test" }),
            HttpStatusCode.BadRequest, "invalid_request");
        using var large = new StringContent(new string(' ', 8193), Encoding.UTF8, "application/json");
        await ExpectError(await client.PostAsync("/api/auth/register", large),
            HttpStatusCode.RequestEntityTooLarge, "payload_too_large");
    }

    [TestMethod]
    public async Task IsolationAndRevocationApplyToEveryVaultOperation()
    {
        using var owner = await RegisterAsync("owner");
        using var second = await LoginAsync("owner");
        using var outsider = await RegisterAsync("outsider");
        var fake = Envelope(owner.Vault, outsider.Device);

        await ExpectError(await outsider.Client.GetAsync(PathFor(owner.Vault, "changes")), HttpStatusCode.NotFound, "vault_not_found");
        await ExpectError(await PostChangesAsync(outsider, owner.Vault, null, fake), HttpStatusCode.NotFound, "vault_not_found");
        await ExpectError(await outsider.Client.GetAsync(PathFor(owner.Vault, "snapshots/latest")), HttpStatusCode.NotFound, "vault_not_found");
        await ExpectError(await SendAsync(outsider.Client, HttpMethod.Delete, $"/api/devices/{second.Device}", null),
            HttpStatusCode.NotFound, "device_not_found");

        Assert.AreEqual(HttpStatusCode.NoContent,
            (await SendAsync(owner.Client, HttpMethod.Delete, $"/api/devices/{second.Device}", null)).StatusCode);
        await ExpectError(await second.Client.GetAsync(PathFor(owner.Vault, "changes")), HttpStatusCode.Unauthorized, "unauthorized");
        using var revoked = CreateClient(factory!);
        await ExpectError(await SendAsync(revoked, HttpMethod.Post, "/api/auth/login",
            new { userName = "owner", password = Password, deviceId = second.Device, deviceName = "Revoked" }),
            HttpStatusCode.Forbidden, "device_revoked");
    }

    [TestMethod]
    public async Task PostgreSqlStoresOnlyCiphertextAndRetriesReturnTheOriginalPosition()
    {
        using var owner = await RegisterAsync("owner");
        using var setup = PendingVaultSetup.Begin(owner.Vault);
        var recovery = setup.GetRecoveryCode();
        using var key = setup.ConfirmSaved(recovery);
        const string privateTitle = "Local fixture title";
        var operation = new SyncOperation(Guid.NewGuid(), new LogicalVersion(1, owner.Device),
            new EntityMutation(EntityKind.Task, Guid.NewGuid(), Task: new TaskPatch(Title: privateTitle)));
        var cipher = new OperationCipher(new NativeOperationAead());
        var envelope = await cipher.SealAsync(key, operation);

        var first = await ReadJsonAsync<UploadReceipt>(await PostChangesAsync(owner, owner.Vault, null, envelope));
        var repeat = await ReadJsonAsync<UploadReceipt>(await PostChangesAsync(owner, owner.Vault, first.Epoch, envelope, envelope));
        CollectionAssert.AreEqual(first.Operations.ToArray(), repeat.Operations.ToArray());
        var page = await ReadJsonAsync<DownloadPage>(await owner.Client.GetAsync(PathFor(owner.Vault, "changes")));
        Assert.AreEqual(1L, page.Head);
        Assert.AreEqual(operation, await cipher.OpenAsync(key, page.Entries.Single().Envelope));

        await using var db = new NpgsqlConnection(testConnection);
        await db.OpenAsync();
        await using var sql = new NpgsqlCommand("""SELECT "Ciphertext" FROM "Changes" """, db);
        CollectionAssert.AreEqual(envelope.Ciphertext.ToArray(), (byte[])(await sql.ExecuteScalarAsync())!);
        var captured = string.Join('\n', logs.Messages);
        Assert.DoesNotContain(privateTitle, captured);
        Assert.DoesNotContain(recovery, captured);
        Assert.DoesNotContain(Password, captured);
    }

    [TestMethod]
    public async Task InitialEnvelopeIsReservedOnceAndCanBeRetried()
    {
        using var owner = await RegisterAsync("owner");
        using var second = await LoginAsync("owner");
        var path = PathFor(owner.Vault, "changes");
        var firstEnvelope = Envelope(owner.Vault, owner.Device);
        var secondEnvelope = Envelope(owner.Vault, second.Device);
        var first = new { initialize = true, changes = new[] { firstEnvelope } };
        var secondAttempt = new { initialize = true, changes = new[] { secondEnvelope } };
        var responses = await Task.WhenAll(owner.Client.PostAsJsonAsync(path, first, Wire),
            second.Client.PostAsJsonAsync(path, secondAttempt, Wire));
        var firstWon = responses[0].IsSuccessStatusCode;
        var receipt = await ReadJsonAsync<UploadReceipt>(responses[firstWon ? 0 : 1]);
        await ExpectError(responses[firstWon ? 1 : 0], HttpStatusCode.Conflict, "vault_initialized");
        var winner = firstWon ? owner : second;
        var repeated = await ReadJsonAsync<UploadReceipt>(
            await winner.Client.PostAsJsonAsync(path, firstWon ? first : secondAttempt, Wire));
        CollectionAssert.AreEqual(receipt.Operations.ToArray(), repeated.Operations.ToArray());
        var page = await ReadJsonAsync<DownloadPage>(await owner.Client.GetAsync(path));
        Assert.AreEqual(1L, page.Head);
    }

    [TestMethod]
    public async Task ConcurrentCommitsAndFailedBatchLeaveNoCursorGap()
    {
        using var owner = await RegisterAsync("owner");
        using var second = await LoginAsync("owner");
        var initial = await ReadJsonAsync<DownloadPage>(await owner.Client.GetAsync(PathFor(owner.Vault, "changes")));
        var uploads = Enumerable.Range(0, 16).Select(index =>
        {
            var client = index % 2 == 0 ? owner : second;
            return PostChangesAsync(client, owner.Vault, initial.Epoch, Envelope(owner.Vault, client.Device));
        }).ToArray();
        var receipts = await Task.WhenAll((await Task.WhenAll(uploads)).Select(ReadJsonAsync<UploadReceipt>));
        CollectionAssert.AreEqual(Enumerable.Range(1, 16).Select(n => (long)n).ToArray(),
            receipts.Select(receipt => receipt.Operations.Single().Position).Order().ToArray());

        var firstPage = await ReadJsonAsync<DownloadPage>(await owner.Client.GetAsync(
            PathFor(owner.Vault, $"changes?epoch={initial.Epoch:D}&after=0&limit=5")));
        var collision = firstPage.Entries.First().Envelope;
        var writer = collision.DeviceId == owner.Device ? owner : second;
        await ExpectError(await PostChangesAsync(writer, owner.Vault, initial.Epoch, Envelope(owner.Vault, writer.Device),
            collision with { Ciphertext = collision.Ciphertext.SetItem(0, 99) }), HttpStatusCode.Conflict, "operation_conflict");

        // A database constraint rejects the second insert after the first reaches PostgreSQL.
        var rejected = Envelope(owner.Vault, owner.Device);
        await using var connection = new NpgsqlConnection(testConnection);
        await connection.OpenAsync();
        await using var constraint = new NpgsqlCommand($"""
            ALTER TABLE "Changes" ADD CONSTRAINT "RejectTestOperation" CHECK ("OperationId" <> '{rejected.OperationId:D}'::uuid)
            """, connection);
        await constraint.ExecuteNonQueryAsync();
        await ExpectError(await PostChangesAsync(owner, owner.Vault, initial.Epoch, Envelope(owner.Vault, owner.Device), rejected),
            HttpStatusCode.InternalServerError, "server_error");

        var committed = await ReadJsonAsync<UploadReceipt>(await PostChangesAsync(owner, owner.Vault, initial.Epoch,
            Envelope(owner.Vault, owner.Device)));
        Assert.AreEqual(17L, committed.Operations.Single().Position);
        var tail = await ReadJsonAsync<DownloadPage>(await owner.Client.GetAsync(
            PathFor(owner.Vault, $"changes?epoch={initial.Epoch:D}&after=5")));
        CollectionAssert.AreEqual(Enumerable.Range(6, 12).Select(n => (long)n).ToArray(), tail.Entries.Select(item => item.Position).ToArray());
    }

    [TestMethod]
    public async Task SnapshotsAndAcknowledgedDeviceCursorAreBoundToTheVaultAndEpoch()
    {
        using var owner = await RegisterAsync("owner");
        var receipt = await ReadJsonAsync<UploadReceipt>(await PostChangesAsync(owner, owner.Vault, null, Envelope(owner.Vault, owner.Device)));
        var snapshot = new { epoch = receipt.Epoch, position = "1", envelope = Envelope(owner.Vault, owner.Device) };
        var route = PathFor(owner.Vault, "snapshots");
        Assert.AreEqual(HttpStatusCode.Created, (await SendAsync(owner.Client, HttpMethod.Post, route, snapshot)).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await SendAsync(owner.Client, HttpMethod.Post, route, snapshot)).StatusCode);
        var latest = await ReadJsonAsync<JsonElement>(await owner.Client.GetAsync(route + "/latest"));
        Assert.AreEqual("1", latest.GetProperty("position").GetString());
        Assert.AreEqual(snapshot.envelope.OperationId, latest.GetProperty("envelope").GetProperty("operationId").GetGuid());

        var cursorPath = PathFor(owner.Vault, "cursor");
        Assert.AreEqual(HttpStatusCode.NoContent, (await SendAsync(owner.Client, HttpMethod.Put, cursorPath,
            new { epoch = receipt.Epoch, position = "1" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.NoContent, (await SendAsync(owner.Client, HttpMethod.Put, cursorPath,
            new { epoch = receipt.Epoch, position = "0" })).StatusCode);
        await using var db = new NpgsqlConnection(testConnection);
        await db.OpenAsync();
        await using var sql = new NpgsqlCommand("""SELECT "Position" FROM "DeviceSyncState" """, db);
        Assert.AreEqual(1L, await sql.ExecuteScalarAsync());
        await ExpectError(await SendAsync(owner.Client, HttpMethod.Put, cursorPath, new { epoch = Guid.NewGuid(), position = "1" }),
            HttpStatusCode.Conflict, "journal_changed");
    }

    [TestMethod]
    public async Task VersionedSnapshotsRequireAcknowledgementAndKeepTheJournal()
    {
        using var owner = await RegisterAsync("owner");
        var change = Envelope(owner.Vault, owner.Device);
        var receipt = await ReadJsonAsync<UploadReceipt>(await PostChangesAsync(owner, owner.Vault, null, change));
        var path = PathFor(owner.Vault, "snapshots");
        var envelope = new SnapshotEnvelope(1, owner.Vault, Guid.NewGuid(), owner.Device, 1, [.. new byte[12]],
            [.. new byte[SyncProtocol.MaxBodyBytes]]);
        var snapshot = new JournalSnapshot(receipt.Epoch, 1, envelope, SnapshotProtocol.FormatVersion);
        await ExpectError(await SendAsync(owner.Client, HttpMethod.Post, path, snapshot), HttpStatusCode.Conflict,
            "snapshot_cursor_not_acknowledged");
        Assert.AreEqual(HttpStatusCode.NoContent, (await SendAsync(owner.Client, HttpMethod.Put,
            PathFor(owner.Vault, "cursor"), new { epoch = receipt.Epoch, position = "1" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.Created, (await SendAsync(owner.Client, HttpMethod.Post, path, snapshot)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NoContent, (await SendAsync(owner.Client, HttpMethod.Post, path, snapshot)).StatusCode);
        using var giant = new StringContent(new string(' ', SnapshotProtocol.MaxRequestBytes + 1), Encoding.UTF8, "application/json");
        await ExpectError(await owner.Client.PostAsync(path, giant), HttpStatusCode.RequestEntityTooLarge, "payload_too_large");
        var latest = await ReadJsonAsync<JournalSnapshot>(await owner.Client.GetAsync(path + "/latest?formatVersion=1"));
        Assert.AreEqual(envelope.OperationId, latest.Envelope.OperationId);
        Assert.AreEqual(envelope.Ciphertext.Length, latest.Envelope.Ciphertext.Length);
        var journal = await ReadJsonAsync<DownloadPage>(await owner.Client.GetAsync(PathFor(owner.Vault, "changes")));
        Assert.AreEqual(change.OperationId, journal.Entries.Single().Envelope.OperationId);
    }

    [TestMethod]
    public async Task CustomPostgresBackupRestoresSnapshotsCursorsAndContinuesTheJournal()
    {
        var container = Environment.GetEnvironmentVariable("TDW_TEST_PG_CONTAINER");
        if (string.IsNullOrWhiteSpace(container))
        {
            Assert.Inconclusive("Set TDW_TEST_PG_CONTAINER to the ID of the disposable PostgreSQL test container.");
            return;
        }

        using var owner = await RegisterAsync("backup-owner");
        var operations = new[] { Envelope(owner.Vault, owner.Device), Envelope(owner.Vault, owner.Device) };
        var receipt = await ReadJsonAsync<UploadReceipt>(await PostChangesAsync(owner, owner.Vault, null, operations));
        Assert.AreEqual(HttpStatusCode.NoContent, (await SendAsync(owner.Client, HttpMethod.Put,
            PathFor(owner.Vault, "cursor"), new { epoch = receipt.Epoch, position = "2" })).StatusCode);
        var snapshot = new JournalSnapshot(receipt.Epoch, 2, new SnapshotEnvelope(1, owner.Vault, Guid.NewGuid(),
            owner.Device, 1, [.. new byte[12]], [.. new byte[17]]), SnapshotProtocol.FormatVersion);
        Assert.AreEqual(HttpStatusCode.Created, (await SendAsync(owner.Client, HttpMethod.Post,
            PathFor(owner.Vault, "snapshots"), snapshot)).StatusCode);

        var connection = new NpgsqlConnectionStringBuilder(adminConnection);
        var source = connection.Database!;
        var user = connection.Username!;
        var restored = $"tdw_restore_{Guid.NewGuid():N}";
        await RunPostgresToolAsync(container, ["createdb", "-U", user, "--", restored]);
        try
        {
            using var archive = new MemoryStream();
            await RunPostgresToolAsync(container, ["pg_dump", "-U", user, "--format=custom", "--schema", schema!, "--", source],
                output: archive);
            archive.Position = 0;
            await RunPostgresToolAsync(container, ["pg_restore", "-U", user, "--single-transaction", "--exit-on-error",
                "--no-owner", "--no-privileges", "--dbname", restored], input: archive);

            connection.Database = restored;
            connection.SearchPath = schema;
            connection.Pooling = false;
            await using var rehosted = CreateFactory(registration: false, connection.ConnectionString);
            using var client = CreateClient(rehosted);
            Assert.AreEqual(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);
            Assert.AreEqual(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Post, "/api/auth/login",
                new { userName = "backup-owner", password = Password, deviceId = owner.Device, deviceName = "Restored" })).StatusCode);
            var latest = await ReadJsonAsync<JournalSnapshot>(await client.GetAsync(
                PathFor(owner.Vault, $"snapshots/latest?epoch={receipt.Epoch:D}&formatVersion=1")));
            Assert.AreEqual(snapshot.Envelope.OperationId, latest.Envelope.OperationId);
            Assert.AreEqual(2L, latest.Position);
            await using var db = new NpgsqlConnection(connection.ConnectionString);
            await db.OpenAsync();
            await using var cursor = new NpgsqlCommand("""SELECT "Position" FROM "DeviceSyncState" """, db);
            Assert.AreEqual(2L, await cursor.ExecuteScalarAsync());
            var next = Envelope(owner.Vault, owner.Device);
            var path = PathFor(owner.Vault, "changes");
            var appended = await ReadJsonAsync<UploadReceipt>(await SendAsync(client, HttpMethod.Post, path,
                new { epoch = receipt.Epoch, changes = new[] { next } }));
            Assert.AreEqual(3L, appended.Operations.Single().Position);
            var tail = await ReadJsonAsync<DownloadPage>(await client.GetAsync(path + $"?epoch={receipt.Epoch:D}&after=2"));
            Assert.AreEqual(next.OperationId, tail.Entries.Single().Envelope.OperationId);
        }
        finally
        {
            await RunPostgresToolAsync(container, ["dropdb", "-U", user, "--", restored]);
        }
    }

    [TestMethod]
    public async Task InvalidEnvelopesAndOversizedRequestsAreRejected()
    {
        using var owner = await RegisterAsync("owner");
        var envelope = Envelope(owner.Vault, owner.Device);
        await ExpectError(await PostChangesAsync(owner, owner.Vault, null, envelope with { ProtocolVersion = 2 }),
            HttpStatusCode.BadRequest, "unsupported_protocol");
        await ExpectError(await PostChangesAsync(owner, owner.Vault, null, envelope with { Nonce = [1] }),
            HttpStatusCode.BadRequest, "invalid_request");
        await ExpectError(await PostChangesAsync(owner, owner.Vault, null, envelope with { DeviceId = Guid.NewGuid() }),
            HttpStatusCode.BadRequest, "invalid_request");
        using var large = new StringContent(new string(' ', SyncProtocol.MaxBodyBytes + 1), Encoding.UTF8, "application/json");
        await ExpectError(await owner.Client.PostAsync(PathFor(owner.Vault, "changes"), large),
            HttpStatusCode.RequestEntityTooLarge, "payload_too_large");
        await ExpectError(await SendAsync(owner.Client, HttpMethod.Post, PathFor(owner.Vault, "changes"), new { changes = new object?[] { null } }),
            HttpStatusCode.BadRequest, "invalid_request");
        var page = await ReadJsonAsync<DownloadPage>(await owner.Client.GetAsync(PathFor(owner.Vault, "changes")));
        Assert.AreEqual(0L, page.Head);
        Assert.AreEqual(HttpStatusCode.OK, (await owner.Client.GetAsync("/health/ready")).StatusCode);
    }

    private static async Task RunPostgresToolAsync(string container, string[] arguments, Stream? input = null, Stream? output = null)
    {
        var startInfo = new ProcessStartInfo("docker")
        {
            RedirectStandardInput = input is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in new[] { "exec", "-i", container }.Concat(arguments))
        {
            startInfo.ArgumentList.Add(argument);
        }
        using var process = Process.Start(startInfo)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        var stdout = process.StandardOutput.BaseStream.CopyToAsync(output ?? Stream.Null, timeout.Token);
        try
        {
            if (input is not null)
            {
                await input.CopyToAsync(process.StandardInput.BaseStream, timeout.Token);
                process.StandardInput.Close();
            }
            await Task.WhenAll(stdout, stderr, process.WaitForExitAsync(timeout.Token));
            Assert.AreEqual(0, process.ExitCode, await stderr);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }

    private WebApplicationFactory<Program> CreateFactory(bool registration, string? restoredConnection = null) =>
        new WebApplicationFactory<Program>()
        .WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:PostgreSql", restoredConnection ?? testConnection);
            builder.UseSetting("Registration:Enabled", registration.ToString());
            builder.ConfigureServices(services => services.AddDataProtection().UseEphemeralDataProtectionProvider());
            builder.ConfigureLogging(logging => logging.AddProvider(logs));
        });

    private static HttpClient CreateClient(WebApplicationFactory<Program> app, bool handleCookies = true) => app.CreateClient(new()
    {
        BaseAddress = new Uri("https://localhost"),
        AllowAutoRedirect = false,
        HandleCookies = handleCookies,
    });

    private async Task<TestDevice> RegisterAsync(string userName)
    {
        using var anonymous = CreateClient(factory!);
        using var response = await SendAsync(anonymous, HttpMethod.Post, "/api/auth/register", new { userName, password = Password });
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode, await response.Content.ReadAsStringAsync());
        return await LoginAsync(userName);
    }

    private async Task<TestDevice> LoginAsync(string userName)
    {
        var client = CreateClient(factory!);
        using var response = await SendAsync(client, HttpMethod.Post, "/api/auth/login",
            new { userName, password = Password, deviceId = Guid.NewGuid(), deviceName = "Test device" });
        var signedIn = await ReadJsonAsync<LoginResponse>(response);
        var sessionCookie = response.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith("__Host-TDW.Session=", StringComparison.Ordinal));
        var token = await client.GetFromJsonAsync<CsrfResponse>("/api/auth/csrf", Wire);
        client.DefaultRequestHeaders.Add("X-CSRF-Token", token!.Token);
        return new TestDevice(client, signedIn.VaultId, signedIn.DeviceId, sessionCookie.Split(';')[0]);
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string path, object? body)
    {
        using var request = new HttpRequestMessage(method, path);
        if (!client.DefaultRequestHeaders.Contains("X-CSRF-Token"))
        {
            var csrf = await client.GetFromJsonAsync<CsrfResponse>("/api/auth/csrf", Wire);
            request.Headers.Add("X-CSRF-Token", csrf!.Token);
        }
        if (body is not null) request.Content = JsonContent.Create(body, options: Wire);
        return await client.SendAsync(request);
    }

    private static Task<HttpResponseMessage> PostChangesAsync(TestDevice device, Guid vault, Guid? epoch, params OperationEnvelope[] changes) =>
        device.Client.PostAsJsonAsync(PathFor(vault, "changes"), new { epoch, changes }, Wire);

    private static async Task<T> ReadJsonAsync<T>(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.IsTrue(response.IsSuccessStatusCode, $"{response.StatusCode}: {body}");
        return JsonSerializer.Deserialize<T>(body, Wire)!;
    }

    private static async Task ExpectError(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.AreEqual(status, response.StatusCode, await response.Content.ReadAsStringAsync());
        Assert.AreEqual(code, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
    }

    private static string PathFor(Guid vault, string suffix) => $"/api/sync/v1/vaults/{vault:D}/{suffix}";

    private static OperationEnvelope Envelope(Guid vault, Guid device) => new(1, vault, Guid.NewGuid(), device, 1,
        [.. new byte[12]], [.. new byte[17]]);

    private sealed record CsrfResponse(string Token);
    private sealed record LoginResponse(Guid VaultId, Guid DeviceId);
    private sealed record TestDevice(HttpClient Client, Guid Vault, Guid Device, string SessionCookie) : IDisposable
    {
        public void Dispose() => Client.Dispose();
    }

    private sealed class CaptureLog : ILoggerProvider
    {
        public ConcurrentQueue<string> Messages { get; } = new();
        public ILogger CreateLogger(string categoryName) => new Sink(Messages);
        public void Dispose() { }

        private sealed class Sink(ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter) => messages.Enqueue(formatter(state, exception));
        }
    }
}
