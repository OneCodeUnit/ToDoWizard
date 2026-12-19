using System.Security.Cryptography;

namespace ToDoWizard.Domain;

public enum RecurrenceFrequency { None, Daily, Weekly, Monthly }

[Flags]
public enum RecurrenceDays
{
    None = 0,
    Monday = 1,
    Tuesday = 2,
    Wednesday = 4,
    Thursday = 8,
    Friday = 16,
    Saturday = 32,
    Sunday = 64,
    All = 127,
}

public sealed record RecurringTaskTemplate
{
    public Guid ListId { get; }
    public string Title { get; }
    public string Note { get; }
    public bool IsImportant { get; }
    public int Position { get; }

    public RecurringTaskTemplate(Guid listId, string title, string note, bool isImportant, int position)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(listId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfNegative(position);
        ListId = listId;
        Title = TaskText.Required(title, TaskItem.MaxTitleLength, nameof(title));
        Note = TaskText.Bounded(note, TaskItem.MaxNoteLength, nameof(note));
        IsImportant = isImportant;
        Position = position;
    }

    public static RecurringTaskTemplate From(TaskItem task) =>
        new(task.ListId, task.Title, task.Note, task.IsImportant, task.Position);
}

public sealed record TaskRecurrence
{
    public const int MaxInterval = 365;

    public RecurrenceFrequency Frequency { get; }
    public int Interval { get; }
    public RecurrenceDays Days { get; }
    public DateOnly? EndDate { get; }
    public DateOnly ScheduledDate { get; }
    public int MonthDay { get; }
    public TimeOnly? Time { get; }
    public string? TimeZoneId { get; }
    public RecurringTaskTemplate Template { get; }

