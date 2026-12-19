using Integracao.ControlID.PoC.Services.Observability;

namespace Integracao.ControlID.PoC.Tests.Services.Observability;

[Collection(nameof(OperationalMetricsCollection))]
public sealed class CapacityFailureTests : IDisposable
{
    public CapacityFailureTests() => OperationalMetrics.ResetForTests();

    public void Dispose() => OperationalMetrics.ResetForTests();

    [Fact]
    public void Mount_selection_respects_directory_boundaries_case_and_nested_volumes()
    {
        var root = Path.GetPathRoot(Path.GetFullPath("."))!;
        var data = Path.Combine(root, "data");
        var nested = Path.Combine(data, "logs");
        string[] mounts = [nested, root, data + Path.DirectorySeparatorChar];
        (long Total, long Free)? Read(string path, bool ignoreCase = false) =>
            RuntimeCapacityMetricsProvider.ReadMountedDisk(path, mounts, ignoreCase, m => m, _ => true,
                m => m == nested ? (500, 30) : m == root ? (700, 40) : (100, 10));

        Assert.Equal((500L, 30L), Read(nested));
        Assert.Equal((500L, 30L), Read(Path.Combine(nested, "archive")));
        Assert.Equal((700L, 40L), Read(data + "base"));
        Assert.Equal((100L, 10L), Read(data));
        var upper = Path.Combine(root, "DATA", "logs");
        Assert.Equal((500L, 30L), Read(upper, true));
        Assert.Equal((700L, 40L), Read(upper));
        Assert.Null(RuntimeCapacityMetricsProvider.ReadMountedDisk<string>(root, [data], false, m => m,
            _ => throw new InvalidOperationException(), _ => throw new InvalidOperationException()));
    }

    [Fact]
    public void Offline_child_volume_is_never_measured_or_replaced_with_parent_capacity()
    {
        var root = Path.GetPathRoot(Path.GetFullPath("."))!;
        var child = Path.Combine(root, "volume");
        var checkedVolumes = new List<string>();
        var result = RuntimeCapacityMetricsProvider.ReadMountedDisk<string>(
            Path.Combine(child, "logs"), [root, child], false, m => m, m =>
            {
                checkedVolumes.Add(m);
                return m == root;
            }, _ => throw new InvalidOperationException());
        Assert.Null(result);
        Assert.Equal(child, Assert.Single(checkedVolumes));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InterruptedScan_RetainsPartialBytesAndFlagsIncompleteMeasurement(bool denied)
    {
        IEnumerable<string> Interrupted()
        {
            yield return "first";
            if (denied)
                throw new UnauthorizedAccessException();
            throw new IOException();
        }

        var partial = RuntimeCapacityMetricsProvider.MeasureStorage(Interrupted(), 100, _ => 42);
        Assert.Equal(42, partial.Bytes);
        Assert.True(partial.Truncated);
        var empty = RuntimeCapacityMetricsProvider.MeasureStorage([], 100, _ => throw new InvalidOperationException());
        Assert.False(empty.Truncated);
        Assert.Equal(0, empty.Bytes);
    }

    [Fact]
    public void Limit_DoesNotReadMetadataFromTheNextFile()
    {
        var result = RuntimeCapacityMetricsProvider.MeasureStorage(["first", "next"], 1,
            path => path == "first" ? 18 : throw new InvalidOperationException());
        Assert.True(result.Truncated);
        Assert.Equal(18, result.Bytes);
    }

    [Theory]
    [InlineData("io")]
    [InlineData("denied")]
    [InlineData("invalid")]
    [InlineData("missing")]
    [InlineData("empty")]
    public void DiskFailure_InvalidatesPreviousMeasurementWithoutPublishingPath(string fault)
    {
        const string path = "private-fixture";
        RuntimeCapacityMetricsProvider.RecordDiskCapacity("logs", path, _ => (300, 100));
        var first = OperationalMetrics.CaptureSnapshot();
        Assert.Equal(33.333, Assert.Single(first.Gauges, g => g.Name.EndsWith(".percent", StringComparison.Ordinal)).Value);
        Assert.Equal(1, Assert.Single(first.Gauges, g => g.Name.EndsWith(".available", StringComparison.Ordinal)).Value);

        RuntimeCapacityMetricsProvider.RecordDiskCapacity("logs", path, _ => fault switch
        {
            "io" => throw new IOException(path),
            "denied" => throw new UnauthorizedAccessException(path),
            "invalid" => throw new ArgumentException(path),
            "missing" => null,
            "empty" => (0, 0),
            _ => throw new InvalidOperationException()
        });

        var failed = OperationalMetrics.CaptureSnapshot();
        Assert.Equal(0, Assert.Single(failed.Gauges, g => g.Name.EndsWith(".available", StringComparison.Ordinal)).Value);
        Assert.DoesNotContain(path, PrometheusMetricsWriter.Format(failed));
    }
}
