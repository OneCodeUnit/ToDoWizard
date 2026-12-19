using System.Text.Json;
using Microsoft.Playwright;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ToDoWizard.Web.E2E;

[TestClass, TestCategory("Browser")]
public sealed class IndexedDbTests
{
    [TestMethod]
    public async Task SurvivesBrowserRestart()
    {
        var chromium = (await TestHosts.Playwright.Value).Chromium;
        using var profile = new TestDirectory();
        SeededTask seed;
        await using (var context = await chromium.LaunchPersistentContextAsync(profile.Path))
        {
            var page = await OpenAsync(context);
            await ConnectAsync(page);
            seed = await SeedAsync(page);
            Assert.AreEqual(2, (await WriteAsync(page, "tasks", seed.Id, seed.Value)).GetProperty("value").GetInt32());
            Assert.IsTrue((await page.EvaluateAsync<JsonElement>("() => window.store.saveTheme('dark')")).GetProperty("value").GetBoolean());
        }

        await using (var context = await chromium.LaunchPersistentContextAsync(profile.Path))
        {
            var page = await OpenAsync(context);
            await ConnectAsync(page);
            var snapshot = await LoadAsync(page);
            Assert.AreEqual("dark", snapshot.GetProperty("theme").GetString());
            Assert.AreEqual(seed.ListId, snapshot.GetProperty("lists")[0].GetProperty("value").GetProperty("id").GetString());
            AssertJsonEqual(seed.Value, snapshot.GetProperty("tasks")[0].GetProperty("value"));
            CollectionAssert.AreEqual(new[] { 1, 2 }, (await OutboxAsync(page)).Select(row => row.GetProperty("revision").GetInt32()).ToArray());
        }
    }

    [TestMethod]
    public async Task FailedOutboxWriteRollsBackTaskAndRevision()
    {
        await using var browser = await (await TestHosts.Playwright.Value).Chromium.LaunchAsync();
        await using var context = await browser.NewContextAsync();
        var page = await OpenAsync(context);
        await ConnectAsync(page);
        var seed = await SeedAsync(page);
        var operationId = (await OutboxAsync(page))[0].GetProperty("id").GetString();

        Assert.AreEqual("Unavailable", await ErrorAsync(page, "tasks", seed.Id, seed.Value, operationId: operationId));
        Assert.AreEqual(0, (await LoadAsync(page)).GetProperty("tasks").GetArrayLength());
        Assert.HasCount(1, await OutboxAsync(page));
        Assert.AreEqual(2, (await WriteAsync(page, "tasks", seed.Id, seed.Value)).GetProperty("value").GetInt32());
    }

    [TestMethod]
    public async Task QuotaFailureIsReportedAndPersistenceDenialIsHarmless()
    {
        await using var browser = await (await TestHosts.Playwright.Value).Chromium.LaunchAsync();
        await using var context = await browser.NewContextAsync();
        var page = await OpenAsync(context);
        await ConnectAsync(page);
        var seed = await SeedAsync(page);
        await page.EvaluateAsync("""
            () => {
                const add = IDBObjectStore.prototype.add;
                IDBObjectStore.prototype.add = function (...args) {
                    if (this.name === 'outbox') throw new DOMException('Quota exceeded', 'QuotaExceededError');
                    return add.apply(this, args);
                };
                navigator.storage.persisted = async () => false;
                navigator.storage.persist = async () => false;
            }
            """);

        Assert.AreEqual("QuotaExceeded", await ErrorAsync(page, "tasks", seed.Id, seed.Value));
        Assert.AreEqual(0, (await LoadAsync(page)).GetProperty("tasks").GetArrayLength());
        Assert.HasCount(1, await OutboxAsync(page));
        Assert.IsFalse((await page.EvaluateAsync<JsonElement>("() => window.store.requestPersistence()")).GetProperty("value").GetBoolean());
    }

    [TestMethod]
    public async Task TwoTabsNotifyAndRejectStaleUpdates()
    {
        await using var browser = await (await TestHosts.Playwright.Value).Chromium.LaunchAsync();
        await using var context = await browser.NewContextAsync();
        var first = await OpenAsync(context);
        var second = await OpenAsync(context);
        await ConnectAsync(first);
        await ConnectAsync(second);
        var seed = await SeedAsync(first);
        var revision = (await WriteAsync(first, "tasks", seed.Id, seed.Value)).GetProperty("value").GetInt32();
        await second.WaitForFunctionAsync("() => window.notifications.includes(false)");
        Assert.AreEqual(revision, (await LoadAsync(second)).GetProperty("tasks")[0].GetProperty("revision").GetInt32());
        await second.EvaluateAsync("() => { window.notifications.length = 0; }");

        var changed = TaskValue(seed.Id, seed.ListId, "Новые книги");
        Assert.AreEqual(3, (await WriteAsync(first, "tasks", seed.Id, changed, revision)).GetProperty("value").GetInt32());
        await second.WaitForFunctionAsync("() => window.notifications.includes(false)");
        Assert.AreEqual("Conflict", await ErrorAsync(second, "tasks", seed.Id, TaskValue(seed.Id, seed.ListId, "Старый ввод"), revision));
        Assert.AreEqual("ListNotEmpty", await ErrorAsync(first, "lists", seed.ListId, null, 1));
        Assert.AreEqual("ListMissing", await ErrorAsync(first, "tasks", seed.Id, TaskValue(seed.Id, Guid.NewGuid().ToString(), "Новые книги"), 3));
        AssertJsonEqual(changed, (await LoadAsync(second)).GetProperty("tasks")[0].GetProperty("value"));
        AssertJsonEqual(seed.Value, (await OutboxAsync(first))[^1].GetProperty("before"));
        Assert.AreEqual(4, (await WriteAsync(first, "tasks", seed.Id, null, 3)).GetProperty("value").GetInt32());
        Assert.AreEqual(5, (await WriteAsync(first, "lists", seed.ListId, null, 1)).GetProperty("value").GetInt32());
        Assert.AreEqual(0, (await LoadAsync(second)).GetProperty("lists").GetArrayLength());
    }

