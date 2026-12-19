using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using ToDoWizard.Domain;

namespace ToDoWizard.Sync;

public enum EntityKind { Task, List }

public readonly record struct LogicalVersion(
    [property: JsonRequired, JsonConverter(typeof(DecimalInt64Converter))] long Counter,
    [property: JsonRequired] Guid DeviceId) : IComparable<LogicalVersion>
{
    public int CompareTo(LogicalVersion other)
    {
        var order = Counter.CompareTo(other.Counter);
        return order != 0 ? order : string.CompareOrdinal(DeviceId.ToString("D"), other.DeviceId.ToString("D"));
    }
}

public sealed record TaskPlacement([property: JsonRequired] Guid ListId, [property: JsonRequired] int Position);
public sealed record DueChange([property: JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] TaskDue? Value);
public sealed record CompletionChange([property: JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTimeOffset? Value);
public sealed record RecurrenceChange([property: JsonRequired, JsonIgnore(Condition = JsonIgnoreCondition.Never)] TaskRecurrence? Value);
public sealed record NoteChange([property: JsonRequired] string Text, [property: JsonRequired] ImmutableArray<LogicalVersion> Parents);

public sealed record TaskPatch(string? Title = null, NoteChange? Note = null, TaskPlacement? Placement = null,
    DueChange? Due = null, bool? Important = null, CompletionChange? Completion = null, RecurrenceChange? Recurrence = null,
    Guid? PredecessorId = null, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Advanced = false);

public sealed record ListPatch(string? Name = null, string? Color = null, string? Icon = null, int? Position = null);

public sealed record EntityMutation(
    [property: JsonRequired] EntityKind Entity, [property: JsonRequired] Guid EntityId,
    bool Delete = false, TaskPatch? Task = null, ListPatch? List = null)
{
    internal void Validate(LogicalVersion version)
    {
        if (EntityId == Guid.Empty || version.DeviceId == Guid.Empty || version.Counter <= 0 ||
            Entity is not (EntityKind.Task or EntityKind.List))
        {
            throw new SyncProtocolException("Invalid operation identity or logical version.");
        }

        if (Delete)
        {
            if (Task is not null || List is not null)
            {
                throw new SyncProtocolException("A deletion cannot contain field changes.");
            }
            return;
        }

        if (Entity == EntityKind.Task && Task is { } task && List is null && task != new TaskPatch())
        {
            ValidateTask(task, version, EntityId);
        }
        else if (Entity == EntityKind.List && List is { } list && Task is null && list != new ListPatch())
        {
            ValidateList(list);
        }
        else
        {
            throw new SyncProtocolException("The operation must include matching field changes.");
        }
    }

    private static void ValidateList(ListPatch list)
    {
        if (!ValidText(list.Name, TaskList.MaxNameLength) || !ValidText(list.Icon, TaskList.MaxIconLength) ||
            list.Position < 0 || list.Color is { } color &&
            (color.Length != 7 || color[0] != '#' || !color[1..].All(Uri.IsHexDigit)))
        {
            throw new SyncProtocolException("Invalid list fields.");
        }
    }

    private static void ValidateTask(TaskPatch task, LogicalVersion version, Guid entityId)
    {
        if (!ValidText(task.Title, TaskItem.MaxTitleLength) || task.Placement is { } placement &&
            (placement.ListId == Guid.Empty || placement.Position < 0) || task.Due?.Value?.TimeZoneId is { Length: > 128 })
        {
            throw new SyncProtocolException("Invalid task fields.");
        }

        if (task.Note is { } note &&
            (note.Text is null || note.Text.Length > TaskItem.MaxNoteLength || note.Parents.IsDefault ||
             note.Parents.Length > SyncProtocol.MaxNoteParents || note.Parents.Distinct().Count() != note.Parents.Length ||
             note.Parents.Any(parent => parent.DeviceId == Guid.Empty || parent.Counter <= 0 || parent.Counter >= version.Counter)))
        {
            throw new SyncProtocolException("Invalid note text or parent versions.");
        }

        if (task.PredecessorId is { } predecessor &&
            (predecessor == Guid.Empty || TaskRecurrence.SuccessorId(predecessor) != entityId ||
             task.Title is null || task.Note is not { Parents.IsEmpty: true } || task.Placement is null ||
             task.Due is null || task.Important is null || task.Completion is null || task.Recurrence is null))
        {
            throw new SyncProtocolException("An occurrence must have a matching predecessor and a complete baseline.");
        }
    }

    private static bool ValidText(string? value, int maxLength) => value is null ||
        !string.IsNullOrWhiteSpace(value) && value.Length <= maxLength;
}

public sealed record SyncOperation([property: JsonRequired] Guid Id, [property: JsonRequired] LogicalVersion Version,
    [property: JsonRequired] EntityMutation Mutation);

// This JSON is the plaintext given to the encryption layer.
public static class OperationPayload
{
    internal static readonly PayloadJsonContext Context = new(new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter<EntityKind>(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
    });

    public static byte[] Encode(SyncOperation operation)
    {
        if (operation.Id == Guid.Empty)
        {
            throw new SyncProtocolException("The operation ID is empty.");
        }

        operation.Mutation.Validate(operation.Version);
        return JsonSerializer.SerializeToUtf8Bytes(new OperationBody(operation.Version.Counter, operation.Mutation), Context.OperationBody);
    }

    public static SyncOperation Decode(OperationEnvelope envelope, ReadOnlySpan<byte> plaintext)
    {
        envelope.Validate(envelope.VaultId);
        try
        {
            var body = JsonSerializer.Deserialize(plaintext, Context.OperationBody);
            if (body?.Mutation is null)
            {
                throw new SyncProtocolException("The encrypted operation body is missing.");
            }

            var version = new LogicalVersion(body.Counter, envelope.DeviceId);
            body.Mutation.Validate(version);
            return new SyncOperation(envelope.OperationId, version, body.Mutation);
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException)
        {
            throw new SyncProtocolException("Invalid encrypted operation body.");
        }
    }
}

internal sealed record OperationBody(
    [property: JsonRequired, JsonConverter(typeof(DecimalInt64Converter))] long Counter,
    [property: JsonRequired] EntityMutation Mutation);

[JsonSerializable(typeof(OperationBody))]
[JsonSerializable(typeof(SyncOperation))]
[JsonSerializable(typeof(ImmutableArray<SyncOperation>))]
internal sealed partial class PayloadJsonContext : JsonSerializerContext;

public sealed class DecimalInt64Converter : JsonConverter<long>
{
    public override long Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var text = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
        if (!long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ||
            text != number.ToString(CultureInfo.InvariantCulture))
        {
            throw new JsonException("Expected a canonical decimal string.");
        }

        return number;
    }

    public override void Write(Utf8JsonWriter writer, long value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString(CultureInfo.InvariantCulture));
}
