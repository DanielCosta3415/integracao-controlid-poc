using System.Data.Common;
using Integracao.ControlID.PoC.Models.Security;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Integracao.ControlID.PoC.Services.Database;

internal sealed class SqliteIdentityNormalizationInterceptor : DbConnectionInterceptor
{
    internal static readonly SqliteIdentityNormalizationInterceptor Instance = new();

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
        => Register(connection);

    public override Task ConnectionOpenedAsync(
        DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        Register(connection);
        return Task.CompletedTask;
    }

    internal static void Register(DbConnection connection)
    {
        if (connection is SqliteConnection sqlite)
            sqlite.CreateFunction<string, string>("poc_normalize_identity", LocalIdentityPolicy.NormalizeIdentifier, isDeterministic: true);
    }
}
