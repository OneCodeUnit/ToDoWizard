using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static Microsoft.Playwright.Assertions;

namespace ToDoWizard.Web.E2E;

[TestClass, TestCategory("Browser"), DoNotParallelize]
public sealed class BrowserSyncTests
{
    private const float SyncTimeout = 25_000;
    private const string ChangesRoute = "**/api/sync/v1/vaults/*/changes";

    [TestMethod]
    public async Task TwoProfilesRecoverMergeRetryAndDelete()
    {
        using var host = await SyncTestHost.StartAsync();
        await using var browser = await LaunchAsync(host);
        await using var first = await browser.NewContextAsync(new() { IgnoreHTTPSErrors = true });
        await using var second = await browser.NewContextAsync();
        var a = await OpenAsync(first, host);
        var b = await OpenAsync(second, host);
        var username = $"browser-{Guid.NewGuid():N}";
        await AddListAsync(a, "Работа");
        await Expect(a.GetByText("Офлайн-запуск готов", new() { Exact = true })).ToBeVisibleAsync(new() { Timeout = 20_000 });
        await first.SetOfflineAsync(true);
        await AddTaskAsync(a, "До снимка", "Первая заметка");
        await first.SetOfflineAsync(false);

        var panel = await SettingsAsync(a);
        await LoginAsync(panel, username, register: true);
        var code = await PrepareKeyAsync(panel, copyGuestTasks: true);
        var initial = await a.RunAndWaitForResponseAsync(
            () => panel.Button("Подтвердить и подключить").ClickAsync(),
            response => response.Url.EndsWith("/snapshots", StringComparison.Ordinal) && response.Request.Method == "POST",
            new() { Timeout = SyncTimeout });
        Assert.AreEqual(201, initial.Status);
        using var initialBody = JsonDocument.Parse(initial.Request.PostData!);
        var checkpoint = initialBody.RootElement.GetProperty("position").GetString();
        await SyncedAsync(a);
        await AllTasksAsync(a);
        await TaskDetails(a, "До снимка").ClickAsync();
        await a.GetByLabel("Название задачи").FillAsync("Черновик");
        await a.Button("Сохранить задачу").ClickAsync();
        await Expect(TaskDetails(a, "Черновик")).ToBeVisibleAsync();
        await SyncedAsync(a);

        var reads = new ConcurrentQueue<string>();
        b.Request += (_, request) => { if (request.Method == "GET") reads.Enqueue(request.Url); };
        panel = await SettingsAsync(b);
        await LoginAsync(panel, username);
        await UnlockAsync(panel, "TDW1-wrong");
        await Expect(panel.GetByRole(AriaRole.Alert)).ToHaveTextAsync("Не удалось подтвердить ключ восстановления.");
        await UnlockAsync(panel, code);
        await SyncedAsync(b);
        await AllTasksAsync(a);
        await AllTasksAsync(b);
        await Expect(TaskDetails(b, "Черновик")).ToBeVisibleAsync();
        Assert.IsTrue(reads.Any(url => url.Contains("snapshots/latest?formatVersion=1", StringComparison.Ordinal)));
        Assert.IsTrue(reads.Any(url => url.Contains($"changes?after={checkpoint}&limit=100", StringComparison.Ordinal)));
        Assert.IsFalse(reads.Any(url => url.Contains("changes?after=0&limit=100", StringComparison.Ordinal)));

        await first.SetOfflineAsync(true);
        await second.SetOfflineAsync(true);
        await TaskDetails(a, "Черновик").ClickAsync();
        await a.GetByLabel("Название задачи").FillAsync("Итог");
        await a.Button("Сохранить задачу").ClickAsync();
        await Expect(TaskDetails(a, "Итог")).ToBeVisibleAsync();
        await TaskDetails(b, "Черновик").ClickAsync();
        await b.GetByLabel("Заметка").FillAsync("Из второго профиля");
        await b.Button("Сохранить задачу").ClickAsync();
        await Expect(TaskDetails(b, "Черновик")).ToContainTextAsync("Из второго профиля");
        await Expect(Status(b, "Ожидает отправки")).ToBeVisibleAsync();
        await second.SetOfflineAsync(false);
        await SyncedAsync(b);
        var previousCursor = await JournalCursorAsync(b);
        await b.EvaluateAsync("""
            () => {
                const put = IDBObjectStore.prototype.put;
                IDBObjectStore.prototype.put = function(value, key) {
                    if (this.name === 'syncState' && typeof key === 'string' && key.startsWith('journal:')) {
                        throw new DOMException('Test quota error', 'QuotaExceededError');
                    }
                    return put.apply(this, arguments);
                };
                window.restoreCommit = () => { IDBObjectStore.prototype.put = put; };
            }
            """);

        var dropped = new TaskCompletionSource<(int Status, string? Body)>(TaskCreationOptions.RunContinuationsAsynchronously);
        Action<IRoute> dropFirstConfirmation = async route =>
        {
            try
            {
                if (route.Request.Method != "POST" || dropped.Task.IsCompleted)
                {
                    await route.ContinueAsync();
                    return;
                }
                var response = await route.FetchAsync();
                await first.SetOfflineAsync(true);
                await route.AbortAsync();
                dropped.TrySetResult((response.Status, route.Request.PostData));
            }
            catch (Exception exception)
            {
                dropped.TrySetException(exception);
            }
        };

        await a.RouteAsync(ChangesRoute, dropFirstConfirmation);
        await first.SetOfflineAsync(false);
        await Expect(Status(b, "Ошибка синхронизации")).ToBeVisibleAsync(new() { Timeout = SyncTimeout });
        Assert.AreEqual(previousCursor, await JournalCursorAsync(b));
        await Expect(TaskDetails(b, "Черновик")).ToContainTextAsync("Из второго профиля");
        await b.EvaluateAsync("() => window.restoreCommit()");
        await (await SettingsAsync(b)).Button("Синхронизировать сейчас").ClickAsync();
        await AllTasksAsync(b);
        await Expect(TaskDetails(b, "Итог")).ToContainTextAsync("Из второго профиля", new() { Timeout = SyncTimeout });
        var lost = await dropped.Task.WaitAsync(TimeSpan.FromSeconds(25));
        Assert.AreEqual(200, lost.Status);
        await a.UnrouteAsync(ChangesRoute, dropFirstConfirmation);
        await a.ReloadAsync();
        await Expect(TaskDetails(a, "Итог")).ToBeVisibleAsync(new() { Timeout = 20_000 });

        var replays = new ConcurrentQueue<string?>();
        await a.RouteAsync(ChangesRoute, async route =>
        {
            if (route.Request.Method == "POST") replays.Enqueue(route.Request.PostData);
            await route.ContinueAsync();
        });
        await first.SetOfflineAsync(false);
        panel = await SettingsAsync(a);
        await UnlockAsync(panel, code);
        await SyncedAsync(a);
        CollectionAssert.AreEqual(new[] { lost.Body }, replays.ToArray());
        await AllTasksAsync(a);
        await Expect(TaskDetails(a, "Итог")).ToContainTextAsync("Из второго профиля");

        await first.SetOfflineAsync(true);
        await second.SetOfflineAsync(true);
        await TaskDetails(b, "Итог").ClickAsync();
        await b.GetByLabel("Название задачи").FillAsync("Запоздалая правка");
        await b.Button("Сохранить задачу").ClickAsync();
        await Expect(TaskDetails(b, "Запоздалая правка")).ToBeVisibleAsync();
        await TaskDetails(a, "Итог").ClickAsync();
        await a.Button("Удалить задачу").ClickAsync();
        await Expect(TaskDetails(a, "Итог")).ToHaveCountAsync(0);
        await first.SetOfflineAsync(false);
        await SyncedAsync(a);
        await second.SetOfflineAsync(false);
        await Expect(TaskDetails(b, "Запоздалая правка")).ToHaveCountAsync(0, new() { Timeout = SyncTimeout });
        await SyncedAsync(b);

        await first.SetOfflineAsync(true);
        await second.SetOfflineAsync(true);
        await a.Navigation("Мои списки").Button(new Regex("^Работа")).ClickAsync();
        await a.Button("Изменить список").ClickAsync();
        await a.Button("Удалить список").ClickAsync();
        await Expect(a.Heading("Создайте первый список")).ToBeVisibleAsync();
        await b.Navigation("Мои списки").Button(new Regex("^Работа")).ClickAsync();
        await AddTaskAsync(b, "Задача без списка");
        await first.SetOfflineAsync(false);
        await SyncedAsync(a);
        await second.SetOfflineAsync(false);
        await b.Button(new Regex("^Без списка")).ClickAsync(new() { Timeout = SyncTimeout });
        await TaskDetails(b, "Задача без списка").ClickAsync();
        await b.GetByLabel("Заметка").FillAsync("Правка без переноса");
        await b.Button("Сохранить задачу").ClickAsync();
        await Expect(TaskDetails(b, "Задача без списка")).ToContainTextAsync("Правка без переноса");
        await TaskDetails(b, "Задача без списка").ClickAsync();
        await b.Button("Удалить задачу").ClickAsync();
        await Expect(TaskDetails(b, "Задача без списка")).ToHaveCountAsync(0);
        await b.Button("Отменить удаление").ClickAsync();
        await Expect(TaskDetails(b, "Задача без списка")).ToContainTextAsync("Правка без переноса");
        await SyncedAsync(b);

        await host.RotateJournalsAsync();
        panel = await SettingsAsync(b);
        await Expect(panel.GetByLabel("Имя пользователя")).ToBeVisibleAsync(new() { Timeout = SyncTimeout });
        await LoginAsync(panel, username);
        await UnlockAsync(panel, code);
        await panel.Button("Проверить восстановленный журнал").ClickAsync(new() { Timeout = SyncTimeout });
        await SyncedAsync(b);
        await panel.Button("Создать снимок").ClickAsync();
        await Expect(panel.GetByText("Зашифрованный снимок сохранён.", new() { Exact = true })).ToBeVisibleAsync();

        await (await SettingsAsync(b)).Button("Выйти из аккаунта").ClickAsync();
        await AllTasksAsync(b);
        await Expect(b.Button("Создать список")).ToBeVisibleAsync();
        panel = await SettingsAsync(b);
        await LoginAsync(panel, $"separate-{Guid.NewGuid():N}", register: true);
        await PrepareKeyAsync(panel);
        await panel.Button("Подтвердить и подключить").ClickAsync();
        await SyncedAsync(b);
        await AllTasksAsync(b);
        await Expect(b.Button("Создать список")).ToBeVisibleAsync();
        await (await SettingsAsync(a)).Button("Выйти из аккаунта").ClickAsync();
        await AllTasksAsync(a);
        await Expect(TaskDetails(a, "До снимка")).ToBeVisibleAsync();
    }

