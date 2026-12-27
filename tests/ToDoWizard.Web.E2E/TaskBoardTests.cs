using Microsoft.Playwright;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static Microsoft.Playwright.Assertions;

namespace ToDoWizard.Web.E2E;

[TestClass, TestCategory("Browser")]
public sealed class TaskBoardTests
{
    private IBrowser? browser;
    private IPage page = null!;

    [TestInitialize]
    public async Task StartBrowserAsync()
    {
        browser = await (await TestHosts.EngineAsync()).LaunchAsync();
        page = await browser.NewPageAsync(new() { TimezoneId = "Europe/Moscow", ReducedMotion = ReducedMotion.Reduce });
        if (browser.BrowserType.Name == "firefox")
        {
            // Headless Firefox cannot answer the storage permission dialog.
            // Exercise the normal user denial path while keeping real IndexedDB.
            await page.AddInitScriptAsync("if (navigator.storage) navigator.storage.persist = async () => false;");
        }
    }

    [TestCleanup]
    public async Task CloseBrowserAsync()
    {
        if (browser is not null) await browser.DisposeAsync();
    }

    [TestMethod]
    public async Task TaskWorkflowOnDesktop()
    {
        await page.GotoAsync(await TestHosts.DevUrlAsync());
        await AddListAsync("Дом");
        await AddListAsync("Работа");

        await page.Button("Новая задача").ClickAsync();
        await Expect(page.GetByLabel("Название задачи")).ToBeFocusedAsync();
        await page.GetByLabel("Название задачи").FillAsync("Купить книги");
        await page.GetByLabel("Заметка").FillAsync("Проверить каталог");
        await page.Locator(".task-extra summary").ClickAsync();
        await FillDateAsync("2026-11-30");
        await page.GetByLabel("Время", new() { Exact = true }).FillAsync("08:30");
        await page.Checkbox("Важная задача").CheckAsync();
        await page.Button("Сохранить задачу").ClickAsync();
        var title = page.GetByText("Купить книги", new() { Exact = true });
        await Expect(title).ToBeVisibleAsync();
        await Expect(page.GetByText("08:30")).ToBeVisibleAsync();

        var details = page.Button("Купить книги", exact: false).Filter(new() { HasText = "Проверить каталог" });
        await page.Button("Сведения о задаче «Купить книги»").ClickAsync();
        await page.GetByLabel("Список", new() { Exact = true }).SelectOptionAsync(new SelectOptionValue { Label = "Дом" });
        await page.Button("Сохранить задачу").ClickAsync();
        await Expect(title).ToHaveCountAsync(0);
        await page.GetByLabel("Поиск задач").FillAsync("каталог");
        await Expect(title).ToBeVisibleAsync();
        await page.Button("Завершить задачу «Купить книги»").ClickAsync();
        await page.Navigation("Обзоры").Button("Завершено", exact: false).ClickAsync();
        await Expect(title).ToBeVisibleAsync();
        await page.Button("Вернуть задачу «Купить книги»").ClickAsync();
        await Expect(title).ToHaveCountAsync(0);

        await page.GetByLabel("Поиск задач").FillAsync("книги");
        await details.ClickAsync();
        await page.Button("Удалить задачу").ClickAsync();
        await Expect(title).ToHaveCountAsync(0);
        await page.Button("Отменить удаление").ClickAsync();
        await Expect(title).ToBeVisibleAsync();

        await page.Button("Настройки").ClickAsync();
        await page.GetByLabel("Тема оформления").SelectOptionAsync("dark");
        await Expect(page.Locator(".board")).ToHaveAttributeAsync("data-theme", "dark");
        await page.ReloadAsync();
        await Expect(page.Locator(".board")).ToHaveAttributeAsync("data-theme", "dark");
        await page.Navigation("Мои списки").Button("Дом", exact: false).ClickAsync();
        await Expect(title).ToBeVisibleAsync();
    }