    public TaskRecurrence(RecurrenceFrequency frequency, int interval, RecurrenceDays days, DateOnly? endDate,
        DateOnly scheduledDate, int monthDay, TimeOnly? time, string? timeZoneId, RecurringTaskTemplate template)
    {
        if (frequency is not (RecurrenceFrequency.Daily or RecurrenceFrequency.Weekly or RecurrenceFrequency.Monthly))
        {
            throw new ArgumentOutOfRangeException(nameof(frequency));
        }
        ArgumentOutOfRangeException.ThrowIfLessThan(interval, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(interval, MaxInterval);
        ArgumentOutOfRangeException.ThrowIfLessThan(monthDay, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(monthDay, 31);
        if ((days & ~RecurrenceDays.All) != 0 ||
            (frequency == RecurrenceFrequency.Weekly ? days == RecurrenceDays.None : days != RecurrenceDays.None))
        {
            throw new ArgumentException("Only a weekly recurrence requires weekdays.", nameof(days));
        }
        if (endDate < scheduledDate)
        {
            throw new ArgumentException("The end date must include the first occurrence.", nameof(endDate));
        }
        if (time.HasValue ? string.IsNullOrWhiteSpace(timeZoneId) || timeZoneId.Length > 128 : timeZoneId is not null)
        {
            throw new ArgumentException("A timed recurrence requires a time zone.", nameof(timeZoneId));
        }
        ArgumentNullException.ThrowIfNull(template);

        Frequency = frequency;
        Interval = interval;
        Days = days;
        EndDate = endDate;
        ScheduledDate = scheduledDate;
        MonthDay = monthDay;
        Time = time;
        TimeZoneId = timeZoneId;
        Template = template;
    }

    public static TaskRecurrence Configure(TaskItem task, RecurrenceFrequency frequency, int interval,
        RecurrenceDays days, DateOnly? endDate, bool keepSchedule)
    {
        var template = RecurringTaskTemplate.From(task);
        if (keepSchedule && task.Recurrence is { } previous)
        {
            var monthDay = previous.Frequency == RecurrenceFrequency.Monthly ? previous.MonthDay : previous.ScheduledDate.Day;
            return new(frequency, interval, days, endDate, previous.ScheduledDate, monthDay,
                previous.Time, previous.TimeZoneId, template);
        }

        if (task.Due?.Date is { } date)
        {
            return new(frequency, interval, days, endDate, date, date.Day, null, null, template);
        }

        if (task.Due is not { Instant: { } instant, TimeZoneId: { } zoneId })
        {
            throw new ArgumentException("A recurrence starts from a due date.", nameof(task));
        }
        var local = TimeZoneInfo.ConvertTime(instant, TimeZoneInfo.FindSystemTimeZoneById(zoneId));
        return new(frequency, interval, days, endDate, DateOnly.FromDateTime(local.DateTime), local.Day,
            TimeOnly.FromDateTime(local.DateTime), zoneId, template);
    }

    public static RecurrenceDays DayFlag(DayOfWeek day) => (RecurrenceDays)(1 << (((int)day + 6) % 7));

    public static Guid SuccessorId(Guid predecessorId)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(predecessorId, Guid.Empty);
        ReadOnlySpan<byte> prefix = "ToDoWizard/occurrence/v1\0"u8;
        Span<byte> name = stackalloc byte[prefix.Length + 16];
        prefix.CopyTo(name);
        predecessorId.TryWriteBytes(name[prefix.Length..], bigEndian: true, out _);
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(name, digest);
        digest[6] = (byte)((digest[6] & 0x0F) | 0x80);
        digest[8] = (byte)((digest[8] & 0x3F) | 0x80);
        return new Guid(digest[..16], bigEndian: true);
    }

    internal TaskItem? Next(Guid predecessorId)
    {
        var date = NextDate();
        if (date is not { } next || next > EndDate) return null;

        var recurrence = new TaskRecurrence(Frequency, Interval, Days, EndDate, next, MonthDay, Time, TimeZoneId, Template);
        var due = Time is { } clock && TimeZoneId is { } zoneId ? TimedDue(next, clock, zoneId) : TaskDue.On(next);
        return due is null ? null : new TaskItem(SuccessorId(predecessorId), Template.ListId, Template.Title, Template.Note,
            due, Template.IsImportant, Template.Position, null, recurrence, predecessorId);
    }

    private DateOnly? NextDate()
    {
        if (Frequency == RecurrenceFrequency.Monthly)
        {
            var monthIndex = (ScheduledDate.Year - 1) * 12 + ScheduledDate.Month - 1 + Interval;
            var year = monthIndex / 12 + 1;
            var month = monthIndex % 12 + 1;
            return year <= 9999 ? new DateOnly(year, month, Math.Min(MonthDay, DateTime.DaysInMonth(year, month))) : null;
        }

        var day = ScheduledDate.DayNumber;
        if (Frequency == RecurrenceFrequency.Weekly)
        {
            var weekday = ((int)ScheduledDate.DayOfWeek + 6) % 7;
            var weekStart = day - weekday;
            for (var index = weekday + 1; index < 7; index++)
            {
                if (((int)Days & (1 << index)) != 0) return FromDayNumber(weekStart + index);
            }
            for (var index = 0; index < 7; index++)
            {
                if (((int)Days & (1 << index)) != 0) return FromDayNumber(weekStart + Interval * 7 + index);
            }
        }
        return FromDayNumber(day + Interval);
    }

    private static DateOnly? FromDayNumber(int dayNumber) =>
        dayNumber <= DateOnly.MaxValue.DayNumber ? DateOnly.FromDayNumber(dayNumber) : null;

    private static TaskDue? TimedDue(DateOnly date, TimeOnly time, string zoneId)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId);
        var local = date.ToDateTime(time, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(local))
        {
            // Advance from the start of the missing minute to the next valid wall-clock minute.
            local = date.ToDateTime(new TimeOnly(time.Hour, time.Minute), DateTimeKind.Unspecified);
            while (zone.IsInvalidTime(local))
            {
                if (DateTime.MaxValue.Ticks - local.Ticks < TimeSpan.TicksPerMinute) return null;
                local = local.AddMinutes(1);
            }
        }
        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        var utcTicks = local.Ticks - offset.Ticks;
        return utcTicks >= DateTime.MinValue.Ticks && utcTicks <= DateTime.MaxValue.Ticks
            ? new TaskDue(null, new DateTimeOffset(local, offset), zoneId) : null;
    }
}