    [TestMethod]
    public async Task TwoOfflineCompletionsConvergeToOneOccurrence()
    {
        using var host = await SyncTestHost.StartAsync();
        await using var browser = await LaunchAsync(host);
        await using var first = await browser.NewContextAsync();
        await using var second = await browser.NewContextAsync();
        var a = await OpenAsync(first, host);
        var b = await OpenAsync(second, host);
        var username = $"repeat-{Guid.NewGuid():N}";
        await AddListAsync(a, "Календарь");
        await a.Button("Новая задача").ClickAsync();
        await a.GetByLabel("Название задачи").FillAsync("Месячный отчёт");
        await a.Locator(".task-extra summary").ClickAsync();
        await a.GetByLabel("Заметка").FillAsync("Шаблон заметки");
        await a.GetByLabel("Дата", new() { Exact = true }).FillAsync("2028-01-31");
        await a.GetByLabel("Повторение", new() { Exact = true }).SelectOptionAsync(new SelectOptionValue { Label = "По месяцам" });
        await a.GetByLabel("Повторять до").FillAsync("2028-03-31");
        await a.Button("Сохранить задачу").ClickAsync();
        await Expect(TaskDetails(a, "Месячный отчёт").Locator("time")).ToHaveAttributeAsync("datetime", "2028-01-31");

        var panel = await SettingsAsync(a);
        await LoginAsync(panel, username, register: true);
        var code = await PrepareKeyAsync(panel, copyGuestTasks: true);
        await panel.Button("Подтвердить и подключить").ClickAsync();
        await SyncedAsync(a);
        panel = await SettingsAsync(b);
        await LoginAsync(panel, username);
        await UnlockAsync(panel, code);
        await SyncedAsync(b);
        await AllTasksAsync(a);
        await AllTasksAsync(b);

        await first.SetOfflineAsync(true);
        await second.SetOfflineAsync(true);
        foreach (var page in new[] { a, b })
        {
            await page.Button("Завершить задачу «Месячный отчёт»").ClickAsync();
            await Expect(TaskDetails(page, "Месячный отчёт").Locator("time")).ToHaveAttributeAsync("datetime", "2028-02-29");
        }
        await TaskDetails(a, "Месячный отчёт").ClickAsync();
        await a.GetByLabel("Название задачи").FillAsync("Разовый отчёт");
        await a.GetByLabel("Заметка").FillAsync("Разовая заметка");
        await a.Button("Сохранить задачу").ClickAsync();
        await Expect(TaskDetails(a, "Разовый отчёт")).ToContainTextAsync("Разовая заметка");
        await first.SetOfflineAsync(false);
        await SyncedAsync(a);
        await second.SetOfflineAsync(false);
        await Expect(TaskDetails(b, "Разовый отчёт")).ToContainTextAsync("Разовая заметка", new() { Timeout = SyncTimeout });
        await Expect(b.Locator(".task-details")).ToHaveCountAsync(1);
        await SyncedAsync(b);

        await b.Button("Завершить задачу «Разовый отчёт»").ClickAsync();
        await Expect(TaskDetails(b, "Месячный отчёт").Locator("time")).ToHaveAttributeAsync("datetime", "2028-03-31");
        await Expect(TaskDetails(b, "Месячный отчёт")).ToContainTextAsync("Шаблон заметки");
        await SyncedAsync(b);
        await Expect(TaskDetails(a, "Месячный отчёт").Locator("time")).ToHaveAttributeAsync("datetime", "2028-03-31", new() { Timeout = SyncTimeout });
        await b.Button("Завершить задачу «Месячный отчёт»").ClickAsync();
        await Expect(b.Locator(".task-details")).ToHaveCountAsync(0);
        await SyncedAsync(b);
        await Expect(a.Locator(".task-details")).ToHaveCountAsync(0, new() { Timeout = SyncTimeout });
    }

