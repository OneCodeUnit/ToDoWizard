using System.Collections.Immutable;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ToDoWizard.Sync;

namespace ToDoWizard.Server;

internal static class SyncApi
{
    internal sealed record Upload(Guid? Epoch, [property: JsonRequired] OperationEnvelope[] Changes, bool Initialize = false);
    internal sealed record CursorUpdate([property: JsonRequired] Guid Epoch, [property: JsonRequired] long Position);

    public static void Map(RouteGroupBuilder api)
    {
        var vault = api.MapGroup("/sync/v1/vaults/{vaultId:guid}").RequireAuthorization();
        vault.AddEndpointFilter(AccessVaultAsync);
        vault.MapPost("/changes", AppendAsync);
        vault.MapGet("/changes", ReadAsync);
        vault.MapPost("/snapshots", SaveSnapshotAsync).WithMetadata(new RequestSizeLimitAttribute(SnapshotProtocol.MaxRequestBytes));
        vault.MapGet("/snapshots/latest", ReadSnapshotAsync);
        vault.MapPut("/cursor", SetCursorAsync);
    }

    private static async ValueTask<object?> AccessVaultAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var db = http.RequestServices.GetRequiredService<ServerDb>();
        var session = Session.Read(http);
        var vaultId = Guid.Parse((string)http.Request.RouteValues["vaultId"]!);
        var token = http.RequestAborted;
        await using var tx = await db.Database.BeginTransactionAsync(token);

        // A revocation or a new login must wait for requests already authorized here.
        var access = await db.Database.SqlQuery<int>($"""
            SELECT 1 AS "Value" FROM "Devices"
            WHERE "UserId" = {session.UserId} AND "Id" = {session.DeviceId}
                AND "RevokedAt" IS NULL AND "SessionId" = {session.Id}
            FOR SHARE
            """).ToListAsync(token);
        if (access.Count == 0)
        {
            return Api.Error(401, "unauthorized");
        }

        // The row lock serializes position allocation through COMMIT. Readers see one stable head.
        var vaultQuery = HttpMethods.IsGet(http.Request.Method)
            ? db.Vaults.FromSql($"""SELECT * FROM "Vaults" WHERE "Id" = {vaultId} AND "UserId" = {session.UserId} FOR SHARE""")
            : db.Vaults.FromSql($"""SELECT * FROM "Vaults" WHERE "Id" = {vaultId} AND "UserId" = {session.UserId} FOR UPDATE""");
        var vault = (await vaultQuery.ToListAsync(token)).SingleOrDefault();
        if (vault is null)
        {
            return Api.Error(404, "vault_not_found");
        }

