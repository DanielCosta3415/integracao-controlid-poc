internal sealed record StubDeviceProfile(
    string Name, string ProductName, string Firmware, string Serial, string DeviceId,
    string Variant, string License, int DoorCount, bool Catra = false, bool Gpio = false)
{
    private static readonly IReadOnlyDictionary<string, StubDeviceProfile> Profiles =
        new Dictionary<string, StubDeviceProfile>(StringComparer.OrdinalIgnoreCase)
        {
            ["idface"] = new("idface", "iDFace Stub", "6.2.0-stub", "1900001", "stub-idface", "base", "not-modeled", 1),
            ["idflex"] = new("idflex", "iDFlex Stub", "6.1.0-stub", "2900001", "stub-idflex", "base", "not-modeled", 1),
            ["idbox"] = new("idbox", "iDBox Stub", "5.9.0-stub", "3900001", "stub-idbox", "four-portals", "not-modeled", 4),
            ["legacy"] = new("legacy", "Control iD Legacy Stub", "4.0.0-stub", "4900001", "stub-legacy", "base", "not-modeled", 1),
            ["idblock-next"] = new("idblock-next", "iDBlock Next Stub", "0.0.0-stub", "5900001", "stub-idblock-next", "turnstile", "not-modeled", 0, Catra: true),
            ["iduhf"] = new("iduhf", "iDUHF Stub", "0.0.0-stub", "6900001", "stub-iduhf", "internal-relay", "not-modeled", 1),
            ["idface-max"] = new("idface-max", "iDFace Max Stub", "0.0.0-stub", "7900001", "stub-idface-max", "gpio", "not-modeled", 1, Gpio: true)
        };

    public static StubDeviceProfile Default => Profiles["idface"];
    public static IReadOnlyCollection<string> Names => Profiles.Keys.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    public static IEnumerable<StubDeviceProfile> Matrix => Names.Select(name => Profiles[name]);
    public string Evidence => "synthetic";

    public bool Supports(string path) => path switch
    {
        "/door_state.fcgi" => DoorCount > 0,
        "/get_catra_info.fcgi" => Catra,
        "/gpio_state.fcgi" => Gpio,
        _ => true
    };

    public static StubDeviceProfile Resolve(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return Default;

        if (Profiles.TryGetValue(name.Trim(), out var profile))
            return profile;

        throw new ArgumentOutOfRangeException(nameof(name), $"Perfil desconhecido: {name}.");
    }

    public object CreateSystemInformation(string idCloudCode)
    {
        return new
        {
            serial = Serial,
            version = Firmware,
            product_name = ProductName,
            iDCloud_code = idCloudCode,
            device_id = DeviceId,
            online = true,
            network = new
            {
                ip = "127.0.0.1",
                gateway = "127.0.0.1",
                netmask = "255.255.255.0",
                mac = "02:00:00:00:00:01"
            }
        };
    }
}
