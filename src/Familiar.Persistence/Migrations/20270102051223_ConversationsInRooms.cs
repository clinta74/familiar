using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Familiar.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ConversationsInRooms : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "summary",
                table: "tool_invocations",
                type: "character varying(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "copy_of",
                table: "messages",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "speaker_id",
                table: "conversations",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_conversations_speaker_id",
                table: "conversations",
                column: "speaker_id");

            migrationBuilder.AddForeignKey(
                name: "fk_conversations_speakers_speaker_id",
                table: "conversations",
                column: "speaker_id",
                principalTable: "speakers",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_conversations_speakers_speaker_id",
                table: "conversations");

            migrationBuilder.DropIndex(
                name: "ix_conversations_speaker_id",
                table: "conversations");

            migrationBuilder.DropColumn(
                name: "summary",
                table: "tool_invocations");

            migrationBuilder.DropColumn(
                name: "copy_of",
                table: "messages");

            migrationBuilder.DropColumn(
                name: "speaker_id",
                table: "conversations");
        }
    }
}
