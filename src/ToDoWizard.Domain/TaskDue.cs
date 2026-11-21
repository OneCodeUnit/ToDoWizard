namespace ToDoWizard.Domain;

public sealed record TaskDue
{
    public DateOnly? Date { get; }
    public DateTimeOffset? Instant { get; }
    public string? TimeZoneId { get; }

    public TaskDue(DateOnly? date, DateTimeOffset? instant, string? timeZoneId)
    {
        if (date.HasValue ? instant.HasValue || timeZoneId is not null
            : !instant.HasValue || string.IsNullOrWhiteSpace(timeZoneId))
        {
            throw new ArgumentException("A due date requires either a calendar date or an instant with a time zone.");
        }

        Date = date;
        Instant = instant?.ToUniversalTime();
        TimeZoneId = timeZoneId;
    }

    public static TaskDue On(DateOnly date) => new(date, null, null);

    public static TaskDue AtLocal(DateOnly date, TimeOnly time, TimeZoneInfo zone)
    {
        var local = date.ToDateTime(time, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(local))
        {
            throw new ArgumentException("This local time does not exist in the selected time zone.", nameof(time));
        }

        if (zone.IsAmbiguousTime(local))
        {
            throw new ArgumentException("This local time occurs twice in the selected time zone.", nameof(time));
        }

        var zoneId = TimeZoneInfo.TryConvertWindowsIdToIanaId(zone.Id, out var ianaId) ? ianaId : zone.Id;
        return new(null, new DateTimeOffset(local, zone.GetUtcOffset(local)), zoneId);
    }
}
