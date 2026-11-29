using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AbpPlugin.SampleHost.Migrations
{
    /// <inheritdoc />
    public partial class AbpPlugin040 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "HeldAt",
                schema: "plugins",
                table: "plugins",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "HeldReason",
                schema: "plugins",
                table: "plugins",
                type: "character varying(2000)",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "HeldVersion",
                schema: "plugins",
                table: "plugins",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PreviousPackageBlob",
                schema: "plugins",
                table: "plugins",
                type: "character varying(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PreviousPackageHash",
                schema: "plugins",
                table: "plugins",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PreviousVersion",
                schema: "plugins",
                table: "plugins",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "UpgradeMigrated",
                schema: "plugins",
                table: "plugins",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "plugin_rollout_answers",
                schema: "plugins",
                columns: table => new
                {
                    RolloutId = table.Column<Guid>(type: "uuid", nullable: false),
                    ServerId = table.Column<Guid>(type: "uuid", nullable: false),
                    Stage = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    ServerName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Error = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    At = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_plugin_rollout_answers", x => new { x.RolloutId, x.ServerId, x.Stage });
                });

            migrationBuilder.CreateTable(
                name: "plugin_rollouts",
                schema: "plugins",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    PluginKey = table.Column<string>(type: "character varying(129)", maxLength: 129, nullable: false),
                    FromVersion = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    Version = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    PackageHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    PackageBlob = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    GoingBack = table.Column<bool>(type: "boolean", nullable: false),
                    StartedBy = table.Column<Guid>(type: "uuid", nullable: false),
                    Stage = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    StartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    EndedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Error = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_plugin_rollouts", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "plugin_servers",
                schema: "plugins",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    StartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    SeenAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_plugin_servers", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_plugin_rollouts_PluginKey_StartedAt",
                schema: "plugins",
                table: "plugin_rollouts",
                columns: new[] { "PluginKey", "StartedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "plugin_rollout_answers",
                schema: "plugins");

            migrationBuilder.DropTable(
                name: "plugin_rollouts",
                schema: "plugins");

            migrationBuilder.DropTable(
                name: "plugin_servers",
                schema: "plugins");

            migrationBuilder.DropColumn(
                name: "HeldAt",
                schema: "plugins",
                table: "plugins");

            migrationBuilder.DropColumn(
                name: "HeldReason",
                schema: "plugins",
                table: "plugins");

            migrationBuilder.DropColumn(
                name: "HeldVersion",
                schema: "plugins",
                table: "plugins");

            migrationBuilder.DropColumn(
                name: "PreviousPackageBlob",
                schema: "plugins",
                table: "plugins");

            migrationBuilder.DropColumn(
                name: "PreviousPackageHash",
                schema: "plugins",
                table: "plugins");

            migrationBuilder.DropColumn(
                name: "PreviousVersion",
                schema: "plugins",
                table: "plugins");

            migrationBuilder.DropColumn(
                name: "UpgradeMigrated",
                schema: "plugins",
                table: "plugins");
        }
    }
}