    private static async Task<IBrowser> LaunchAsync(SyncTestHost host) =>
        await (await TestHosts.Playwright.Value).Chromium.LaunchAsync(new()
        {
            Args = [$"--ignore-certificate-errors-spki-list={host.CertificatePin}"],
        });

    private static async Task<IPage> OpenAsync(IBrowserContext context, SyncTestHost host)
    {
        var page = await context.NewPageAsync();
        await page.GotoAsync(host.Url);
        return page;
    }

    private static async Task AddListAsync(IPage page, string name)
    {
        await page.Button("Создать список").ClickAsync();
        await page.GetByLabel("Название списка").FillAsync(name);
        await page.Button("Сохранить список").ClickAsync();
        await Expect(page.Heading(name)).ToBeVisibleAsync();
    }

    private static async Task AddTaskAsync(IPage page, string title, string? note = null)
    {
        await page.Button("Новая задача").ClickAsync();
        await page.GetByLabel("Название задачи").FillAsync(title);
        if (note is not null)
        {
            await page.Locator(".task-extra summary").ClickAsync();
            await page.GetByLabel("Заметка").FillAsync(note);
        }
        await page.Button("Сохранить задачу").ClickAsync();
        await Expect(TaskDetails(page, title)).ToBeVisibleAsync();
    }

