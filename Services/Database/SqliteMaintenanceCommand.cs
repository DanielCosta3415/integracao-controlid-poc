using System.Security.Cryptography.X509Certificates;
using Integracao.ControlID.PoC.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Integracao.ControlID.PoC.Services.Database;

internal static class SqliteMaintenanceCommand
{
    internal static void Snapshot(string sourcePath, string destinationPath)
    {
        if (File.Exists(destinationPath))
            throw new IOException("The snapshot destination already exists.");

        using var source = Open(sourcePath, SqliteOpenMode.ReadOnly);
        using var destination = Open(destinationPath, SqliteOpenMode.ReadWriteCreate);
        source.BackupDatabase(destination);
        destination.Close();
    }

    internal static void VerifyBeforeMigration(string path)
    {
        using var connection = Open(path, SqliteOpenMode.ReadOnly);
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA integrity_check;";
        if (command.ExecuteScalar() as string != "ok")
            throw new InvalidDataException("The original snapshot failed the integrity check.");

        // A migração inicial poderia recriar tabelas ausentes e mascarar a perda.
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table';";
        using var reader = command.ExecuteReader();
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read())
            tables.Add(reader.GetString(0));
        string[] initial = ["AccessLogs", "AccessRules", "BiometricTemplates", "Cards", "ChangeLogs",
            "Configs", "Devices", "Groups", "Logos", "Logs", "MonitorEvents", "Photos", "PushCommands",
            "QRCodes", "Sessions", "Syncs", "Users"];
        if (!tables.IsSupersetOf(initial))
            throw new InvalidDataException("The snapshot does not contain the complete initial schema.");
    }

    internal static int Verify(string path, string? keyPath, string? certificatePath, string? passwordFile, string applicationName)
    {
        using var connection = Open(path, SqliteOpenMode.ReadOnly);
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA integrity_check;";
        if (!string.Equals(command.ExecuteScalar() as string, "ok", StringComparison.Ordinal))
            throw new InvalidDataException("SQLite integrity check failed.");

        command.CommandText = "PRAGMA foreign_key_check;";
        using (var violations = command.ExecuteReader())
        {
            if (violations.Read())
                throw new InvalidDataException("SQLite contains an invalid foreign key reference.");
        }

        using var context = new IntegracaoControlIDContext(
            new DbContextOptionsBuilder<IntegracaoControlIDContext>().UseSqlite(connection).Options,
            new SensitiveDataProtector(new EphemeralDataProtectionProvider()));
        foreach (var entity in context.Model.GetEntityTypes())
        {
            var table = entity.GetTableName();
            if (table is null)
                continue;

            var store = StoreObjectIdentifier.Table(table, entity.GetSchema());
            var columns = entity.GetProperties().Select(property => property.GetColumnName(store))
                .OfType<string>().Select(name => "src." + Quote(name)).Distinct();
            command.CommandText = $"SELECT {string.Join(", ", columns)} FROM {Quote(table)} AS src LIMIT 0;";
            using var shape = command.ExecuteReader();
        }

        foreach (var column in new[] { "NormalizedUsername", "NormalizedEmail" })
        {
            command.CommandText = $"""
                SELECT COUNT(*) FROM pragma_index_list('Users') AS idx
                WHERE idx.name = 'UX_Users_{column}' AND idx."unique" = 1 AND idx.partial = 0
                  AND (SELECT COUNT(*) FROM pragma_index_info(idx.name)) = 1
                  AND (SELECT name FROM pragma_index_info(idx.name)) = '{column}';
                """;
            if (Convert.ToInt32(command.ExecuteScalar()) != 1)
                throw new InvalidDataException($"The required unique index for {column} is missing or invalid.");
        }

        using var certificate = string.IsNullOrWhiteSpace(certificatePath) ? null : X509CertificateLoader.LoadPkcs12FromFile(
            certificatePath, passwordFile is null ? null : File.ReadAllText(passwordFile).TrimEnd('\r', '\n'),
            X509KeyStorageFlags.EphemeralKeySet);
        SensitiveDataProtector? protector = null;
        var verified = 0;
        foreach (var column in SensitiveDataColumnCatalog.All)
        {
            command.CommandText = $"SELECT {Quote(column.Column)} FROM {Quote(column.Table)} WHERE substr({Quote(column.Column)}, 1, 6) = 'dp:v1:';";
            using var rows = command.ExecuteReader();
            while (rows.Read())
            {
                if (protector is null)
                {
                    if (string.IsNullOrWhiteSpace(keyPath) || !Directory.Exists(keyPath))
                        throw new InvalidDataException("The recovery key ring is required for protected columns.");

                    protector = new SensitiveDataProtector(DataProtectionProvider.Create(
                        new DirectoryInfo(keyPath), builder =>
                        {
                            builder.SetApplicationName(applicationName).DisableAutomaticKeyGeneration();
                            if (certificate is not null)
                                builder.UnprotectKeysWithAnyCertificate(certificate);
                        }));
                }

                _ = protector.Unprotect(rows.GetString(0), column.Purpose);
                verified++;
            }
        }

        return verified;
    }

    private static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"") + "\"";

    private static SqliteConnection Open(string path, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(path),
            Mode = mode,
            Pooling = false,
            DefaultTimeout = 10
        }.ToString());
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }
}
