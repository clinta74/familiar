using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Familiar.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class SharedListAndReminders : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<Guid>(
                name: "account_id",
                table: "shopping_items",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AddColumn<string>(
                name: "added_by",
                table: "shopping_items",
                type: "character varying(24)",
                maxLength: 24,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "household_id",
                table: "shopping_items",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "set_by",
                table: "scheduled_jobs",
                type: "character varying(24)",
                maxLength: 24,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "set_by_account_id",
                table: "scheduled_jobs",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_shopping_items_household_id_added_at",
                table: "shopping_items",
                columns: new[] { "household_id", "added_at" });

            migrationBuilder.AddCheckConstraint(
                name: "ck_shopping_items_one_list",
                table: "shopping_items",
                sql: "(account_id IS NULL) <> (household_id IS NULL)");

            migrationBuilder.CreateIndex(
                name: "ix_scheduled_jobs_set_by_account_id",
                table: "scheduled_jobs",
                column: "set_by_account_id");

            migrationBuilder.AddForeignKey(
                name: "fk_scheduled_jobs_accounts_set_by_account_id",
                table: "scheduled_jobs",
                column: "set_by_account_id",
                principalTable: "accounts",
                principalColumn: "id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "fk_shopping_items_households_household_id",
                table: "shopping_items",
                column: "household_id",
                principalTable: "households",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_scheduled_jobs_accounts_set_by_account_id",
                table: "scheduled_jobs");

            migrationBuilder.DropForeignKey(
                name: "fk_shopping_items_households_household_id",
                table: "shopping_items");

            migrationBuilder.DropIndex(
                name: "ix_shopping_items_household_id_added_at",
                table: "shopping_items");

            migrationBuilder.DropCheckConstraint(
                name: "ck_shopping_items_one_list",
                table: "shopping_items");

            migrationBuilder.DropIndex(
                name: "ix_scheduled_jobs_set_by_account_id",
                table: "scheduled_jobs");

            migrationBuilder.DropColumn(
                name: "added_by",
                table: "shopping_items");

            migrationBuilder.DropColumn(
                name: "household_id",
                table: "shopping_items");

            migrationBuilder.DropColumn(
                name: "set_by",
                table: "scheduled_jobs");

            migrationBuilder.DropColumn(
                name: "set_by_account_id",
                table: "scheduled_jobs");

            migrationBuilder.AlterColumn<Guid>(
                name: "account_id",
                table: "shopping_items",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);
        }
    }
}
