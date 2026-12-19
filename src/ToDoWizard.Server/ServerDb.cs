using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using ToDoWizard.Sync;

namespace ToDoWizard.Server;

public sealed class ServerDb(DbContextOptions<ServerDb> options)
    : IdentityUserContext<IdentityUser<Guid>, Guid>(options)
{
    internal DbSet<Device> Devices => Set<Device>();
    internal DbSet<Vault> Vaults => Set<Vault>();
    internal DbSet<StoredChange> Changes => Set<StoredChange>();
    internal DbSet<StoredSnapshot> Snapshots => Set<StoredSnapshot>();
    internal DbSet<DeviceCursor> DeviceSyncState => Set<DeviceCursor>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        base.OnModelCreating(model);
        model.Entity<IdentityUser<Guid>>().ToTable("Users");

        model.Entity<Device>(entity =>
        {
            entity.HasKey(x => new { x.UserId, x.Id });
            entity.HasOne<IdentityUser<Guid>>().WithMany().HasForeignKey(x => x.UserId);
            entity.Property(x => x.Name).HasMaxLength(80);
        });
        model.Entity<Vault>(entity =>
        {
            entity.HasIndex(x => x.UserId).IsUnique();
            entity.HasOne<IdentityUser<Guid>>().WithMany().HasForeignKey(x => x.UserId);
            entity.ToTable("Vaults", table => table.HasCheckConstraint("CK_Vaults_Head", "\"Head\" >= 0"));
        });
        model.Entity<StoredChange>(entity =>
        {
            entity.HasKey(x => new { x.VaultId, x.Position });
            entity.HasIndex(x => new { x.VaultId, x.OperationId }).IsUnique();
            entity.HasOne<Vault>().WithMany().HasForeignKey(x => x.VaultId);
            entity.ToTable("Changes", table =>
            {
                table.HasCheckConstraint("CK_Changes_Position", "\"Position\" > 0");
                table.HasCheckConstraint("CK_Changes_Envelope", """
                    "ProtocolVersion" = 1 AND "KeyVersion" > 0 AND octet_length("Nonce") = 12
                        AND octet_length("Ciphertext") BETWEEN 17 AND 131072
                    """);
            });
        });
        model.Entity<StoredSnapshot>(entity =>
        {
            entity.HasKey(x => new { x.VaultId, x.OperationId });
            entity.HasIndex(x => new { x.VaultId, x.Epoch, x.Position });
            entity.Property(x => x.FormatVersion).HasDefaultValue(0);
            entity.HasOne<Vault>().WithMany().HasForeignKey(x => x.VaultId);
            entity.ToTable("Snapshots", table =>
            {
                table.HasCheckConstraint("CK_Snapshots_Position", "\"Position\" >= 0");
                table.HasCheckConstraint("CK_Snapshots_Envelope", $"""
                    "ProtocolVersion" = 1 AND "KeyVersion" > 0 AND octet_length("Nonce") = 12
                        AND (("FormatVersion" = 0 AND octet_length("Ciphertext") BETWEEN 17 AND {SyncProtocol.MaxCiphertextBytes})
                        OR ("FormatVersion" = {SnapshotProtocol.FormatVersion} AND "Position" BETWEEN 1 AND {SnapshotProtocol.MaxOperations}
                        AND octet_length("Ciphertext") BETWEEN 17 AND {SnapshotProtocol.MaxCiphertextBytes}))
                    """);
            });
        });
        model.Entity<DeviceCursor>(entity =>
        {
            entity.HasKey(x => new { x.VaultId, x.DeviceId });
            entity.HasOne<Vault>().WithMany().HasForeignKey(x => x.VaultId);
            entity.HasOne<Device>().WithMany().HasForeignKey(x => new { x.UserId, x.DeviceId });
            entity.ToTable("DeviceSyncState", table => table.HasCheckConstraint("CK_DeviceSyncState_Position", "\"Position\" >= 0"));
        });
    }
}

internal sealed class Device
{
    public Guid UserId { get; init; }
    public Guid Id { get; init; }
    public required string Name { get; set; }
    public DateTimeOffset RegisteredAt { get; init; }
    public DateTimeOffset? RevokedAt { get; set; }
    public Guid? SessionId { get; set; }
}

internal sealed class Vault
{
    public Guid Id { get; init; }
    public Guid UserId { get; init; }
    public Guid Epoch { get; init; }
    public long Head { get; set; }
}

internal interface IStoredEnvelope
{
    Guid VaultId { get; }
    Guid OperationId { get; }
    Guid DeviceId { get; }
    int ProtocolVersion { get; }
    int KeyVersion { get; }
    byte[] Nonce { get; }
    byte[] Ciphertext { get; }
}

internal sealed class StoredChange : IStoredEnvelope
{
    public Guid VaultId { get; init; }
    public long Position { get; init; }
    public Guid OperationId { get; init; }
    public Guid DeviceId { get; init; }
    public int ProtocolVersion { get; init; }
    public int KeyVersion { get; init; }
    public required byte[] Nonce { get; init; }
    public required byte[] Ciphertext { get; init; }
}

internal sealed class StoredSnapshot : IStoredEnvelope
{
    public Guid VaultId { get; init; }
    public Guid Epoch { get; init; }
    public long Position { get; init; }
    public int FormatVersion { get; init; }
    public Guid OperationId { get; init; }
    public Guid DeviceId { get; init; }
    public int ProtocolVersion { get; init; }
    public int KeyVersion { get; init; }
    public required byte[] Nonce { get; init; }
    public required byte[] Ciphertext { get; init; }
}

internal sealed class DeviceCursor
{
    public Guid VaultId { get; init; }
    public Guid UserId { get; init; }
    public Guid DeviceId { get; init; }
    public Guid Epoch { get; set; }
    public long Position { get; set; }
}
