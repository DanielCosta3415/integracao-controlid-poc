using System.Data.Common;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Integracao.ControlID.PoC.Services.Observability;

public static class RuntimeCapacityMetricsProvider
{
    private const string ProcessMemoryMetric = "controlid.runtime.process.memory.bytes";
    private const string ManagedHeapMetric = "controlid.runtime.managed_heap.bytes";
    private const string StorageLocalMetric = "controlid.runtime.storage.local.bytes";
    private const string DiskTotalMetric = "controlid.runtime.disk.total.bytes";
    private const string DiskFreeMetric = "controlid.runtime.disk.free.bytes";
    private const string DiskFreePercentMetric = "controlid.runtime.disk.free.percent";
    private const string StorageScanTruncatedMetric = "controlid.runtime.storage.scan.truncated";

    /// <summary>
    /// Records coarse local capacity gauges without exposing host names, file paths,
    /// connection strings or artifact names in metric labels.
    /// </summary>
    public static void RecordSnapshot(IServiceProvider services)
    {
        var configuration = services.GetService(typeof(IConfiguration)) as IConfiguration;
        var environment = services.GetService(typeof(IHostEnvironment)) as IHostEnvironment;
        var contentRoot = environment?.ContentRootPath ?? AppContext.BaseDirectory;
        var maxFilesPerScope = Math.Clamp(
            configuration?.GetValue<int?>("Observability:CapacityMaxFilesPerScope") ?? 10_000,
            100,
            100_000);

        OperationalMetrics.RecordGauge(ProcessMemoryMetric, Environment.WorkingSet, ("scope", "working_set"));
        OperationalMetrics.RecordGauge(ManagedHeapMetric, GC.GetTotalMemory(forceFullCollection: false), ("scope", "managed_heap"));

        RecordStorageSize("sqlite", ResolveSqliteFileSet(configuration, contentRoot), maxFilesPerScope);
        RecordStorageSize("logs", ResolvePath(contentRoot, configuration?["Logging:File:Path"] ?? "Logs"), maxFilesPerScope);
        RecordStorageSize("artifacts", ResolvePath(contentRoot, "artifacts"), maxFilesPerScope);
        RecordStorageSize("reports", ResolvePath(contentRoot, Path.Combine("docs", "historico", "relatorios")), maxFilesPerScope);

        RecordDiskCapacity("data", ResolveDirectoryForDisk(ResolveSqliteDataSource(configuration, contentRoot)));
        RecordDiskCapacity("logs", ResolvePath(contentRoot, configuration?["Logging:File:Path"] ?? "Logs"));
    }

    private static void RecordStorageSize(string scope, IEnumerable<string> paths, int maxFiles)
    {
        long total = 0;
        var truncated = false;
        foreach (var path in paths)
        {
            var result = GetPathSize(path, maxFiles);
            total += result.Bytes;
            truncated |= result.Truncated;
        }

        OperationalMetrics.RecordGauge(StorageLocalMetric, total, ("scope", scope));
        OperationalMetrics.RecordGauge(StorageScanTruncatedMetric, truncated ? 1 : 0, ("scope", scope));
    }

    private static void RecordStorageSize(string scope, string path, int maxFiles)
    {
        var result = GetPathSize(path, maxFiles);
        OperationalMetrics.RecordGauge(StorageLocalMetric, result.Bytes, ("scope", scope));
        OperationalMetrics.RecordGauge(StorageScanTruncatedMetric, result.Truncated ? 1 : 0, ("scope", scope));
    }

    private static (long Total, long Free)? ReadDisk(string path)
    {
        var directory = Path.GetFullPath(path);
        while (!Directory.Exists(directory) && Path.GetDirectoryName(directory) is { } parent)
            directory = parent;
        var drives = DriveInfo.GetDrives();
        var mount = SelectMount(directory, drives.Select(drive => drive.Name), OperatingSystem.IsWindows());
        var drive = Array.Find(drives, candidate => candidate.Name == mount);
        return drive is null || !drive.IsReady ? null : (drive.TotalSize, drive.AvailableFreeSpace);
    }

