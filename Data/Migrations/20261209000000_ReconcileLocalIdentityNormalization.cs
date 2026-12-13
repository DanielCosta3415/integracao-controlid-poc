using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Integracao.ControlID.PoC.Data.Migrations;

[DbContext(typeof(IntegracaoControlIDContext))]
[Migration("20261209000000_ReconcileLocalIdentityNormalization")]
public sealed class ReconcileLocalIdentityNormalization : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TEMP TABLE poc_identity_conflict_check (
                HasConflict INTEGER CONSTRAINT ReviewNormalizedAccountCollisions CHECK (HasConflict = 0)
            );
            INSERT INTO poc_identity_conflict_check
            SELECT EXISTS (
                SELECT 1 FROM (
                    SELECT Id, poc_normalize_identity(Username) AS Identifier FROM Users
                    UNION ALL
                    SELECT Id, poc_normalize_identity(Email) FROM Users
                )
                GROUP BY Identifier HAVING COUNT(DISTINCT Id) > 1
            );
            DROP TABLE poc_identity_conflict_check;
            DROP INDEX UX_Users_NormalizedEmail;
            DROP INDEX UX_Users_NormalizedUsername;
            UPDATE Users
            SET NormalizedUsername = poc_normalize_identity(Username),
                NormalizedEmail = poc_normalize_identity(Email);
            CREATE UNIQUE INDEX UX_Users_NormalizedEmail ON Users(NormalizedEmail);
            CREATE UNIQUE INDEX UX_Users_NormalizedUsername ON Users(NormalizedUsername);
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // The normalized values are safe for the preceding schema and account lookup.
    }
}