    private static async Task<ILocator> SettingsAsync(IPage page)
    {
        await page.Button("Настройки").ClickAsync();
        return page.GetByRole(AriaRole.Region, new() { Name = "Синхронизация" });
    }

    private static Task AllTasksAsync(IPage page) => page.Button(new Regex("^Все задачи")).ClickAsync();

    private static ILocator TaskDetails(IPage page, string title) =>
        page.Locator(".task-details").Filter(new() { Has = page.GetByText(title, new() { Exact = true }) });

    private static async Task LoginAsync(ILocator panel, string username, bool register = false)
    {
        if (register) await panel.Button("Зарегистрироваться").ClickAsync();
        await panel.GetByLabel("Имя пользователя").FillAsync(username);
        await panel.GetByLabel("Пароль").FillAsync("Browser-fixture-only-48!");
        await panel.Button(register ? "Создать аккаунт" : "Войти").ClickAsync();
    }

    private static async Task<string> PrepareKeyAsync(ILocator panel, bool copyGuestTasks = false)
    {
        await panel.Button("Создать ключ восстановления").ClickAsync();
        var code = await panel.GetByLabel("Ключ восстановления", new() { Exact = true }).InputValueAsync();
        await panel.GetByLabel("Повторите сохранённый ключ").FillAsync(code);
        if (copyGuestTasks) await panel.Checkbox("Скопировать локальные списки и задачи в аккаунт").CheckAsync();
        return code;
    }

    private static async Task UnlockAsync(ILocator panel, string code)
    {
        await panel.GetByLabel("Ключ восстановления", new() { Exact = true }).FillAsync(code);
        await panel.Button("Разблокировать синхронизацию").ClickAsync();
    }

    private static ILocator Status(IPage page, string status) =>
        page.GetByRole(AriaRole.Contentinfo).GetByText(status, new() { Exact = true });

    private static Task SyncedAsync(IPage page) =>
        Expect(Status(page, "Синхронизировано")).ToBeVisibleAsync(new() { Timeout = SyncTimeout });

    private static Task<string> JournalCursorAsync(IPage page) => page.EvaluateAsync<string>("""
        () => new Promise((resolve, reject) => {
            const open = indexedDB.open('ToDoWizard');
            open.onerror = () => reject(open.error);
            open.onsuccess = () => {
                const db = open.result;
                const tx = db.transaction(['settings', 'syncState']);
                tx.oncomplete = () => db.close();
                tx.onerror = () => reject(tx.error);
                const profile = tx.objectStore('settings').get('profile');
                profile.onsuccess = () => {
                    const journal = tx.objectStore('syncState').get('journal:' + profile.result.vaultId);
                    journal.onsuccess = () => resolve(journal.result.cursor);
                };
            };
        })
        """);
}
