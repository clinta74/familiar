using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Familiar.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class Speakers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "home_account_id",
                table: "households",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "speakers",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuidv7()"),
                    account_id = table.Column<Guid>(type: "uuid", nullable: false),
                    device_id = table.Column<Guid>(type: "uuid", nullable: true),
                    name = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    room = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: true),
                    wake_words = table.Column<List<string>>(type: "text[]", nullable: false),
                    volume = table.Column<int>(type: "integer", nullable: false),
                    sounds = table.Column<bool>(type: "boolean", nullable: false),
                    follow_up = table.Column<bool>(type: "boolean", nullable: false),
                    microphone = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    loudspeaker = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    revision = table.Column<int>(type: "integer", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    applied_revision = table.Column<int>(type: "integer", nullable: false),
                    version = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    devices_json = table.Column<string>(type: "jsonb", nullable: false),
                    problem = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    reported_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_speakers", x => x.id);
                    table.ForeignKey(
                        name: "fk_speakers_access_tokens_device_id",
                        column: x => x.device_id,
                        principalTable: "access_tokens",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "fk_speakers_accounts_account_id",
                        column: x => x.account_id,
                        principalTable: "accounts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "wake_words",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "uuidv7()"),
                    account_id = table.Column<Guid>(type: "uuid", nullable: false),
                    phrase = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    model = table.Column<byte[]>(type: "bytea", nullable: false),
                    sha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    cutoff = table.Column<double>(type: "double precision", nullable: false),
                    window = table.Column<int>(type: "integer", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_wake_words", x => x.id);
                    table.ForeignKey(
                        name: "fk_wake_words_accounts_account_id",
                        column: x => x.account_id,
                        principalTable: "accounts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_households_home_account_id",
                table: "households",
                column: "home_account_id");

            migrationBuilder.CreateIndex(
                name: "ix_speakers_account_id",
                table: "speakers",
                column: "account_id");

            migrationBuilder.CreateIndex(
                name: "ix_speakers_device_id",
                table: "speakers",
                column: "device_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_wake_words_account_id",
                table: "wake_words",
                column: "account_id");

            migrationBuilder.AddForeignKey(
                name: "fk_households_accounts_home_account_id",
                table: "households",
                column: "home_account_id",
                principalTable: "accounts",
                principalColumn: "id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_households_accounts_home_account_id",
                table: "households");

            migrationBuilder.DropTable(
                name: "speakers");

            migrationBuilder.DropTable(
                name: "wake_words");

            migrationBuilder.DropIndex(
                name: "ix_households_home_account_id",
                table: "households");

            migrationBuilder.DropColumn(
                name: "home_account_id",
                table: "households");
        }
    }
}
