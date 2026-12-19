using System.Text.Json;
using System.Text.Json.Serialization;
using ToDoWizard.Domain;
using ToDoWizard.Sync;

namespace ToDoWizard.Infrastructure.Browser;

public sealed record BrowserProfile(long Token = 0, Guid? VaultId = null, Guid? DeviceId = null, string? Name = null,
    int Pending = 0);

public sealed record BootstrapRecord(OperationEnvelope Envelope, bool ImportGuest);
public sealed record BootstrapSeed(BrowserJournal Journal, SyncOperation Operation);

public sealed record BrowserJournal(Guid? Epoch,
    [property: JsonConverter(typeof(DecimalInt64Converter))] long Cursor,
    [property: JsonConverter(typeof(DecimalInt64Converter))] long SnapshotPosition = 0);

public sealed record BrowserSyncSnapshot(long Stamp, BrowserJournal Journal, BrowserOutboxEntry[] Pending,
    SyncOperation[] Operations);

public sealed record BrowserOutboxEntry(Guid Id, long Revision, string? Store, Guid EntityId,
    JsonElement? Before, JsonElement? After, OperationEnvelope? Envelope);

public sealed record BrowserPreparedOperation(Guid Id, long Revision, OperationEnvelope? Envelope);

public sealed record BrowserProjectionRow<T>(Guid Id, T? Value, string[]? AlternateNotes = null);

public sealed record BrowserSyncCommit(BrowserJournal Journal, SyncOperation[] Operations,
    BrowserPreparedOperation[] Prepared, Guid[] Confirmed, BrowserProjectionRow<TaskItem>[] Tasks,
    BrowserProjectionRow<TaskList>[] Lists);
