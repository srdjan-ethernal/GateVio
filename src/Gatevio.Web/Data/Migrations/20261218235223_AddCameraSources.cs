using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Gatevio.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddCameraSources : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CameraSources",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    CustomerId = table.Column<int>(type: "INTEGER", nullable: false),
                    SiteId = table.Column<int>(type: "INTEGER", nullable: true),
                    Label = table.Column<string>(type: "TEXT", nullable: false),
                    Location = table.Column<string>(type: "TEXT", nullable: false),
                    Operator = table.Column<string>(type: "TEXT", nullable: false),
                    WidthPx = table.Column<int>(type: "INTEGER", nullable: false),
                    HeightPx = table.Column<int>(type: "INTEGER", nullable: false),
                    Fps = table.Column<double>(type: "REAL", nullable: false),
                    Codec = table.Column<string>(type: "TEXT", nullable: false),
                    SceneWidthM = table.Column<double>(type: "REAL", nullable: false),
                    View = table.Column<int>(type: "INTEGER", nullable: false),
                    IsPtz = table.Column<bool>(type: "INTEGER", nullable: false),
                    NightCapable = table.Column<bool>(type: "INTEGER", nullable: false),
                    Status = table.Column<int>(type: "INTEGER", nullable: false),
                    Note = table.Column<string>(type: "TEXT", nullable: false),
                    RegisteredUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CameraSources", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CameraSources_Customers_CustomerId",
                        column: x => x.CustomerId,
                        principalTable: "Customers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_CameraSources_Sites_SiteId",
                        column: x => x.SiteId,
                        principalTable: "Sites",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CameraSources_CustomerId",
                table: "CameraSources",
                column: "CustomerId");

            migrationBuilder.CreateIndex(
                name: "IX_CameraSources_SiteId",
                table: "CameraSources",
                column: "SiteId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CameraSources");
        }
    }
}