    [TestMethod]
    public async Task DraftSurvivesNavigationAndWeeklyPresetTracksDate()
    {
        await page.GotoAsync(await TestHosts.DevUrlAsync());
        await AddListAsync("Проверка");
        await page.Button("Новая задача").ClickAsync();
        await page.GetByLabel("Название задачи").FillAsync("Черновик");
        await page.GetByLabel("Заметка").FillAsync("Не потерять");
        await page.Navigation("Обзоры").Button("Все задачи", exact: false).ClickAsync();
        await Expect(page.GetByLabel("Заметка")).ToHaveValueAsync("Не потерять");
        await page.Button("Настройки").ClickAsync();
        await Expect(page.GetByText("Черновик остаётся в открытом приложении до возврата к задачам.")).ToBeVisibleAsync();
        await page.Navigation("Обзоры").Button("Все задачи", exact: false).ClickAsync();
        await Expect(page.GetByLabel("Название задачи")).ToHaveValueAsync("Черновик");
        await FillDateAsync("2028-01-31");
        await page.Locator(".task-extra > summary").ClickAsync();
        await page.Button("Каждую неделю").ClickAsync();
        await FillDateAsync("2028-02-01");
        await Expect(page.Button("Каждую неделю")).ToHaveAttributeAsync("aria-pressed", "true");
        await Expect(page.Checkbox("Вторник")).ToBeCheckedAsync();
        await Expect(page.Checkbox("Понедельник")).Not.ToBeCheckedAsync();
        await page.Button("Сохранить задачу").ClickAsync();
        await Expect(page.Locator(".task-details").Filter(new() { HasText = "Черновик" })).ToContainTextAsync("Не потерять");
        await page.Button("Сведения о задаче «Черновик»").ClickAsync();
        await page.Checkbox("Изменить этот и следующие экземпляры").CheckAsync();
        await FillDateAsync("2028-02-02");
        await Expect(page.Checkbox("Среда")).ToBeCheckedAsync();
        await Expect(page.Checkbox("Вторник")).Not.ToBeCheckedAsync();
    }

    [TestMethod]
    public async Task SearchGroupsResultsAndCompletedVisibilityIsIndependent()
    {
        await page.GotoAsync(await TestHosts.DevUrlAsync());
        await AddListAsync("Дом");
        await page.Button("Новая задача").ClickAsync();
        await page.GetByLabel("Название задачи").FillAsync("Общее дело дома");
        await page.Button("Сохранить задачу").ClickAsync();
        await page.Button("Завершить задачу «Общее дело дома»").ClickAsync();
        await Expect(page.Button("Вернуть задачу «Общее дело дома»")).ToHaveCountAsync(0);
        await AddListAsync("Работа");
        await page.Button("Новая задача").ClickAsync();
        await page.GetByLabel("Название задачи").FillAsync("Рабочее дело");
        await page.GetByLabel("Заметка").FillAsync("Общее примечание");
        await page.Button("Сохранить задачу").ClickAsync();
        await Expect(page.Button("Завершить задачу «Рабочее дело»")).ToBeVisibleAsync();
        await page.GetByLabel("Поиск задач").FillAsync("Общее");
        await Expect(page.Heading("Результаты поиска «Общее»")).ToBeVisibleAsync();
        await Expect(page.Locator(".task-group-heading")).ToHaveTextAsync(new[] { "Дом", "Работа" });
        await Expect(page.Button("Вернуть задачу «Общее дело дома»")).ToBeVisibleAsync();
        await page.Button("Очистить поиск").ClickAsync();
        await Expect(page.Heading("Работа")).ToBeVisibleAsync();
    }

    [TestMethod]
    public async Task InfoButtonTogglesEditorWithoutDiscardingDraft()
    {
        await page.GotoAsync(await TestHosts.DevUrlAsync());
        await AddListAsync("Дом");
        await page.Button("Новая задача").ClickAsync();
        await page.GetByLabel("Название задачи").FillAsync("Задача");
        await page.Button("Сохранить задачу").ClickAsync();
        var info = page.Button("Сведения о задаче «Задача»");
        await info.ClickAsync();
        await page.GetByLabel("Заметка").FillAsync("Черновик");
        await info.ClickAsync();
        await Expect(page.GetByLabel("Редактор задачи")).ToHaveCountAsync(0);
        await info.ClickAsync();
        await Expect(page.GetByLabel("Заметка")).ToHaveValueAsync("Черновик");
        await page.Button("Сохранить задачу").ClickAsync();
        await Expect(page.Locator(".task-details")).ToContainTextAsync("Черновик");
    }

