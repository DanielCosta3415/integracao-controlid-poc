internal readonly record struct StubArrival(StubState Device, StubDeviceProfile Profile, int DatasetSize,
    StubScenario Scenario, bool StrictContract, StubRequestStatistics Statistics);

internal sealed class StubRuntimeState(bool strictContract = false, int sessionLifetimeSeconds = 0, TimeProvider? clock = null)
{
    private readonly Dictionary<string, StubRequestStatistics> _requests = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _configurationGate = new();
    private readonly List<string> _firstRoutes = new(4);
    private long _arrivals;
    private long _probeQueryMismatches;
    private StubState _device = new(strictContract, sessionLifetimeSeconds, clock);
    private StubScenario _scenario = StubScenario.Normal;
    private StubDeviceProfile _profile = StubDeviceProfile.Default;
    private int _datasetSize = 1;

    public StubState Device => Volatile.Read(ref _device);
    public StubScenario Scenario => Volatile.Read(ref _scenario);
    public StubDeviceProfile Profile => Volatile.Read(ref _profile);
    public int DatasetSize => Volatile.Read(ref _datasetSize);
    public bool StrictContract { get; } = strictContract;

    public void ConfigureScenario(string? name, int? delayMs = null, string? endpoint = null, int? responseBytes = null)
    {
        var scenario = StubScenario.Create(name, delayMs, endpoint, responseBytes);
        Volatile.Write(ref _scenario, scenario);
    }

    public void Reset(int datasetSize, string? profileName)
    {
        StubDatasetFactory.ValidateSize(datasetSize);
        var profile = StubDeviceProfile.Resolve(profileName);
        var device = new StubState(StrictContract, sessionLifetimeSeconds, clock);
        StubDatasetFactory.Populate(device, datasetSize);

        lock (_configurationGate)
        {
            Volatile.Write(ref _device, device);
            Volatile.Write(ref _datasetSize, datasetSize);
            Volatile.Write(ref _profile, profile);
            Volatile.Write(ref _scenario, StubScenario.Normal);
            _requests.Clear();
            _firstRoutes.Clear();
            _arrivals = 0;
            _probeQueryMismatches = 0;
        }
    }

    public StubRequestStatistics RecordArrival(string path, IQueryCollection? query = null) =>
        BeginRequest(path, query).Statistics;

    public StubArrival BeginRequest(string path, IQueryCollection? query = null)
    {
        var label = StubContract.MetricLabel(path);
        // Capture the bounded probe sequence before delays or cancellation can reorder completions.
        lock (_configurationGate)
        {
            _arrivals++;
            // Observe before injecting faults: an expected error must not mask a malformed request.
            if (StrictContract && !MatchesProbeQuery(path, query ?? QueryCollection.Empty))
                _probeQueryMismatches++;
            if (_firstRoutes.Count < 4)
                _firstRoutes.Add(label);
            // Reset detaches this counter even if the request finishes in the next scenario.
            if (!_requests.TryGetValue(label, out var stats))
                _requests[label] = stats = new StubRequestStatistics();
            return new StubArrival(_device, _profile, _datasetSize, Scenario, StrictContract, stats);
        }
    }

    private bool MatchesProbeQuery(string path, IQueryCollection query) => path switch
    {
        "/login.fcgi" or "/system_information.fcgi" => query.Count == 0,
        "/session_is_valid.fcgi" or "/logout.fcgi" => _device.MatchesSession(query),
        _ => true
    };

    public object CreateStatus()
    {
        lock (_configurationGate)
            return CreateStatusSnapshot();
    }

    private object CreateStatusSnapshot()
    {
        var requests = _requests
            .OrderBy(static item => item.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                static item => item.Key,
                static item => item.Value.Snapshot(),
                StringComparer.OrdinalIgnoreCase);

        return new
        {
            simulator = "ControlIdDeviceStub",
            process_id = Environment.ProcessId,
            loopback_only = true,
            contract_mode = StrictContract ? "strict" : "permissive",
            evidence = "synthetic",
            scenario = Scenario,
            profile = Profile,
            dataset_size = DatasetSize,
            supported_dataset_sizes = StubDatasetFactory.SupportedSizes,
            first_routes = _firstRoutes.ToArray(),
            arrivals = _arrivals,
            probe_query_mismatches = _probeQueryMismatches,
            probe_session_active = _device.ProbeSessionActive,
            requests
        };
    }
}

internal sealed class StubRequestStatistics
{
    private readonly Lock _gate = new();
    private long _count;
    private long _totalTicks;
    private long _maxTicks;

    public void Record(TimeSpan elapsed)
    {
        var ticks = Math.Max(0, elapsed.Ticks);
        lock (_gate)
        {
            _count++;
            _totalTicks += ticks;
            _maxTicks = Math.Max(_maxTicks, ticks);
        }
    }

    public object Snapshot()
    {
        // Read one consistent sample, then compute outside the per-route lock.
        long count, totalTicks, maxTicks;
        lock (_gate)
            (count, totalTicks, maxTicks) = (_count, _totalTicks, _maxTicks);
        return new
        {
            count,
            average_ms = count == 0 ? 0 : Math.Round(TimeSpan.FromTicks(totalTicks / count).TotalMilliseconds, 3),
            max_ms = Math.Round(TimeSpan.FromTicks(maxTicks).TotalMilliseconds, 3)
        };
    }
}
