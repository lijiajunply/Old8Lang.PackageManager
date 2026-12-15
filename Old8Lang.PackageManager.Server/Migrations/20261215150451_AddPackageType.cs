using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Old8Lang.PackageManager.Server.Migrations
{
    /// <inheritdoc />
    public partial class AddPackageType : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "PackageType",
                table: "Packages",
                type: "TEXT",
                maxLength: 32,
                nullable: false,
                defaultValue: "library");

            migrationBuilder.CreateIndex(
                name: "IX_Packages_PackageType",
                table: "Packages",
                column: "PackageType");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Packages_PackageType",
                table: "Packages");

            migrationBuilder.DropColumn(
                name: "PackageType",
                table: "Packages");
        }
    }
}
