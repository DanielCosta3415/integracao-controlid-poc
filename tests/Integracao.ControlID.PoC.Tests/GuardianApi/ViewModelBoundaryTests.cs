using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json;
using Integracao.ControlID.PoC.ViewModels.AccessLogs;
using Integracao.ControlID.PoC.ViewModels.Media;
using Integracao.ControlID.PoC.ViewModels.Session;
using Integracao.ControlID.PoC.ViewModels.Users;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.DependencyInjection;

namespace Integracao.ControlID.PoC.Tests.GuardianApi;

public sealed class ViewModelBoundaryTests
{
    [Theory]
    [InlineData(" ", "reader.invalid", "Username")]
    [InlineData("operator", "\t", "DeviceAddress")]
    public void SessionCreateAndEdit_RejectBlankRequiredFields(string username, string address, string field)
    {
        var create = new SessionCreateViewModel { Username = username, DeviceAddress = address };
        var edit = new SessionEditViewModel { Id = 7, Username = username, DeviceAddress = address };

        Assert.Equal(field, Assert.Single(Assert.Single(Validate(create)).MemberNames));
        Assert.Equal(field, Assert.Single(Assert.Single(Validate(edit)).MemberNames));
    }

    [Fact]
    public async Task SessionForms_BindOptionalExpiryAndCheckboxValues()
    {
        const string identity = "?Username=operator&DeviceAddress=reader.invalid";
        var create = new SessionCreateViewModel();
        Assert.True((await BindAsync(create, identity + "&Token=&ExpiresAt=")).IsValid);
        Assert.Null(create.Token);
        Assert.Null(create.ExpiresAt);

        var edit = new SessionEditViewModel();
        var state = await BindAsync(edit, identity +
            "&Id=4294967297&IsActive=true&IsActive=false&ExpiresAt=2030-06-01T12:00:00Z&Token=");
        Assert.True(state.IsValid);
        Assert.Equal(4294967297L, edit.Id);
        Assert.True(edit.IsActive);
        Assert.Equal(new DateTime(2030, 6, 1, 12, 0, 0, DateTimeKind.Utc), edit.ExpiresAt);
        Assert.Null(edit.Token);

        var confirmation = new SessionDeactivateViewModel();
        Assert.True((await BindAsync(confirmation, identity + "&Id=4294967297&IsActive=true")).IsValid);
        Assert.Equal(edit.Id, confirmation.Id);
        Assert.Equal(edit.IsActive, confirmation.IsActive);
        Assert.Equal(create.Username, confirmation.Username);
        Assert.Equal(create.DeviceAddress, confirmation.DeviceAddress);
    }

    [Fact]
    public async Task AccessLogFilter_BindsLargeIdentifiersAndDistinguishesZeroFromMissing()
    {
        var filter = new AccessLogFilterViewModel();
        var state = await BindAsync(filter,
            "?UserId=9007199254740993&DeviceId=4294967297&Event=0&StartDate=2028-02-29&EndDate=");

        Assert.True(state.IsValid);
        Assert.Equal(9007199254740993L, filter.UserId);
        Assert.Equal(4294967297L, filter.DeviceId);
        Assert.Equal(0, filter.Event);
        Assert.Equal(new DateTime(2028, 2, 29), filter.StartDate);
        Assert.Null(filter.EndDate);
    }

    [Theory]
    [InlineData("UserId", "9223372036854775808")]
    [InlineData("Event", "2147483648")]
    [InlineData("EndDate", "2027-02-29")]
    public async Task AccessLogFilter_ReportsConversionErrorsWithoutDroppingValidFields(string field, string value)
    {
        var filter = new AccessLogFilterViewModel();
        var state = await BindAsync(filter, $"?DeviceId=17&{field}={value}");

        Assert.False(state.IsValid);
        Assert.Single(state[field]!.Errors);
        Assert.Equal(17L, filter.DeviceId);
    }