        http.Items[typeof(Vault)] = vault;
        var result = await next(context);
        if (result is not IStatusCodeHttpResult { StatusCode: >= 400 })
        {
            await db.SaveChangesAsync(token);
            await tx.CommitAsync(token);
        }
        return result;
    }

    private static async Task<IResult> AppendAsync(Upload upload, HttpContext http, ServerDb db, CancellationToken token)
    {
        var vault = CurrentVault(http);
        var session = Session.Read(http);
        if (upload.Epoch is { } epoch && epoch != vault.Epoch)
        {
            return Api.Error(409, "journal_changed");
        }
        if (upload.Changes is not { Length: >= 1 and <= SyncProtocol.MaxChanges })
        {
            return Api.Error(400, "invalid_request");
        }
        if (upload.Initialize && upload.Changes.Length != 1)
        {
            return Api.Error(400, "invalid_request");
        }

        var size = 512;
        foreach (var envelope in upload.Changes)
        {
            if (ValidateEnvelope(envelope, vault.Id, session.DeviceId) is { } error) return error;
            size += envelope.WireSizeBound;
            if (size > SyncProtocol.MaxBodyBytes) return Api.Error(413, "payload_too_large");
        }

        var ids = upload.Changes.Select(envelope => envelope.OperationId).Distinct().ToArray();
        var existing = await db.Changes.Where(change => change.VaultId == vault.Id && ids.Contains(change.OperationId))
            .ToDictionaryAsync(change => change.OperationId, token);
        if (upload.Initialize && vault.Head != 0 &&
            (!existing.TryGetValue(ids[0], out var first) || first.Position != 1 || !SameEnvelope(first, upload.Changes[0])))
        {
            return Api.Error(409, "vault_initialized");
        }
        Dictionary<Guid, ConfirmedOperation> acknowledgements = [with(capacity: ids.Length)];
        foreach (var envelope in upload.Changes)
        {
            if (existing.TryGetValue(envelope.OperationId, out var saved))
            {
                if (!SameEnvelope(saved, envelope)) return Api.Error(409, "operation_conflict");
            }
            else
            {
                saved = new StoredChange
                {
                    VaultId = vault.Id, Position = checked(++vault.Head), OperationId = envelope.OperationId,
                    DeviceId = envelope.DeviceId, ProtocolVersion = envelope.ProtocolVersion, KeyVersion = envelope.KeyVersion,
                    Nonce = envelope.Nonce.ToArray(), Ciphertext = envelope.Ciphertext.ToArray(),
                };
                db.Changes.Add(saved);
                existing.Add(saved.OperationId, saved);
            }

            acknowledgements.TryAdd(saved.OperationId, new ConfirmedOperation(saved.OperationId, saved.Position));
        }
        return Results.Ok(new UploadReceipt(vault.Id, vault.Epoch, acknowledgements.Values.ToImmutableArray()));
    }

    private static async Task<IResult> ReadAsync(string? after, int? limit, Guid? epoch, HttpContext http, ServerDb db,
        CancellationToken token)
    {
        var vault = CurrentVault(http);
        if (epoch is { } expected && expected != vault.Epoch) return Api.Error(409, "journal_changed");
        var count = limit ?? SyncProtocol.MaxChanges;
        if (!Api.TryPosition(after ?? "0", out var position) || position > vault.Head ||
            (epoch is null && position != 0) || count is < 1 or > SyncProtocol.MaxChanges)
        {
            return Api.Error(400, "invalid_request");
        }

        var page = ImmutableArray.CreateBuilder<JournalEntry>();
        var size = 512;
        var changes = db.Changes.AsNoTracking().Where(change => change.VaultId == vault.Id && change.Position > position)
            .OrderBy(change => change.Position).Take(count).AsAsyncEnumerable();
        await foreach (var change in changes.WithCancellation(token))
        {
            var envelope = ToEnvelope(change);
            size += envelope.WireSizeBound;
            if (size > SyncProtocol.MaxBodyBytes) break;
            page.Add(new JournalEntry(change.Position, envelope));
        }
        return Results.Ok(new DownloadPage(vault.Id, vault.Epoch, position, vault.Head, page.ToImmutable()));
    }

    private static async Task<IResult> SaveSnapshotAsync(JournalSnapshot snapshot, HttpContext http, ServerDb db, CancellationToken token)
    {
        var vault = CurrentVault(http);
        if (snapshot.Epoch != vault.Epoch) return Api.Error(409, "journal_changed");
        if (snapshot.Position < 0 || snapshot.Position > vault.Head) return Api.Error(400, "invalid_request");
        var envelope = snapshot.Envelope;
        var deviceId = Session.Read(http).DeviceId;
        if (envelope is null || envelope.DeviceId != deviceId) return Api.Error(400, "invalid_request");
        try { snapshot.Validate(vault.Id); }
        catch (SyncProtocolException) { return Api.Error(400, "invalid_request"); }

        var saved = await db.Snapshots.FindAsync([vault.Id, envelope.OperationId], token);
        if (saved is not null)
        {
            if (saved.Epoch != snapshot.Epoch || saved.Position != snapshot.Position || saved.FormatVersion != snapshot.FormatVersion ||
                saved.DeviceId != deviceId || saved.ProtocolVersion != envelope.ProtocolVersion || saved.KeyVersion != envelope.KeyVersion ||
                !saved.Nonce.AsSpan().SequenceEqual(envelope.Nonce.AsSpan()) ||
                !saved.Ciphertext.AsSpan().SequenceEqual(envelope.Ciphertext.AsSpan()))
            {
                return Api.Error(409, "operation_conflict");
            }
            return snapshot.FormatVersion == 0 ? Results.Ok(snapshot) : Results.NoContent();
        }
        if (snapshot.FormatVersion == SnapshotProtocol.FormatVersion)
        {
            var applied = await db.DeviceSyncState.FindAsync([vault.Id, deviceId], token);
            if (applied is null || applied.Epoch != vault.Epoch || applied.Position < snapshot.Position)
            {
                return Api.Error(409, "snapshot_cursor_not_acknowledged");
            }
            if (await db.Snapshots.AnyAsync(item => item.VaultId == vault.Id && item.Epoch == vault.Epoch &&
                    item.FormatVersion == snapshot.FormatVersion && item.Position >= snapshot.Position, token))
            {
                return Results.NoContent();
            }
        }
        db.Snapshots.Add(new StoredSnapshot
        {
            VaultId = vault.Id, Epoch = vault.Epoch, Position = snapshot.Position, FormatVersion = snapshot.FormatVersion,
            OperationId = envelope.OperationId,
            DeviceId = envelope.DeviceId, ProtocolVersion = envelope.ProtocolVersion, KeyVersion = envelope.KeyVersion,
            Nonce = envelope.Nonce.ToArray(), Ciphertext = envelope.Ciphertext.ToArray(),
        });
        return snapshot.FormatVersion == 0 ? Results.Json(snapshot, statusCode: 201) : Results.StatusCode(201);
    }

    private static async Task<IResult> ReadSnapshotAsync(Guid? epoch, int? formatVersion, HttpContext http, ServerDb db,
        CancellationToken token)
    {
        var vault = CurrentVault(http);
        if (epoch is { } expected && expected != vault.Epoch) return Api.Error(409, "journal_changed");
        var saved = await db.Snapshots.AsNoTracking()
            .Where(item => item.VaultId == vault.Id && item.Epoch == vault.Epoch && item.Position <= vault.Head)
            .Where(item => formatVersion == null || item.FormatVersion == formatVersion)
            .OrderByDescending(item => item.Position).ThenBy(item => item.OperationId).FirstOrDefaultAsync(token);
        return saved is null ? Api.Error(404, "snapshot_not_found")
            : Results.Ok(new JournalSnapshot(saved.Epoch, saved.Position, new SnapshotEnvelope(saved.ProtocolVersion,
                saved.VaultId, saved.OperationId, saved.DeviceId, saved.KeyVersion, saved.Nonce.ToImmutableArray(),
                saved.Ciphertext.ToImmutableArray()), saved.FormatVersion));
    }

    private static async Task<IResult> SetCursorAsync(CursorUpdate update, HttpContext http, ServerDb db, CancellationToken token)
    {
        var vault = CurrentVault(http);
        var session = Session.Read(http);
        if (update.Epoch != vault.Epoch) return Api.Error(409, "journal_changed");
        if (update.Position < 0 || update.Position > vault.Head) return Api.Error(400, "invalid_request");

        var saved = await db.DeviceSyncState.FindAsync([vault.Id, session.DeviceId], token);
        if (saved is null)
        {
            db.DeviceSyncState.Add(new DeviceCursor { VaultId = vault.Id, UserId = session.UserId,
                DeviceId = session.DeviceId, Epoch = vault.Epoch, Position = update.Position });
        }
        else
        {
            saved.Position = saved.Epoch == vault.Epoch ? Math.Max(saved.Position, update.Position) : update.Position;
            saved.Epoch = vault.Epoch;
        }
        return Results.NoContent();
    }

    private static Vault CurrentVault(HttpContext http) => (Vault)http.Items[typeof(Vault)]!;

    private static IResult? ValidateEnvelope(OperationEnvelope? envelope, Guid vaultId, Guid deviceId)
    {
        if (envelope is null) return Api.Error(400, "invalid_request");
        if (envelope.ProtocolVersion != SyncProtocol.Version) return Api.Error(400, "unsupported_protocol");
        if (envelope.DeviceId != deviceId || envelope.Nonce.IsDefault || envelope.Nonce.Length != 12 ||
            envelope.Ciphertext.IsDefault || envelope.Ciphertext.Length <= 16)
        {
            return Api.Error(400, "invalid_request");
        }

        try
        {
            envelope.Validate(vaultId);
            return null;
        }
        catch (SyncProtocolException)
        {
            return Api.Error(400, "invalid_request");
        }
    }

    private static OperationEnvelope ToEnvelope(IStoredEnvelope value) => new(value.ProtocolVersion, value.VaultId,
        value.OperationId, value.DeviceId, value.KeyVersion, value.Nonce.ToImmutableArray(), value.Ciphertext.ToImmutableArray());

    private static bool SameEnvelope(IStoredEnvelope saved, OperationEnvelope envelope) =>
        saved.DeviceId == envelope.DeviceId && saved.ProtocolVersion == envelope.ProtocolVersion &&
        saved.KeyVersion == envelope.KeyVersion && saved.Nonce.AsSpan().SequenceEqual(envelope.Nonce.AsSpan()) &&
        saved.Ciphertext.AsSpan().SequenceEqual(envelope.Ciphertext.AsSpan());
}
