using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using ToDoWizard.Application;
using ToDoWizard.Domain;

namespace ToDoWizard.UI;

public sealed partial class TaskBoard
{
    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");
    private static readonly (TaskOverview View, string Label, string Icon)[] Overviews =
    [
        (TaskOverview.Today, "Сегодня", "today"),
        (TaskOverview.Scheduled, "В планах", "calendar"),
        (TaskOverview.All, "Все задачи", "list"),
        (TaskOverview.Completed, "Завершено", "check"),
    ];
    private enum RecurrencePreset { None, Daily, Weekdays, Weekends, Weekly, Monthly }
    private static readonly (RecurrencePreset Preset, string Label)[] RecurrencePresets =
    [
        (RecurrencePreset.None, "Без повтора"), (RecurrencePreset.Daily, "Каждый день"),
        (RecurrencePreset.Weekdays, "По будням"), (RecurrencePreset.Weekends, "По выходным"),
        (RecurrencePreset.Weekly, "Каждую неделю"), (RecurrencePreset.Monthly, "Каждый месяц"),
    ];
    private static readonly (int Hour, string Label)[] QuickTimes = [(9, "Утром"), (12, "В полдень"), (15, "Днём"), (18, "Вечером"), (21, "Ночью")];
    private static readonly (RecurrenceDays Day, string Label)[] Weekdays =
    [
        (RecurrenceDays.Monday, "Понедельник"),
        (RecurrenceDays.Tuesday, "Вторник"),
        (RecurrenceDays.Wednesday, "Среда"),
        (RecurrenceDays.Thursday, "Четверг"),
        (RecurrenceDays.Friday, "Пятница"),
        (RecurrenceDays.Saturday, "Суббота"),
        (RecurrenceDays.Sunday, "Воскресенье"),
    ];

    private readonly CancellationTokenSource stopped = new();
    private TaskWorkspace workspace = new([], [], "system");
    private HashSet<Guid> listIds = [];
    private TaskCalendar calendar = null!;
    private TimeZoneInfo zone = TimeZoneInfo.Utc;
    private TaskOverview? overview = TaskOverview.Today;
    private Guid? listId;
    private string search = "";
    private string sort = "position";
    private bool settingsOpen;
    private bool showCompleted;
    private bool showCompletedInSearch = true;
    private bool mobileNavigationOpen;
    private bool taskEditorExpanded;
    private bool desktopNavigationOpen = true;
    private bool showOrphans;
    private bool loading = true;
    private bool writing;
    private bool storageAvailable;
    private bool persistenceRequested;
    private int refreshSequence;
    private string? error;
    private string? persistenceMessage;
    private ListDraft? listDraft;
    private TaskDraft? taskDraft;
    private (string Message, Func<Task> Restore)? undo;
    private ElementReference taskTitleInput;
    private ElementReference listNameInput;
    private ElementReference viewHeading;
    private string? focusTarget;

    [Inject] public IJSRuntime JS { get; set; } = null!;
    [Inject] public ITaskStore Store { get; set; } = null!;
    [Inject] public TimeProvider Clock { get; set; } = null!;
    [Inject] public NavigationManager Navigation { get; set; } = null!;
    [Parameter] public RenderFragment? SynchronizationSettings { get; set; }

    private bool CannotWrite => writing || !storageAvailable || Store.RequiresReload;
    private bool IsSearching => !string.IsNullOrWhiteSpace(search);
    private IEnumerable<Versioned<TaskList>> Lists => workspace.Lists.OrderBy(list => list.Value.Position).ThenBy(list => list.Value.Id);
    private Versioned<TaskList>? SelectedList => workspace.Lists.FirstOrDefault(list => list.Value.Id == listId);
    private int OrphanCount => workspace.Tasks.Count(entry => !HasList(entry.Value.ListId));
    private string Title => IsSearching ? $"Результаты поиска «{search.Trim()}»" : showOrphans ? "Без списка" : SelectedList?.Value.Name
        ?? Overviews.First(page => page.View == (overview ?? TaskOverview.Today)).Label;