    [TestMethod]
    public async Task ExpandedEditorPreservesDraftOnMobile()
    {
        await page.SetViewportSizeAsync(390, 844);
        await page.GotoAsync(await TestHosts.DevUrlAsync());
        await page.Button("Создать список").ClickAsync();
        await page.GetByLabel("Название списка").FillAsync("Дом");
        await page.Button("Сохранить список").ClickAsync();
        await page.Button("Новая задача").ClickAsync();
        await page.GetByLabel("Название задачи").FillAsync("Черновик");
        await page.Locator(".task-extra > summary").ClickAsync();
        await Expect(page.GetByRole(AriaRole.Group, new() { Name = "Организация" })).ToBeVisibleAsync();
        await Expect(page.GetByLabel("Название задачи")).ToBeVisibleAsync();
        await page.GetByLabel("Заметка").FillAsync("Текст заметки");
        await page.Locator(".task-extra > summary").ClickAsync();
        await Expect(page.GetByLabel("Название задачи")).ToHaveValueAsync("Черновик");
        await Expect(page.GetByLabel("Заметка")).ToHaveValueAsync("Текст заметки");
        await Expect(page.Locator(".task-list-area")).Not.ToHaveClassAsync(new System.Text.RegularExpressions.Regex(@"\bexpanded\b"));
        await AssertMobileWidthAsync();
    }

    [TestMethod]
    public async Task RecurrencePresetsCreateNextWeekdayAndWeekendOccurrences()
    {
        await page.GotoAsync(await TestHosts.DevUrlAsync());
        await AddListAsync("Повторения");
        foreach (var (title, preset, expected) in new[]
        {
            ("Будни", "По будням", "2028-02-01"),
            ("Выходные", "По выходным", "2028-02-05"),
        })
        {
            await page.Button("Новая задача").ClickAsync();
            await page.GetByLabel("Название задачи").FillAsync(title);
            await FillDateAsync("2028-01-31");
            await page.Locator(".task-extra summary").First.ClickAsync();
            await page.Button(preset).ClickAsync();
            await Expect(page.Button(preset)).ToHaveAttributeAsync("aria-pressed", "true");
            await page.Button("Сохранить задачу").ClickAsync();
            await page.Button($"Завершить задачу «{title}»").ClickAsync();
            await Expect(page.Locator(".task-details").Filter(new() { HasText = title }).Locator("time")).ToHaveAttributeAsync("datetime", expected);
        }
    }

    [TestMethod]
    public async Task DayPeriodSettingsAffectTodayAndQuickTimeAndSurviveReload()
    {
        await page.GotoAsync(await TestHosts.DevUrlAsync());
        await AddListAsync("Распорядок");
        await page.EvaluateAsync("""() => localStorage.setItem("tdw.dayTimes", JSON.stringify(["09:00:20","12:00","15:00","18:00","21:00"]))""");
        await page.ReloadAsync();
        await page.Button("Настройки").ClickAsync();
        var settings = page.GetByRole(AriaRole.Group, new() { Name = "Время суток" });
        await Expect(settings.GetByLabel("Утром")).ToHaveValueAsync("09:00");
        await settings.GetByLabel("Днём").FillAsync("16:30");
        await page.Button("Сохранить время суток").ClickAsync();
        await Expect(page.GetByText("Время суток сохранено на этом устройстве.")).ToBeVisibleAsync();
        await page.ReloadAsync();
        await page.Button("Настройки").ClickAsync();
        await Expect(settings.GetByLabel("Днём")).ToHaveValueAsync("16:30");
        await page.Navigation("Мои списки").Button("Распорядок", exact: false).ClickAsync();
        await page.Button("Новая задача").ClickAsync();
        await page.GetByLabel("Название задачи").FillAsync("Проверка периода");
        await page.GetByText("Быстрый выбор даты", new() { Exact = true }).ClickAsync();
        await page.Button("Сегодня ·", exact: false).ClickAsync();
        await page.GetByText("Быстрый выбор времени", new() { Exact = true }).ClickAsync();
        await page.Button("Днём · 16:30").ClickAsync();
        await page.Button("Сохранить задачу").ClickAsync();
        await page.Navigation("Обзоры").Button("Сегодня", exact: false).ClickAsync();
        await Expect(page.Heading("Днём")).ToBeVisibleAsync();
        await page.Button("Завершить задачу «Проверка периода»").ClickAsync();
        await page.Navigation("Обзоры").Button("Завершено", exact: false).ClickAsync();
        await Expect(page.Heading("Сегодня")).ToBeVisibleAsync();
    }