    [TestMethod]
    public async Task SchemaUpgradePreservesV1DataAndClosesOldConnections()
    {
        await using var browser = await (await TestHosts.Playwright.Value).Chromium.LaunchAsync();
        await using var context = await browser.NewContextAsync();
        var page = await OpenAsync(context);
        await page.EvaluateAsync("""
            () => new Promise((resolve, reject) => {
                const open = indexedDB.open('ToDoWizard', 1);
                open.onerror = () => reject(open.error);
                open.onupgradeneeded = () => {
                    const db = open.result;
                    for (const store of ['lists', 'tasks', 'outbox', 'appliedOperations']) {
                        db.createObjectStore(store, { keyPath: 'id' });
                    }
                    db.createObjectStore('settings');
                    db.createObjectStore('syncState');
                    open.transaction.objectStore('lists').put({ id: 'list', value: { id: 'list' }, revision: 1 });
                    open.transaction.objectStore('tasks').put({ id: 'task', value: { id: 'task', listId: 'list' }, revision: 2 });
                    open.transaction.objectStore('syncState').put(2, 'localRevision');
                };
                open.onsuccess = () => { open.result.close(); resolve(); };
            })
            """);
        await ConnectAsync(page);
        Assert.AreEqual("task", (await LoadAsync(page)).GetProperty("tasks")[0].GetProperty("value").GetProperty("id").GetString());
        Assert.AreEqual("ListNotEmpty", await ErrorAsync(page, "lists", "list", null, 1));

        await page.EvaluateAsync("""
            () => new Promise((resolve, reject) => {
                const request = indexedDB.open('ToDoWizard', 5);
                request.onerror = () => reject(request.error);
                request.onsuccess = () => { request.result.close(); resolve(); };
            })
            """);
        await page.WaitForFunctionAsync("() => window.notifications.includes(true)");
        Assert.AreEqual("UpgradeRequired", (await page.EvaluateAsync<JsonElement>("() => window.store.load()")).GetProperty("error").GetString());
    }

    private static async Task<IPage> OpenAsync(IBrowserContext context)
    {
        var page = await context.NewPageAsync();
        await page.RouteAsync("**/storage-test", route => route.FulfillAsync(new()
        {
            ContentType = "text/html",
            Body = "<title>Storage test</title>",
        }));
        await page.GotoAsync($"{await TestHosts.DevUrlAsync()}/storage-test");
        return page;
    }

    private static Task ConnectAsync(IPage page) => page.EvaluateAsync("""
        async () => {
            const module = await import('/_content/ToDoWizard.Infrastructure.Browser/task-store.js');
            window.notifications = [];
            window.store = await module.openTaskStore({
                invokeMethodAsync: async (_, upgrade) => { window.notifications.push(upgrade); },
            });
        }
        """);

    private static Task<JsonElement> WriteAsync(IPage page, string store, string id, JsonElement? value,
        int? revision = null, string? operationId = null) =>
        page.EvaluateAsync<JsonElement>(
            "([store, id, value, revision, operationId]) => window.store.write(store, id, JSON.parse(value), revision, operationId)",
            new object?[] { store, id, value?.GetRawText() ?? "null", revision, operationId ?? Guid.NewGuid().ToString() });

    private static async Task<string?> ErrorAsync(IPage page, string store, string id, JsonElement? value,
        int? revision = null, string? operationId = null) =>
        (await WriteAsync(page, store, id, value, revision, operationId)).GetProperty("error").GetString();

    private static async Task<JsonElement> LoadAsync(IPage page)
    {
        var json = await page.EvaluateAsync<string>("async () => JSON.stringify(await window.store.load())");
        return JsonSerializer.Deserialize<JsonElement>(json).GetProperty("value");
    }

    private static async Task<JsonElement[]> OutboxAsync(IPage page)
    {
        var json = await page.EvaluateAsync<string>("""
            () => new Promise((resolve, reject) => {
                const open = indexedDB.open('ToDoWizard');
                open.onerror = () => reject(open.error);
                open.onsuccess = () => {
                    const db = open.result;
                    const tx = db.transaction('outbox');
                    const records = tx.objectStore('outbox').index('byRevision').getAll();
                    tx.oncomplete = () => { db.close(); resolve(JSON.stringify(records.result)); };
                    tx.onabort = () => { db.close(); reject(tx.error); };
                };
            })
            """);
        return JsonSerializer.Deserialize<JsonElement[]>(json)!;
    }

    private static void AssertJsonEqual(JsonElement expected, JsonElement actual) =>
        Assert.IsTrue(JsonElement.DeepEquals(expected, actual), $"Expected {expected}, received {actual}.");

    private static async Task<SeededTask> SeedAsync(IPage page)
    {
        var listId = Guid.NewGuid().ToString();
        var id = Guid.NewGuid().ToString();
        var list = JsonSerializer.SerializeToElement(new { id = listId, name = "Дом" });
        Assert.AreEqual(1, (await WriteAsync(page, "lists", listId, list)).GetProperty("value").GetInt32());
        return new SeededTask(listId, id, TaskValue(id, listId, "Книги"));
    }

    private static JsonElement TaskValue(string id, string listId, string title) =>
        JsonSerializer.SerializeToElement(new { id, listId, title, due = new { date = "2026-11-21" } });

    private sealed record SeededTask(string ListId, string Id, JsonElement Value);
}