    protected override async Task OnInitializedAsync()
    {
        UpdateCalendar();
        Store.Changed += OnStoreChanged;
        _ = UpdateCalendarPeriodically();
        await Refresh();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender)
        {
            try
            {
                desktopNavigationOpen = await JS.InvokeAsync<string?>("localStorage.getItem", "tdw.sidebar") != "closed";
                StateHasChanged();
            }
            catch (JSException) { }
        }
        var target = focusTarget;
        focusTarget = null;
        switch (target)
        {
            case "list": await listNameInput.FocusAsync(); break;
            case "task": await taskTitleInput.FocusAsync(); break;
            case "heading": await viewHeading.FocusAsync(); break;
        }
    }

    public ValueTask DisposeAsync()
    {
        Store.Changed -= OnStoreChanged;
        stopped.Cancel();
        stopped.Dispose();
        return ValueTask.CompletedTask;
    }

    private void UpdateCalendar()
    {
        zone = Clock.LocalTimeZone;
        calendar = new TaskCalendar(Clock, zone);
    }

    private async Task UpdateCalendarPeriodically()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        try
        {
            while (await timer.WaitForNextTickAsync(stopped.Token))
            {
                await InvokeAsync(() =>
                {
                    TimeZoneInfo.ClearCachedData();
                    UpdateCalendar();
                    StateHasChanged();
                });
            }
        }
        catch (OperationCanceledException)
        {
            // The board has been disposed.
        }
    }

    private void OnStoreChanged() => _ = InvokeAsync(async () =>
    {
        TimeZoneInfo.ClearCachedData();
        await Refresh();
        StateHasChanged();
    });

    private async Task Refresh()
    {
        var request = ++refreshSequence;
        UpdateCalendar();
        try
        {
            var snapshot = await Store.LoadAsync();
            if (request != refreshSequence)
            {
                return;
            }

            if (workspace.ProfileToken != snapshot.ProfileToken)
            {
                ClearEditors();
                undo = null;
                search = "";
                showOrphans = false;
                listId = null;
                overview = TaskOverview.All;
            }
            workspace = snapshot;
            listIds = workspace.Lists.Select(entry => entry.Value.Id).ToHashSet();
            storageAvailable = true;
            if (listId.HasValue && SelectedList is null)
            {
                listId = null;
                overview = TaskOverview.All;
            }
        }
        catch (TaskStoreException exception)
        {
            if (request == refreshSequence)
            {
                storageAvailable = false;
                error = ErrorMessage(exception.Error);
            }
        }
        finally
        {
            if (request == refreshSequence)
            {
                loading = false;
            }
        }
    }

    private Task RetryReading()
    {
        error = null;
        return Refresh();
    }

    private void ReloadPage() => Navigation.NavigateTo(Navigation.Uri, forceLoad: true);

    private async Task Write(Func<Task> action)
    {
        if (CannotWrite)
        {
            return;
        }

        writing = true;
        error = null;
        try
        {
            await action();
            await Refresh();
        }
        catch (TaskStoreException exception)
        {
            error = ErrorMessage(exception.Error);
            if (exception.Error == StoreError.Conflict)
            {
                await Refresh();
            }
        }
        catch (ArgumentException)
        {
            error = "Проверьте название и срок. Если местное время пропущено или повторяется, выберите другое.";
        }
        catch (Exception exception) when (exception is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            error = "Часовой пояс повторения недоступен. Измените дату и время серии.";
        }
        finally
        {
            writing = false;
        }
    }

    private static string ErrorMessage(StoreError reason) => reason switch
    {
        StoreError.QuotaExceeded => "Недостаточно места. Изменение не сохранено.",
        StoreError.Conflict => "Эту запись изменили в другой вкладке. Скопируйте нужный текст, закройте редактор и откройте запись заново.",
        StoreError.ListMissing => "Выбранный список больше недоступен. Выберите другой список.",
        StoreError.ListNotEmpty => "Перенесите или удалите задачи, чтобы удалить список.",
        StoreError.UpgradeRequired => "Хранилище использует другую версию схемы. Закройте старые вкладки и перезагрузите приложение.",
        _ => "Не удалось обратиться к локальному хранилищу.",
    };

    private async Task ToggleDesktopNavigation()
    {
        desktopNavigationOpen = !desktopNavigationOpen;
        try { await JS.InvokeVoidAsync("localStorage.setItem", "tdw.sidebar", desktopNavigationOpen ? "open" : "closed"); }
        catch (JSException) { }
    }

    private void SelectOverview(TaskOverview value)
    {
        ResetNavigation();
        listId = null;
        overview = value;
    }

    private void SelectList(Guid id)
    {
        ResetNavigation();
        listId = id;
        overview = null;
    }

    private void ResetNavigation()
    {
        showOrphans = false;
        search = "";
        showCompleted = false;
        mobileNavigationOpen = false;
        settingsOpen = false;
        ClearEditors();
        error = storageAvailable ? null : error;
    }

    private void ClearSearch()
    {
        search = "";
        focusTarget = "heading";
    }

    private void SearchChanged()
    {
        settingsOpen = false;
        ClearEditors();
    }

    private void ShowSettings()
    {
        ResetNavigation();
        settingsOpen = true;
    }

    private void ShowOrphans()
    {
        ResetNavigation();
        listId = null;
        overview = null;
        showOrphans = true;
    }

    private bool HasList(Guid id) => listIds.Contains(id);

    private bool MatchesSearch(TaskItem task)
    {
        var term = search.Trim();
        return task.Title.Contains(term, StringComparison.CurrentCultureIgnoreCase) ||
            task.Note.Contains(term, StringComparison.CurrentCultureIgnoreCase);
    }

    private bool CompletedInContext(TaskItem task)
    {
        if (!task.IsCompleted) return false;
        if (IsSearching) return MatchesSearch(task);
        if (showOrphans) return !HasList(task.ListId);
        if (listId is { } list) return task.ListId == list;
        return overview switch
        {
            TaskOverview.Today => task.Due is { } due && calendar.DueDate(due) <= calendar.Today,
            TaskOverview.Scheduled => task.Due is not null,
            TaskOverview.All => true,
            _ => false,
        };
    }

    private int CompletedCount => workspace.Tasks.Count(entry => CompletedInContext(entry.Value));
    private bool CanToggleCompleted => IsSearching || overview != TaskOverview.Completed;
    private bool CompletedVisible => IsSearching ? showCompletedInSearch : showCompleted;
    private void ToggleCompletedVisibility()
    {
        if (IsSearching) showCompletedInSearch = !showCompletedInSearch;
        else showCompleted = !showCompleted;
    }

    private IEnumerable<Versioned<TaskItem>> VisibleTasks()
    {
        var matching = workspace.Tasks.Where(entry => IsSearching
            ? MatchesSearch(entry.Value) && (!entry.Value.IsCompleted || showCompletedInSearch)
            : showOrphans ? !HasList(entry.Value.ListId) && (!entry.Value.IsCompleted || showCompleted)
            : listId is { } list ? entry.Value.ListId == list && (!entry.Value.IsCompleted || showCompleted)
            : calendar.Includes(overview ?? TaskOverview.Today, entry.Value) || (showCompleted && CompletedInContext(entry.Value)));

        var ordered = sort switch
        {
            "due" => matching.OrderBy(entry => entry.Value.Due is { } due ? calendar.DueDate(due) : DateOnly.MaxValue)
                .ThenBy(entry => entry.Value.Due?.Instant),
            "title" => matching.OrderBy(entry => entry.Value.Title, StringComparer.Create(Russian, ignoreCase: true)),
            "important" => matching.OrderByDescending(entry => entry.Value.IsImportant),
            _ when overview == TaskOverview.Completed => matching.OrderByDescending(entry => entry.Value.CompletedAt),
            _ => matching.OrderBy(entry => entry.Value.Position),
        };
        return ordered.ThenBy(entry => entry.Value.Position).ThenBy(entry => entry.Value.Id);
    }

    private IEnumerable<(string? Label, Versioned<TaskItem>[] Tasks)> TaskGroups(Versioned<TaskItem>[] tasks)
    {
        if (IsSearching)
        {
            foreach (var group in tasks.GroupBy(entry => HasList(entry.Value.ListId) ? entry.Value.ListId : Guid.Empty)
                .OrderBy(group => group.Key == Guid.Empty).ThenBy(group => ListName(group.Key), StringComparer.Create(Russian, true)))
                yield return (ListName(group.Key), group.ToArray());
            yield break;
        }
        if (showOrphans || listId is not null || overview != TaskOverview.Scheduled || sort != "due")
        {
            yield return (null, tasks);
            yield break;
        }

        var groups = tasks.GroupBy(entry => calendar.IsOverdue(entry.Value) || (entry.Value.IsCompleted && entry.Value.Due is { } pastDue && calendar.DueDate(pastDue) < calendar.Today)
                ? DateOnly.MinValue
                : entry.Value.Due is { } due ? calendar.DueDate(due) : DateOnly.MaxValue)
            .OrderBy(group => group.Key);
        foreach (var group in groups)
        {
            var label = group.Key == DateOnly.MinValue ? "Просрочено"
                : group.Key == DateOnly.MaxValue ? "Без срока"
                : group.Key == calendar.Today ? "Сегодня"
                : group.Key == calendar.Today.AddDays(1) ? "Завтра"
                : group.Key.ToString("d MMMM yyyy", Russian);
            yield return (label, group.ToArray());
        }
    }

    private void BeginList(Versioned<TaskList>? original)
    {
        if (CannotWrite)
        {
            return;
        }

        settingsOpen = false;
        mobileNavigationOpen = false;
        taskDraft = null;
        error = null;
        listDraft = new ListDraft(original);
        focusTarget = "list";
    }

    private void BeginTask(Versioned<TaskItem>? original)
    {
        if (CannotWrite)
        {
            return;
        }

        listDraft = null;
        mobileNavigationOpen = false;
        error = null;
        var targetList = original?.Value.ListId ?? listId ?? Lists.FirstOrDefault()?.Value.Id ?? Guid.Empty;
        var due = original?.Value.Due;
        var date = due is { } saved ? calendar.DueDate(saved) : (DateOnly?)null;
        var time = due?.Instant is { } instant ? TimeOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, zone).DateTime) : (TimeOnly?)null;
        if (original is null && overview is TaskOverview.Today or TaskOverview.Scheduled)
        {
            date = calendar.Today;
        }
        taskEditorExpanded = original is not null;
        taskDraft = new TaskDraft(original, targetList, date, time);
        focusTarget = "task";
    }

    private DateOnly NextWeekday(DayOfWeek day)
    {
        var delta = ((int)day - (int)calendar.Today.DayOfWeek + 7) % 7;
        return calendar.Today.AddDays(delta == 0 ? 7 : delta);
    }

    private void SetDate(DateOnly date) { if (taskDraft is { } draft) { draft.Date = date; DateChanged(); } }
    private void ClearDate() { if (taskDraft is { } draft) { draft.Date = null; draft.Time = null; } }
    private void DateChanged()
    {
        if (taskDraft is not { } draft) return;
        if (draft.Date is null) draft.Time = null;
        else if (draft.Frequency == RecurrenceFrequency.Weekly && draft.Days == RecurrenceDays.None)
            draft.SetDay(TaskRecurrence.DayFlag(draft.Date.Value.DayOfWeek), true);
    }
    private void SetTime(int hour) { if (taskDraft is { Date: not null } draft) draft.Time = new TimeOnly(hour, 0); }
    private void ClearTime() { if (taskDraft is { } draft) draft.Time = null; }

    private void ToggleTaskEditor() => taskEditorExpanded = !taskEditorExpanded;

    private void TaskEditorKeyDown(KeyboardEventArgs args)
    {
        if (args.Key == "Escape") CloseEditors();
    }

    private void ClearEditors()
    {
        listDraft = null;
        taskDraft = null;
        taskEditorExpanded = false;
    }

    private void CloseEditors()
    {
        ClearEditors();
        focusTarget = "heading";
    }

    private Task SaveList() => Write(async () =>
    {
        var form = listDraft!;
        var list = form.Original?.Value.Edit(form.Name, form.Color, form.Icon)
            ?? TaskList.Create(form.Name, form.Color, form.Icon, workspace.Lists.Select(x => x.Value.Position).DefaultIfEmpty(-1).Max() + 1);
        await Store.SaveListAsync(list, form.Original?.Revision, workspace.ProfileToken);
        SelectList(list.Id);
        focusTarget = "heading";
        await RequestPersistenceOnce();
    });

    private Task SaveTask() => Write(async () =>
    {
        var form = taskDraft!;
        if (form.Time.HasValue && !form.Date.HasValue)
        {
            error = "Укажите дату для выбранного времени.";
            return;
        }

        var due = form.GetDue(zone);
        var previous = form.Original?.Value;
        var position = previous?.ListId == form.ListId ? previous.Position
            : workspace.Tasks.Where(item => item.Value.ListId == form.ListId).Select(item => item.Value.Position).DefaultIfEmpty(-1).Max() + 1;
        var task = previous?.Edit(form.Title, form.Note, due, form.Important).MoveTo(form.ListId, position)
            ?? TaskItem.Create(form.ListId, form.Title, position, form.Note, due, form.Important);
        if (form.ShowRecurrence)
        {
            if (form.Frequency == RecurrenceFrequency.None)
            {
                task = task.SetRecurrence(null);
            }
            else
            {
                var keepSchedule = previous?.Recurrence is not null && due == previous.Due;
                var days = form.Frequency == RecurrenceFrequency.Weekly ? form.Days : RecurrenceDays.None;
                try
                {
                    task = task.SetRecurrence(TaskRecurrence.Configure(task, form.Frequency, form.Interval, days,
                        form.EndDate, keepSchedule));
                }
                catch (ArgumentException)
                {
                    error = "Проверьте дату начала, интервал, дни недели и дату окончания повторения.";
                    return;
                }
            }
        }

        await Store.SaveTaskAsync(task, form.Original?.Revision, workspace.ProfileToken);
        CloseEditors();
        await RequestPersistenceOnce();
    });

    private Task ToggleCompleted(Versioned<TaskItem> entry) => Write(async () =>
    {
        if (entry.Value.IsCompleted)
        {
            await Store.SaveTaskAsync(entry.Value.Reopen(), entry.Revision, workspace.ProfileToken);
        }
        else
        {
            await Store.SaveCompletionAsync(entry.Value.CompleteOccurrence(Clock), entry.Revision, workspace.ProfileToken);
        }
        if (taskDraft?.Original?.Value.Id == entry.Value.Id)
        {
            CloseEditors();
        }
    });

    private Task DeleteTask(Versioned<TaskItem> entry) => Write(async () =>
    {
        var token = workspace.ProfileToken;
        var task = entry.Value;
        var restored = workspace.IsSyncedProfile ? task.RestoreAsCopy() : task;
        await Store.DeleteTaskAsync(task.Id, entry.Revision, token);
        undo = ("Задача удалена.", () => Store.RestoreTaskAsync(restored, token));
        CloseEditors();
    });

    private Task DeleteList(Versioned<TaskList> entry) => Write(async () =>
    {
        var token = workspace.ProfileToken;
        var list = entry.Value;
        var restored = workspace.IsSyncedProfile ? TaskList.Create(list.Name, list.Color, list.Icon, list.Position) : list;
        await Store.DeleteListAsync(list.Id, entry.Revision, token);
        undo = ("Список удалён.", () => Store.SaveListAsync(restored, profileToken: token));
        SelectOverview(TaskOverview.All);
        focusTarget = "heading";
    });

    private Task UndoDelete() => Write(async () =>
    {
        if (undo is { } deletion)
        {
            await deletion.Restore();
            undo = null;
            focusTarget = "heading";
        }
    });

    private Task ChangeTheme(ChangeEventArgs change) => Write(() => Store.SaveThemeAsync((string)change.Value!));

    private async Task RequestPersistenceOnce()
    {
        if (!persistenceRequested)
        {
            await RequestPersistence();
        }
    }

    private async Task RequestPersistence()
    {
        persistenceRequested = true;
        try
        {
            persistenceMessage = await Store.RequestPersistenceAsync() switch
            {
                true => "Браузер предоставил постоянное хранение.",
                false => "Браузер оставил стандартный режим хранения.",
                null => "Браузер не предоставляет статус постоянного хранения.",
            };
        }
        catch (TaskStoreException)
        {
            persistenceMessage = "Не удалось проверить доступность постоянного хранения.";
        }
    }

    private string ListName(Guid id) => workspace.Lists.FirstOrDefault(item => item.Value.Id == id)?.Value.Name ?? "Без списка";
    private string FormatDue(TaskDue due) => due.Date?.ToString("d MMM yyyy", Russian) ?? FormatInstant(due.Instant!.Value);
    private string FormatRelativeDue(TaskDue due)
    {
        var date = calendar.DueDate(due);
        var label = date == calendar.Today ? "Сегодня" : date == calendar.Today.AddDays(1) ? "Завтра"
            : date == calendar.Today.AddDays(-1) ? "Вчера" : null;
        if (label is null) return FormatDue(due);
        return due.Instant is { } instant ? $"{label}, {TimeZoneInfo.ConvertTime(instant, zone):HH:mm}" : label;
    }
    private static string DueIso(TaskDue due) => due.Date?.ToString("O", CultureInfo.InvariantCulture)
        ?? due.Instant!.Value.ToString("O", CultureInfo.InvariantCulture);
    private string FormatInstant(DateTimeOffset instant) => TimeZoneInfo.ConvertTime(instant, zone).ToString("d MMM yyyy, HH:mm", Russian);
    private static string RecurrenceLabel(RecurrenceFrequency frequency) => frequency switch
    {
        RecurrenceFrequency.Daily => "По дням",
        RecurrenceFrequency.Weekly => "По неделям",
        RecurrenceFrequency.Monthly => "По месяцам",
        _ => "",
    };

    private sealed class ListDraft(Versioned<TaskList>? original)
    {
        public Versioned<TaskList>? Original { get; } = original;
        public string Name { get; set; } = original?.Value.Name ?? "";
        public string Color { get; set; } = original?.Value.Color ?? "#237C70";
        public string Icon { get; set; } = original?.Value.Icon ?? "list";
    }

    private sealed class TaskDraft(Versioned<TaskItem>? original, Guid listId, DateOnly? date, TimeOnly? time)
    {
        private readonly (DateOnly? Date, TimeOnly? Time) initialDue = (date, time);

        public Versioned<TaskItem>? Original { get; } = original;
        public Guid ListId { get; set; } = listId;
        public string Title { get; set; } = original?.Value.Title ?? "";
        public string Note { get; set; } = original?.Value.Note ?? "";
        public bool Important { get; set; } = original?.Value.IsImportant ?? false;
        public DateOnly? Date { get; set; } = date;
        public TimeOnly? Time { get; set; } = time;
        public bool HasRecurrence => Original?.Value.Recurrence is not null;
        public bool CanChangeSeries => Original?.Value is not ({ IsCompleted: true } or { HasAdvanced: true });
        public bool EditFuture { get; set; }
        public bool ShowRecurrence => CanChangeSeries && (!HasRecurrence || EditFuture);
        public RecurrenceFrequency Frequency { get; set; } = original?.Value.Recurrence?.Frequency ?? RecurrenceFrequency.None;
        public int Interval { get; set; } = original?.Value.Recurrence?.Interval ?? 1;
        public RecurrenceDays Days { get; private set; } = original?.Value.Recurrence?.Days ??
            (date.HasValue ? TaskRecurrence.DayFlag(date.Value.DayOfWeek) : RecurrenceDays.None);
        public DateOnly? EndDate { get; set; } = original?.Value.Recurrence?.EndDate;

        private const RecurrenceDays Workdays = RecurrenceDays.Monday | RecurrenceDays.Tuesday | RecurrenceDays.Wednesday | RecurrenceDays.Thursday | RecurrenceDays.Friday;
        private const RecurrenceDays Weekend = RecurrenceDays.Saturday | RecurrenceDays.Sunday;

        public bool IsPreset(RecurrencePreset preset) => preset switch
        {
            RecurrencePreset.None => Frequency == RecurrenceFrequency.None,
            RecurrencePreset.Daily => Frequency == RecurrenceFrequency.Daily && Interval == 1,
            RecurrencePreset.Weekdays => Frequency == RecurrenceFrequency.Weekly && Interval == 1 && Days == Workdays,
            RecurrencePreset.Weekends => Frequency == RecurrenceFrequency.Weekly && Interval == 1 && Days == Weekend,
            RecurrencePreset.Weekly => Frequency == RecurrenceFrequency.Weekly && Interval == 1 && Date is { } date && Days == TaskRecurrence.DayFlag(date.DayOfWeek),
            RecurrencePreset.Monthly => Frequency == RecurrenceFrequency.Monthly && Interval == 1,
            _ => false,
        };

        public void ApplyPreset(RecurrencePreset preset)
        {
            Frequency = preset switch
            {
                RecurrencePreset.Daily => RecurrenceFrequency.Daily,
                RecurrencePreset.Weekdays or RecurrencePreset.Weekends or RecurrencePreset.Weekly => RecurrenceFrequency.Weekly,
                RecurrencePreset.Monthly => RecurrenceFrequency.Monthly,
                _ => RecurrenceFrequency.None,
            };
            Interval = 1;
            Days = preset switch
            {
                RecurrencePreset.Weekdays => Workdays,
                RecurrencePreset.Weekends => Weekend,
                RecurrencePreset.Weekly when Date is { } date => TaskRecurrence.DayFlag(date.DayOfWeek),
                _ => RecurrenceDays.None,
            };
        }

        public void SetDay(RecurrenceDays day, bool selected) => Days = selected ? Days | day : Days & ~day;

        public TaskDue? GetDue(TimeZoneInfo zone)
        {
            if (Original is not null && initialDue == (Date, Time))
            {
                return Original.Value.Due;
            }

            return Date is { } day ? Time is { } at ? TaskDue.AtLocal(day, at, zone) : TaskDue.On(day) : null;
        }
    }
}