    [TestMethod]
    public async Task ClickingDateAndTimeFieldsRequestsNativePicker()
    {
        await page.GotoAsync(await TestHosts.DevUrlAsync());
        await AddListAsync("Сроки");
        await page.Button("Новая задача").ClickAsync();
        await page.EvaluateAsync("""
            () => {
                window.pickerCalls = [];
                HTMLInputElement.prototype.showPicker = function () { window.pickerCalls.push(this.type); };
            }
            """);
        var date = page.GetByLabel("Дата", new() { Exact = true });
        var time = page.GetByLabel("Время", new() { Exact = true });
        await date.ClickAsync(new() { Position = new() { X = 8, Y = 8 } });
        await FillDateAsync("2028-01-31");
        await time.ClickAsync(new() { Position = new() { X = 8, Y = 8 } });
        var calls = await page.EvaluateAsync<string[]>("() => window.pickerCalls");
        var supported = await page.EvaluateAsync<string[]>("""
            () => ['date', 'time'].filter(type => {
                const input = document.createElement('input');
                input.type = type;
                return input.type === type;
            })
            """);
        CollectionAssert.AreEqual(supported, calls);
    }

    [TestMethod]
    public async Task QuickDateAndTimeChoicesCanBeCleared()
    {
        await page.GotoAsync(await TestHosts.DevUrlAsync());
        await AddListAsync("Сроки");
        await page.Button("Новая задача").ClickAsync();
        var date = page.GetByLabel("Дата", new() { Exact = true });
        var time = page.GetByLabel("Время", new() { Exact = true });
        await Expect(time).ToBeDisabledAsync();
        await page.GetByText("Быстрый выбор даты", new() { Exact = true }).ClickAsync();
        await page.Button("Завтра ·", exact: false).ClickAsync();
        await Expect(page.Button("Завтра ·", exact: false)).ToBeHiddenAsync();
        var tomorrow = await page.EvaluateAsync<string>("""
            () => { const d = new Date(); d.setDate(d.getDate() + 1); return new Intl.DateTimeFormat('en-CA', { year: 'numeric', month: '2-digit', day: '2-digit' }).format(d); }
            """);
        await Expect(date).ToHaveValueAsync(tomorrow);
        await page.GetByText("Быстрый выбор времени", new() { Exact = true }).ClickAsync();
        await page.Button("Вечером · 18:00").ClickAsync();
        await Expect(time).ToHaveValueAsync("18:00");
        await page.GetByText("Быстрый выбор даты", new() { Exact = true }).ClickAsync();
        await page.Button("Без даты").ClickAsync();
        await Expect(date).ToHaveValueAsync("");
        await Expect(time).ToHaveValueAsync("");
        await Expect(time).ToBeDisabledAsync();
    }

    [TestMethod]
    public async Task InlineCreationSupportsEnterAndEscape()
    {
        await page.GotoAsync(await TestHosts.DevUrlAsync());
        await AddListAsync("Быстрые задачи");
        await page.Button("Новая задача").ClickAsync();
        await page.GetByLabel("Название задачи").FillAsync("Отменённая задача");
        await page.GetByLabel("Название задачи").PressAsync("Escape");
        await Expect(page.GetByLabel("Редактор задачи")).ToHaveCountAsync(0);
        await page.Button("Новая задача").ClickAsync();
        await page.GetByLabel("Название задачи").FillAsync("Новая задача из строки");
        await page.GetByLabel("Заметка").FillAsync("Важная заметка");
        await page.GetByLabel("Название задачи").PressAsync("Enter");
        await Expect(page.Locator(".task-details").Filter(new() { HasText = "Новая задача из строки" })).ToContainTextAsync("Важная заметка");
    }

