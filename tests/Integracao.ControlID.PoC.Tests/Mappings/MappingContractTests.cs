using Integracao.ControlID.PoC.Mappings;
using Integracao.ControlID.PoC.Models.ControlIDApi;
using Integracao.ControlID.PoC.Models.Database;

namespace Integracao.ControlID.PoC.Tests.Mappings;

public class MappingContractTests
{
    private static readonly DateTime Created = new(2024, 2, 29, 12, 30, 0, DateTimeKind.Utc);
    private static readonly DateTime Updated = Created.AddDays(1);

    [Fact]
    public void User_preserves_shared_fields_but_not_credentials_or_device_only_time_limits()
    {
        var user = new User
        {
            Id = 5000000001,
            Name = "Teste",
            Registration = "00042",
            Email = "test@example.invalid",
            Status = "active",
            CreatedAt = Created,
            UpdatedAt = Updated,
            BeginTime = 0,
            EndTime = 86400,
            Password = Guid.NewGuid().ToString(),
            Salt = Guid.NewGuid().ToString()
        };
        var local = user.ToLocal();
        Assert.Empty(local.PasswordHash);
        Assert.Empty(local.Salt);
        var restored = local.ToApi();
        Assert.Equal(user.Id, restored.Id);
        Assert.Equal(user.Name, restored.Name);
        Assert.Equal(user.Registration, restored.Registration);
        Assert.Equal(user.Email, restored.Email);
        Assert.Equal(user.Status, restored.Status);
        Assert.Equal(Created, restored.CreatedAt);
        Assert.Equal(Updated, restored.UpdatedAt);
        Assert.Empty(restored.Password);
        Assert.Empty(restored.Salt);
        var direct = user.ToViewModel();
        Assert.Equal(DateTime.UnixEpoch, direct.BeginTime);
        Assert.Equal(DateTime.UnixEpoch.AddDays(1), direct.EndTime);
        foreach (var view in new[] { direct, local.ToViewModel() })
        {
            Assert.Equal(user.Id, view.Id);
            Assert.Equal(user.Name, view.Name);
            Assert.Equal("00042", view.Registration);
            Assert.Equal(user.Email, view.Email);
            Assert.Equal(user.Status, view.Status);
            Assert.Equal(Created, view.CreatedAt);
            Assert.Equal(Updated, view.UpdatedAt);
        }
        Assert.Null(local.ToViewModel().BeginTime);
        Assert.Null(local.ToViewModel().EndTime);
    }

    [Fact]
    public void Missing_user_fields_do_not_produce_placeholder_dates_or_null_text_in_views()
    {
        var user = new User { Name = null!, Registration = null! };
        var legacy = new UserLocal { Name = null!, Registration = null!, Email = null!, Status = null! };
        var local = user.ToLocal();
        foreach (var view in new[] { user.ToViewModel(), legacy.ToViewModel(), local.ToViewModel() })
        {
            Assert.Equal(string.Empty, view.Name);
            Assert.Equal(string.Empty, view.Registration);
            Assert.Equal(string.Empty, view.Email);
            Assert.Equal(string.Empty, view.Status);
            Assert.Null(view.BeginTime);
            Assert.Null(view.EndTime);
        }
        Assert.Null(user.ToViewModel().CreatedAt);
    }

    [Fact]
    public void Device_round_trip_preserves_network_identity_and_last_contact()
    {
        var device = new Device
        {
            Id = 88,
            Name = "Simulador",
            IpAddress = "192.0.2.1",
            Status = "online",
            SerialNumber = "00123",
            RegisteredAt = Created,
            LastSeenAt = Updated
        };
        var result = device.ToLocal().ToApi();
        Assert.Equal(device.Id, result.Id);
        Assert.Equal(device.Name, result.Name);
        Assert.Equal(device.IpAddress, result.IpAddress);
        Assert.Equal(device.Status, result.Status);
        Assert.Equal(device.SerialNumber, result.SerialNumber);
        Assert.Equal(Created, result.RegisteredAt);
        Assert.Equal(Updated, result.LastSeenAt);
    }

    [Fact]
    public void Group_has_the_same_identity_in_storage_and_both_presentations()
    {
        var group = new Group { Id = 69, Name = "Recepção", Status = "active", CreatedAt = Created, UpdatedAt = Updated };
        var local = group.ToLocal();
        var result = local.ToApi();
        Assert.Equal(group.Id, result.Id);
        Assert.Equal(group.Name, result.Name);
        Assert.Equal(group.Status, result.Status);
        Assert.Equal(Created, result.CreatedAt);
        Assert.Equal(Updated, result.UpdatedAt);
        foreach (var view in new[] { group.ToViewModel(), local.ToViewModel() })
        {
            Assert.Equal(group.Id, view.Id);
            Assert.Equal(group.Name, view.Name);
        }
    }

    [Theory]
    [InlineData(null, null, null)]
    [InlineData(5000000002L, 43L, 4)]
    public void Log_keeps_optional_references_and_distinguishes_event_and_ingestion_times(long? user, long? device, int? portal)
    {
        var log = new AccessLog
        {
            Id = 77,
            Event = 7,
            UserId = user,
            DeviceId = device,
            PortalId = portal,
            Info = "Simulação",
            Time = Created.AddMinutes(-5),
            CreatedAt = Created,
            UpdatedAt = Updated
        };
        var local = log.ToLocal();
        var result = local.ToApi();
        Assert.Equal(Updated, result.UpdatedAt);
        foreach (var view in new[] { log.ToViewModel(), local.ToViewModel(), result.ToViewModel() })
        {
            Assert.Equal(log.Id, view.Id);
            Assert.Equal(user, view.UserId);
            Assert.Equal(device, view.DeviceId);
            Assert.Equal(portal, view.PortalId);
            Assert.Equal(log.Event, view.Event);
            Assert.Equal(log.Info, view.Info);
            Assert.Equal(log.Time, view.Time);
            Assert.Equal(Created, view.CreatedAt);
        }
    }

    [Fact]
    public void Missing_creation_times_default_to_utc_without_inventing_a_last_contact()
    {
        var start = DateTime.UtcNow;
        var device = new Device { Name = null!, IpAddress = null!, Status = null!, SerialNumber = null! }.ToLocal();
        var log = new AccessLog().ToLocal();
        var user = new User().ToLocal();
        var group = new Group().ToLocal();
        var end = DateTime.UtcNow;
        foreach (DateTime? time in new DateTime?[] { device.RegisteredAt, log.Time, log.CreatedAt, user.CreatedAt, group.CreatedAt })
        {
            Assert.NotNull(time);
            Assert.Equal(DateTimeKind.Utc, time.Value.Kind);
            Assert.InRange(time.Value, start, end);
        }
        Assert.Null(device.LastSeenAt);
        Assert.Null(log.UpdatedAt);
        Assert.Equal(string.Empty, device.Name);
        Assert.Equal(string.Empty, device.IpAddress);
        Assert.Equal(string.Empty, device.Status);
        Assert.Equal(string.Empty, device.SerialNumber);
    }
}
