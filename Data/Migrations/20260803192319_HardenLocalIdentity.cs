using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Integracao.ControlID.PoC.Data.Migrations
{
    /// <inheritdoc />
    public partial class HardenLocalIdentity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Users_Username",
                table: "Users");

            migrationBuilder.AddColumn<string>(
                name: "NormalizedEmail",
                table: "Users",
                type: "TEXT",
                maxLength: 254,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "NormalizedUsername",
                table: "Users",
                type: "TEXT",
                maxLength: 128,
                nullable: false,
                defaultValue: "");

            migrationBuilder.Sql(
                """
                CREATE TEMP TABLE poc_initial_identity_conflict_check (
                    HasConflict INTEGER CONSTRAINT ReviewNormalizedAccountCollisions CHECK (HasConflict = 0)
                );
                INSERT INTO poc_initial_identity_conflict_check
                SELECT EXISTS (
                    SELECT 1 FROM (
                        SELECT Id, poc_normalize_identity(Username) AS Identifier FROM Users
                        UNION ALL
                        SELECT Id, poc_normalize_identity(Email) FROM Users
                    )
                    GROUP BY Identifier HAVING COUNT(DISTINCT Id) > 1
                );
                DROP TABLE poc_initial_identity_conflict_check;
                UPDATE Users
                SET NormalizedUsername = poc_normalize_identity(Username),
                    NormalizedEmail = poc_normalize_identity(Email);
                """);

            migrationBuilder.CreateIndex(
                name: "UX_Users_NormalizedEmail",
                table: "Users",
                column: "NormalizedEmail",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UX_Users_NormalizedUsername",
                table: "Users",
                column: "NormalizedUsername",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "UX_Users_NormalizedEmail",
                table: "Users");

            migrationBuilder.DropIndex(
                name: "UX_Users_NormalizedUsername",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "NormalizedEmail",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "NormalizedUsername",
                table: "Users");

            migrationBuilder.CreateIndex(
                name: "IX_Users_Username",
                table: "Users",
                column: "Username");
        }
    }
}