    [TestMethod]
    public async Task ScheduledTasksAreGroupedByDateWithDifferentSortOrders()
    {
        await page.GotoAsync(await TestHosts.DevUrlAsync());
        await AddListAsync("Планы");
        var past = DateTime.UtcNow.AddDays(-4).ToString("yyyy-MM-dd");
        const string future = "9999-12-31";
        foreach (var (title, date) in new[] { ("Будущая задача", future), ("Просроченная задача", past) })
        {
            await page.Button("Новая задача").ClickAsync();
            await page.GetByLabel("Название задачи").FillAsync(title);
            await FillDateAsync(date);
            await page.Button("Сохранить задачу").ClickAsync();
        }
        await page.Navigation("Обзоры").Button("В планах", exact: false).ClickAsync();
        await Expect(page.Heading("Просрочено")).ToBeVisibleAsync();
        await Expect(page.Locator(".task-group-heading").Last).ToContainTextAsync("9999");
        await page.GetByLabel("Порядок").SelectOptionAsync("title");
        await Expect(page.Locator(".task-group-heading")).ToHaveCountAsync(2);
        await Expect(page.Heading("Просрочено")).ToBeVisibleAsync();
    }

    [TestMethod]
    public async Task TopBarControlsRemainAlignedAtIntermediateWidth()
    {
        await page.SetViewportSizeAsync(780, 844);
        await page.GotoAsync(await TestHosts.DevUrlAsync());
        await AddListAsync("Проверка панели");
        var dimensions = await page.EvaluateAsync<double[]>("""
            () => ['.desktop-menu-toggle', '.search-box', '.add-task'].map(selector => document.querySelector(selector).getBoundingClientRect().height)
            """);
        Assert.IsTrue(dimensions.Max() - dimensions.Min() < 1, $"Высоты отличаются: {string.Join(", ", dimensions)}");
        await AssertNoHorizontalOverflowAsync();
    }

