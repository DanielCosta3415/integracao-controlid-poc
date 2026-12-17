using Integracao.ControlID.PoC.Data.Migrations;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace Integracao.ControlID.PoC.Tests.Data;

// Inspect EF plans only: no migration is executed against a database.
public sealed class MigrationPlanTests
{
    [Theory]
    [InlineData("TABLE")]
    [InlineData("INDEX")]
    public void Rollback_targets_only_objects_created_by_the_same_migration(string kind)
    {
        Migration migration = kind == "TABLE" ? new InitialLocalSchema() : new AddOperationalIndexes();
        var create = $"CREATE {kind} IF NOT EXISTS ";
        var drop = $"DROP {kind} IF EXISTS ";
        var expected = migration.UpOperations.Select(operation =>
        {
            var sql = Assert.IsType<SqlOperation>(operation).Sql.TrimStart();
            Assert.StartsWith(create, sql);
            return drop + sql[create.Length..].Split(' ')[0] + ";";
        }).ToArray();
        var actual = migration.DownOperations.Select(op => Assert.IsType<SqlOperation>(op).Sql);
        Assert.NotEmpty(expected);
        Assert.Equal(expected.Length, expected.Distinct().Count());
        Assert.Equal(expected.Order(), actual.Order());
    }

    [Fact]
    public void Identity_rollback_restores_original_index_without_rewriting_users()
    {
        Assert.Empty(new ReconcileLocalIdentityNormalization().DownOperations);
        var plan = new HardenLocalIdentity().DownOperations;
        Assert.Equal(5, plan.Count);
        foreach (var suffix in new[] { "Email", "Username" })
        {
            var index = Assert.Single(plan.OfType<DropIndexOperation>(), op => op.Name == "UX_Users_Normalized" + suffix);
            var column = Assert.Single(plan.OfType<DropColumnOperation>(), op => op.Name == "Normalized" + suffix);
            Assert.Equal("Users", index.Table);
            Assert.Equal("Users", column.Table);
        }
        var original = Assert.IsType<CreateIndexOperation>(plan.Last());
        Assert.Equal("Users", original.Table);
        Assert.Equal("IX_Users_Username", original.Name);
        Assert.Equal("Username", Assert.Single(original.Columns));
        Assert.False(original.IsUnique);
        var roles = new AddLocalUserRoles().DownOperations;
        Assert.Collection(roles,
            op => Assert.Equal("IX_Users_Role", Assert.IsType<DropIndexOperation>(op).Name),
            op => Assert.Equal("Role", Assert.IsType<DropColumnOperation>(op).Name));
    }
}
