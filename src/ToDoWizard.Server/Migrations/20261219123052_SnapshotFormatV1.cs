using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ToDoWizard.Server.Migrations
{
    /// <inheritdoc />
    public partial class SnapshotFormatV1 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_Snapshots_Envelope",
                table: "Snapshots");

            migrationBuilder.AddColumn<int>(
                name: "FormatVersion",
                table: "Snapshots",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddCheckConstraint(
                name: "CK_Snapshots_Envelope",
                table: "Snapshots",
                sql: "\"ProtocolVersion\" = 1 AND \"KeyVersion\" > 0 AND octet_length(\"Nonce\") = 12\n    AND ((\"FormatVersion\" = 0 AND octet_length(\"Ciphertext\") BETWEEN 17 AND 131072)\n    OR (\"FormatVersion\" = 1 AND \"Position\" BETWEEN 1 AND 25000\n    AND octet_length(\"Ciphertext\") BETWEEN 17 AND 4194304))");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_Snapshots_Envelope",
                table: "Snapshots");

            migrationBuilder.DropColumn(
                name: "FormatVersion",
                table: "Snapshots");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Snapshots_Envelope",
                table: "Snapshots",
                sql: "\"ProtocolVersion\" = 1 AND \"KeyVersion\" > 0 AND octet_length(\"Nonce\") = 12\n    AND octet_length(\"Ciphertext\") BETWEEN 17 AND 131072");
        }
    }
}