    private async Task AssertNoHorizontalOverflowAsync() => Assert.IsTrue(
        await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= document.documentElement.clientWidth"));

    [TestMethod]
    public async Task MobileNavigationTrapsFocusAndReturnsItOnEscape()
    {
        await page.SetViewportSizeAsync(390, 844);
        await page.GotoAsync(await TestHosts.DevUrlAsync());
        var toggle = page.Locator(".mobile-menu-toggle");
        await toggle.ClickAsync();
        var close = page.Locator(".mobile-nav-close");
        await Expect(close).ToBeFocusedAsync();
        await close.PressAsync("Shift+Tab");
        await Expect(page.Button("Настройки")).ToBeFocusedAsync();
        await page.Keyboard.PressAsync("Tab");
        await Expect(close).ToBeFocusedAsync();
        await page.Keyboard.PressAsync("Escape");
        await Expect(page.Navigation("Обзоры")).ToBeHiddenAsync();
        await Expect(toggle).ToBeFocusedAsync();
    }

    [TestMethod]
    public async Task MobileLayoutAndKeyboardSubmission()
    {
        await page.SetViewportSizeAsync(390, 844);
        await page.GotoAsync(await TestHosts.DevUrlAsync());
        await page.Button("Создать список").ClickAsync();
        var field = page.GetByLabel("Название списка");
        await Expect(field).ToBeFocusedAsync();
        await field.FillAsync("Учёба");
        await field.PressAsync("Enter");
        await Expect(page.Heading("Учёба")).ToBeFocusedAsync();
        await page.Button("Новая задача").ClickAsync();
        await Expect(page.GetByLabel("Название задачи")).ToBeFocusedAsync();
        await AssertMobileWidthAsync();
        await page.Button("Отмена").ClickAsync();
        await Expect(page.Navigation("Мои списки")).ToBeHiddenAsync();
        await page.Locator(".mobile-menu-toggle").ClickAsync();
        await Expect(page.Navigation("Мои списки")).ToBeVisibleAsync();
    }

    [TestMethod]
    public async Task CompletingAWeeklyTaskRollsBackIfWritingTheSuccessorFails()
    {
        await page.SetViewportSizeAsync(390, 844);
        await page.GotoAsync(await TestHosts.DevUrlAsync());
        await AddListAsync("Повторения");
        await page.Button("Новая задача").ClickAsync();
        await page.GetByLabel("Название задачи").FillAsync("Полить растения");
        await FillDateAsync("2028-01-31");
        await page.Locator(".task-extra summary").ClickAsync();
        await page.GetByLabel("Повторение", new() { Exact = true }).SelectOptionAsync(new SelectOptionValue { Label = "По неделям" });
        await page.Checkbox("Понедельник").CheckAsync();
        await page.Checkbox("Среда").CheckAsync();
        await page.GetByLabel("Интервал повторения").FillAsync("2");
        await page.GetByLabel("Повторять до").FillAsync("2028-02-02");
        await AssertMobileWidthAsync();
        await page.Button("Сохранить задачу").ClickAsync();
        var task = page.Locator(".task-details").Filter(new() { HasText = "Полить растения" });
        await Expect(task.Locator("time")).ToHaveAttributeAsync("datetime", "2028-01-31");
        await page.EvaluateAsync("""
            () => {
                const add = IDBObjectStore.prototype.add;
                IDBObjectStore.prototype.add = function(value) {
                    if (this.name === 'outbox' && value?.after?.predecessorId) {
                        throw new DOMException('Test quota error', 'QuotaExceededError');
                    }
                    return add.apply(this, arguments);
                };
                window.restoreAdd = () => { IDBObjectStore.prototype.add = add; };
            }
            """);
        var complete = page.Button("Завершить задачу «Полить растения»");
        await complete.ClickAsync();
        await Expect(page.GetByRole(AriaRole.Alert)).ToHaveTextAsync("Недостаточно места. Изменение не сохранено.");
        await Expect(task).ToHaveCountAsync(1);
        await Expect(task.Locator("time")).ToHaveAttributeAsync("datetime", "2028-01-31");
        await page.EvaluateAsync("() => window.restoreAdd()");
        await complete.ClickAsync();
        await Expect(task.Locator("time")).ToHaveAttributeAsync("datetime", "2028-02-02");
        await Expect(task).ToHaveCountAsync(1);
        await task.ClickAsync();
        await page.Checkbox("Изменить этот и следующие экземпляры").CheckAsync();
        await page.GetByLabel("Название задачи").FillAsync("Полить растения в кабинете");
        await page.Checkbox("Пятница").CheckAsync();
        await page.GetByLabel("Повторять до").FillAsync("2028-02-04");
        await page.Button("Сохранить задачу").ClickAsync();
        var revised = page.Button("Завершить задачу «Полить растения в кабинете»");
        await revised.ClickAsync();
        await Expect(task.Locator("time")).ToHaveAttributeAsync("datetime", "2028-02-04");
        await Expect(task).ToContainTextAsync("Полить растения в кабинете");
        await revised.ClickAsync();
        await Expect(task).ToHaveCountAsync(0);
    }

    private async Task FillDateAsync(string value)
    {
        var date = page.GetByLabel("Дата", new() { Exact = true });
        await date.FillAsync(value);
        // Text fallbacks commit their value when focus leaves the field.
        await date.BlurAsync();
    }

    private async Task AddListAsync(string name)
    {
        if (page.ViewportSize is { Width: <= 720 })
        {
            await Expect(page.Locator(".mobile-menu-toggle")).ToBeVisibleAsync();
            await page.Locator(".mobile-menu-toggle").ClickAsync();
        }
        await page.Button("Новый список").ClickAsync();
        var field = page.GetByLabel("Название списка");
        await Expect(field).ToBeFocusedAsync();
        await field.FillAsync(name);
        await page.Button("Сохранить список").ClickAsync();
        await Expect(page.Heading(name)).ToBeVisibleAsync();
    }

    private async Task AssertMobileWidthAsync() => CollectionAssert.AreEqual(new[] { 390, 390 },
        await page.EvaluateAsync<int[]>("[document.documentElement.clientWidth, document.documentElement.scrollWidth]"));
}