    // Local web JSON contracts only; these are not device payloads.
    [Fact]
    public void SessionList_PreservesUtcLifetimeAndMissingToken()
    {
        var list = Read<SessionListViewModel>("""
            {"sessions":[{"id":4294967297,"username":"operator","deviceAddress":"reader.invalid",
              "isActive":true,"createdAt":"2030-01-01T23:55:00Z","expiresAt":"2030-01-02T00:05:00Z"}]}
            """);

        var session = Assert.Single(list.Sessions);
        Assert.Equal(DateTimeKind.Utc, session.CreatedAt.Kind);
        Assert.Equal(TimeSpan.FromMinutes(10), session.ExpiresAt - session.CreatedAt);
        Assert.Null(session.Token);
        var row = JsonSerializer.SerializeToElement(list, JsonSerializerOptions.Web).GetProperty("sessions")[0];
        Assert.Equal(4294967297L, row.GetProperty("id").GetInt64());
        Assert.Equal("operator", row.GetProperty("username").GetString());
        Assert.Equal("reader.invalid", row.GetProperty("deviceAddress").GetString());
        Assert.True(row.GetProperty("isActive").GetBoolean());
    }

    [Fact]
    public void UsersResponse_PreservesRegistrationAndOpenEndedUnixWindow()
    {
        var response = Read<UsersApiResponse>("""
            {"users":[{"id":"9007199254740993","registration":"00042","name":"Fixture",
              "userTypeId":3,"beginTime":2147483648,"endTime":null}]}
            """);

        var user = Assert.Single(response.Users);
        Assert.Equal(9007199254740993L, user.Id);
        Assert.Equal("00042", user.Registration);
        Assert.Equal("Fixture", user.Name);
        Assert.Equal(3, user.UserTypeId);
        Assert.Equal(2147483648L, user.BeginTime);
        Assert.Null(user.EndTime);
        Assert.Throws<JsonException>(() => Read<UsersApiResponse>("""{"users":[{"registration":42}]}"""));
    }

    [Fact]
    public void HashResponse_PreservesBase64PaddingAndDistinctSalt()
    {
        byte[] digest = [251, 255];
        byte[] salt = [0, 1, 2, 3];
        var json = JsonSerializer.Serialize(new { password = digest, salt });
        var response = Read<HashPasswordResponse>(json);

        Assert.Equal(digest, Convert.FromBase64String(response.Password));
        Assert.Equal(salt, Convert.FromBase64String(response.Salt));
    }

    [Fact]
    public void PhotoList_DistinguishesMissingTimestampFromUtcCapture()
    {
        var list = Read<PhotoListViewModel>("""
            {"photos":[{"userId":1,"hasImage":false},
                       {"userId":2,"hasImage":true,"createdAt":"2028-02-29T00:00:00Z"}]}
            """);

        Assert.Null(list.Photos.Single(photo => !photo.HasImage).CreatedAt);
        var captured = list.Photos.Single(photo => photo.HasImage);
        Assert.Equal(DateTimeKind.Utc, captured.CreatedAt?.Kind);
        Assert.Equal(new DateTime(2028, 2, 29, 0, 0, 0, DateTimeKind.Utc), captured.CreatedAt);
    }

    [Theory]
    [InlineData(127, false)]
    [InlineData(128, true)]
    [InlineData(4096, true)]
    [InlineData(4097, false)]
    public void VideoChunkSize_EnforcesInclusiveLimits(int size, bool valid)
    {
        var errors = Validate(new AdVideoManageViewModel { ChunkSizeKb = size });
        Assert.Equal(valid, errors.Count == 0);
        if (!valid)
        {
            Assert.Contains(nameof(AdVideoManageViewModel.ChunkSizeKb), Assert.Single(errors).MemberNames);
        }
    }

    private static List<ValidationResult> Validate(object model)
    {
        var errors = new List<ValidationResult>();
        Validator.TryValidateObject(model, new ValidationContext(model), errors, validateAllProperties: true);
        return errors;
    }

    private static T Read<T>(string json) where T : class =>
        JsonSerializer.Deserialize<T>(json, JsonSerializerOptions.Web) ?? throw new JsonException();

    private static async Task<ModelStateDictionary> BindAsync<T>(T model, string query) where T : class
    {
        var services = new ServiceCollection();
        services.AddLogging().AddMvcCore().AddDataAnnotations();
        await using var provider = services.BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = provider };
        context.Request.QueryString = new QueryString(query);
        using var controller = new BindingController
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };
        var values = new QueryStringValueProvider(BindingSource.Query, context.Request.Query, CultureInfo.InvariantCulture);
        await controller.TryUpdateModelAsync(model, string.Empty, values);
        return controller.ModelState;
    }

    private sealed class BindingController : Controller
    {
    }
}
