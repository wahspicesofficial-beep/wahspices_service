using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace WahSpices.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddSalesAreas : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "SalesAreaId",
                table: "SalesOrders",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SalespersonId",
                table: "SalesOrders",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SalesAreaId",
                table: "RetailClients",
                type: "int",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "SalesAreas",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    Name = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Code = table.Column<string>(type: "nvarchar(30)", maxLength: 30, nullable: true),
                    City = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    Description = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    IsActive = table.Column<bool>(type: "bit", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false),
                    CreatedBy = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    UpdatedBy = table.Column<string>(type: "nvarchar(max)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SalesAreas", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "SalesAreaMembers",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    SalesAreaId = table.Column<int>(type: "int", nullable: false),
                    AdminUserId = table.Column<int>(type: "int", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "datetime2", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "datetime2", nullable: true),
                    IsDeleted = table.Column<bool>(type: "bit", nullable: false),
                    CreatedBy = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    UpdatedBy = table.Column<string>(type: "nvarchar(max)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SalesAreaMembers", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SalesAreaMembers_SalesAreas_SalesAreaId",
                        column: x => x.SalesAreaId,
                        principalTable: "SalesAreas",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SalesOrders_SalesAreaId",
                table: "SalesOrders",
                column: "SalesAreaId");

            migrationBuilder.CreateIndex(
                name: "IX_SalesOrders_SalespersonId",
                table: "SalesOrders",
                column: "SalespersonId");

            migrationBuilder.CreateIndex(
                name: "IX_RetailClients_SalesAreaId",
                table: "RetailClients",
                column: "SalesAreaId");

            migrationBuilder.CreateIndex(
                name: "IX_SalesAreaMembers_AdminUserId",
                table: "SalesAreaMembers",
                column: "AdminUserId");

            migrationBuilder.CreateIndex(
                name: "IX_SalesAreaMembers_SalesAreaId_AdminUserId",
                table: "SalesAreaMembers",
                columns: new[] { "SalesAreaId", "AdminUserId" });

            migrationBuilder.CreateIndex(
                name: "IX_SalesAreas_Name",
                table: "SalesAreas",
                column: "Name");

            migrationBuilder.AddForeignKey(
                name: "FK_RetailClients_SalesAreas_SalesAreaId",
                table: "RetailClients",
                column: "SalesAreaId",
                principalTable: "SalesAreas",
                principalColumn: "Id");

            migrationBuilder.AddForeignKey(
                name: "FK_SalesOrders_SalesAreas_SalesAreaId",
                table: "SalesOrders",
                column: "SalesAreaId",
                principalTable: "SalesAreas",
                principalColumn: "Id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_RetailClients_SalesAreas_SalesAreaId",
                table: "RetailClients");

            migrationBuilder.DropForeignKey(
                name: "FK_SalesOrders_SalesAreas_SalesAreaId",
                table: "SalesOrders");

            migrationBuilder.DropTable(
                name: "SalesAreaMembers");

            migrationBuilder.DropTable(
                name: "SalesAreas");

            migrationBuilder.DropIndex(
                name: "IX_SalesOrders_SalesAreaId",
                table: "SalesOrders");

            migrationBuilder.DropIndex(
                name: "IX_SalesOrders_SalespersonId",
                table: "SalesOrders");

            migrationBuilder.DropIndex(
                name: "IX_RetailClients_SalesAreaId",
                table: "RetailClients");

            migrationBuilder.DropColumn(
                name: "SalesAreaId",
                table: "SalesOrders");

            migrationBuilder.DropColumn(
                name: "SalespersonId",
                table: "SalesOrders");

            migrationBuilder.DropColumn(
                name: "SalesAreaId",
                table: "RetailClients");
        }
    }
}
