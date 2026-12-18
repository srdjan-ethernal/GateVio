using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Gatevio.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddStudies : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "InterventionDate",
                table: "Sites");

            migrationBuilder.DropColumn(
                name: "InterventionNote",
                table: "Sites");

            migrationBuilder.CreateTable(
                name: "Studies",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    SiteId = table.Column<int>(type: "INTEGER", nullable: false),
                    Title = table.Column<string>(type: "TEXT", nullable: false),
                    Intervention = table.Column<string>(type: "TEXT", nullable: false),
                    InterventionUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    WashoutDays = table.Column<int>(type: "INTEGER", nullable: false),
                    WindowDays = table.Column<int>(type: "INTEGER", nullable: false),
                    ControlSiteId = table.Column<int>(type: "INTEGER", nullable: true),
                    ControlRationale = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Studies", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Studies_Sites_ControlSiteId",
                        column: x => x.ControlSiteId,
                        principalTable: "Sites",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_Studies_Sites_SiteId",
                        column: x => x.SiteId,
                        principalTable: "Sites",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Studies_ControlSiteId",
                table: "Studies",
                column: "ControlSiteId");

            migrationBuilder.CreateIndex(
                name: "IX_Studies_SiteId",
                table: "Studies",
                column: "SiteId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Studies");

            migrationBuilder.AddColumn<DateTime>(
                name: "InterventionDate",
                table: "Sites",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "InterventionNote",
                table: "Sites",
                type: "TEXT",
                nullable: true);
        }
    }
}