    internal static void RecordDiskCapacity(string scope, string path,
        Func<string, (long Total, long Free)?>? readDisk = null)
    {
        var available = false;
        try
        {
            var measurement = (readDisk ?? ReadDisk)(path);
            if (measurement is not { Total: > 0 } disk)
                return;

            OperationalMetrics.RecordGauge(DiskTotalMetric, disk.Total, ("scope", scope));
            OperationalMetrics.RecordGauge(DiskFreeMetric, disk.Free, ("scope", scope));
            OperationalMetrics.RecordGauge(
                DiskFreePercentMetric,
                Math.Round((double)disk.Free / disk.Total * 100, 3),
                ("scope", scope));
            available = true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return;
        }
        finally
        {
            OperationalMetrics.RecordGauge("controlid.runtime.disk.measurement.available", available ? 1 : 0, ("scope", scope));
        }
    }

    internal static string? SelectMount(string directory, IEnumerable<string> mounts, bool ignoreCase)
    {
        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return mounts.Where(mount =>
        {
            var normalized = Path.TrimEndingDirectorySeparator(mount);
            return directory.Equals(normalized, comparison) ||
                   directory.StartsWith(Path.EndsInDirectorySeparator(normalized)
                       ? normalized : normalized + Path.DirectorySeparatorChar, comparison);
        }).MaxBy(mount => mount.Length);
    }

    private static IEnumerable<string> ResolveSqliteFileSet(IConfiguration? configuration, string contentRoot)
    {
        var dataSource = ResolveSqliteDataSource(configuration, contentRoot);
        yield return dataSource;
        yield return dataSource + "-wal";
        yield return dataSource + "-shm";
    }

    private static string ResolveSqliteDataSource(IConfiguration? configuration, string contentRoot)
    {
        var connectionString = configuration?.GetConnectionString("DefaultConnection");
        if (string.IsNullOrWhiteSpace(connectionString))
            return ResolvePath(contentRoot, "integracao_controlid.db");

        try
        {
            var builder = new DbConnectionStringBuilder
            {
                ConnectionString = connectionString
            };

            if (builder.TryGetValue("Data Source", out var dataSource) ||
                builder.TryGetValue("DataSource", out dataSource))
            {
                return ResolvePath(contentRoot, Convert.ToString(dataSource) ?? "integracao_controlid.db");
            }
        }
        catch (ArgumentException)
        {
            return ResolvePath(contentRoot, "integracao_controlid.db");
        }

        return ResolvePath(contentRoot, "integracao_controlid.db");
    }

    private static string ResolvePath(string contentRoot, string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return contentRoot;

        return Path.IsPathRooted(path)
            ? Path.GetFullPath(path)
            : Path.GetFullPath(Path.Combine(contentRoot, path));
    }

    private static string ResolveDirectoryForDisk(string path)
    {
        if (Directory.Exists(path))
            return path;

        return Path.GetDirectoryName(path) ?? AppContext.BaseDirectory;
    }

    private static IEnumerable<string> EnumeratePaths(string path)
    {
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(path);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            // Optional paths, including SQLite sidecars, need not exist yet.
            yield break;
        }

        if ((attributes & FileAttributes.Directory) == 0)
        {
            yield return path;
            yield break;
        }

        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            yield return file;
    }

    private static PathSizeResult GetPathSize(string path, int maxFiles) =>
        MeasureStorage(EnumeratePaths(path), maxFiles, file => new FileInfo(file).Length);

    internal static PathSizeResult MeasureStorage(IEnumerable<string> paths, int maxFiles, Func<string, long> readLength)
    {
        long bytes = 0;
        try
        {
            var count = 0;
            foreach (var path in paths)
            {
                if (count++ >= maxFiles)
                    return new PathSizeResult(bytes, true);

                bytes += readLength(path);
            }

            return new PathSizeResult(bytes, false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new PathSizeResult(bytes, true);
        }
    }

    internal readonly record struct PathSizeResult(long Bytes, bool Truncated);
}
