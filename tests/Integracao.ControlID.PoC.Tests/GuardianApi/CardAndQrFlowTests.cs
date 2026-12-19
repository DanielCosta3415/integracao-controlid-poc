using System.Net;
using System.Text.Json;
using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Integracao.ControlID.PoC.ViewModels.Cards;
using Integracao.ControlID.PoC.ViewModels.QRCodes;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using static Integracao.ControlID.PoC.Tests.GuardianApi.DeviceScenario;

namespace Integracao.ControlID.PoC.Tests.GuardianApi;

public sealed class CardAndQrFlowTests
{
    private const string CardResponse = """
        {"cards":[{"id":"41","user_id":"9","value":"00071","type":"RFID","status":"active",
                   "begin_time":"1700000000","end_time":1700003600,"created_at":"2024-01-02T12:00:00Z"}]}
        """;
    private const string QrResponse = """
        {"qrcodes":[{"id":41,"userId":9,"value":"QR-071"}]}
        """;
    private const string Rejection = """{"error":"synthetic-private-detail"}""";

    [Fact]
    public async Task CardsIndexOrdersByOwnerThenValueAndMapsOptionalFields()
    {
        var device = new DeviceScenario();
        device.Handler.EnqueueJson("""
            {"cards":[{"id":3,"userId":10,"value":"A"},
                      {"id":2,"user_id":9,"value":"C"},
                      {"id":1,"user_id":9,"value":"B","beginTime":1700000000}]}
            """);

        var list = Model<CardListViewModel>(await Cards(device).Index());

        Assert.Empty(list.ErrorMessage);
        Assert.Equal(new long[] { 1, 2, 3 }, list.Cards.Select(card => card.Id));
        Assert.Equal(10, list.Cards[2].UserId);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1700000000).LocalDateTime, list.Cards[0].BeginTime);
        Assert.Null(list.Cards[0].EndTime);
        Assert.Empty(list.Cards[0].Status);
        AssertRequest(Assert.Single(device.Handler.Requests), "load", "cards");
    }

    [Theory]
    [InlineData("18446744073709551615", "18446744073709551615")]
    [InlineData("\"00071\"", "00071")]
    [InlineData("1.5", "")]
    [InlineData("null", "")]
    public async Task Card_edit_preserves_identifiers_without_rounding(string json, string expected)
    {
        var device = new DeviceScenario();
        using var controller = Cards(device);
        device.Handler.EnqueueJson($$"""{"cards":[{"id":41,"user_id":9,"value":{{json}},"type":1}]}""");
        var edit = Model<CardEditViewModel>(await controller.Edit(41));
        Assert.Equal(expected, edit.Value);
        Assert.Equal("1", edit.Type);
    }

    [Fact]
    public async Task Edit_does_not_infer_a_status_when_the_device_omits_it()
    {
        var device = new DeviceScenario();
        using var controller = Cards(device);
        device.Handler.EnqueueJson("""{"cards":[{"id":41,"user_id":9,"value":"00071"}]}""");
        var edit = Model<CardEditViewModel>(await controller.Edit(41));
        Assert.Empty(edit.Status);
        Assert.Equal("00071", edit.Value);
        AssertRequest(Assert.Single(device.Handler.Requests), "load", "cards", 41);
    }

    [Fact]
    public async Task CardReadsReturnDetailsEditAndDeleteModelsFilteredById()
    {
        var device = new DeviceScenario();
        var controller = Cards(device);
        for (var i = 0; i < 3; i++)
            device.Handler.EnqueueJson(CardResponse);

        var details = Model<CardViewModel>(await controller.Details(41));
        var edit = Model<CardEditViewModel>(await controller.Edit(41));
        var delete = Model<CardDeleteViewModel>(await controller.Delete(41));

        Assert.Equal((41L, 9L, "00071"), (details.Id, details.UserId, details.Value));
        Assert.Equal(("RFID", "active"), (details.Type, details.Status));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1700000000).LocalDateTime, details.BeginTime);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1700003600).LocalDateTime, details.EndTime);
        Assert.Equal(new DateTime(2024, 1, 2, 12, 0, 0, DateTimeKind.Utc), details.CreatedAt?.ToUniversalTime());
        Assert.Equal(41L, edit.Id);
        Assert.Equal((9L, "00071", "RFID", "active"), (edit.UserId, edit.Value, edit.Type, edit.Status));
        Assert.Equal(details.BeginTime, edit.BeginTime);
        Assert.Equal(details.EndTime, edit.EndTime);
        Assert.Equal((41L, 9L, "00071"), (delete.Id, delete.UserId, delete.Value));
        AssertFilteredReads(device.Handler.Requests, "cards");
    }

    [Fact]
    public async Task WrongIdentifiersNeverOpenCardOrQrDetails()
    {
        var device = new DeviceScenario();
        device.Handler.EnqueueJson(CardResponse);
        device.Handler.EnqueueJson(QrResponse);
        Assert.IsType<NotFoundResult>(await Cards(device).Details(42));
        Assert.IsType<NotFoundResult>(await Qrs(device).Details(42));
        Assert.Equal(2, device.Handler.Requests.Count);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("""{"qrcodes":null}""")]
    public async Task QrIndexWithoutConfirmedCollectionReportsFailure(string response)
    {
        var device = new DeviceScenario();
        device.Handler.EnqueueJson(response);
        var list = Model<QRCodeListViewModel>(await Qrs(device).Index());
        AssertRequest(Assert.Single(device.Handler.Requests), "load", "qrcodes");
        Assert.Contains("Consulta indisponível", list.ErrorMessage);
        Assert.Empty(list.QRCodes);
    }

    [Theory]
    [InlineData("""{"qrcodes":[{"id":41,"user_id":9,"value":"QR-071"}]}""")]
    [InlineData("""{"qrcodes":[{"id":41,"user_id":9,"userId":7,"value":"QR-071"}]}""")]
    public async Task QrIndexPreservesOwnerFromDeviceSnakeCaseResponse(string response)
    {
        var device = new DeviceScenario();
        device.Handler.EnqueueJson(response);

        var list = Model<QRCodeListViewModel>(await Qrs(device).Index());

        AssertRequest(Assert.Single(device.Handler.Requests), "load", "qrcodes");
        Assert.Empty(list.ErrorMessage);
        var qr = Assert.Single(list.QRCodes);
        Assert.Equal((41L, 9L, "QR-071"), (qr.Id, qr.UserId, qr.Value));
    }

    [Fact]
    public async Task QrReadsReturnDetailsEditAndDeleteModelsWithoutDestroying()
    {
        var device = new DeviceScenario();
        var controller = Qrs(device);
        for (var i = 0; i < 3; i++)
            device.Handler.EnqueueJson(QrResponse);

        var details = Model<QRCodeViewModel>(await controller.Details(41));
        var edit = Model<QRCodeEditViewModel>(await controller.Edit(41));
        var delete = Model<QRCodeDeleteViewModel>(await controller.Delete((long?)41));

        Assert.Equal((41L, 9L, "QR-071"), (details.Id, details.UserId, details.Value));
        Assert.Equal(41L, edit.Id);
        Assert.Equal((9L, "QR-071"), (edit.UserId, edit.Value));
        Assert.Equal((41L, 9L, "QR-071"), (delete.Id, delete.UserId, delete.Value));
        AssertFilteredReads(device.Handler.Requests, "qrcodes");
    }

    [Fact]
    public async Task CreateFormsStartWithoutAnIdOrDeviceCall()
    {
        var device = new DeviceScenario(connected: false);
        var card = Model<CardEditViewModel>(Cards(device).Create());
        var qr = Model<QRCodeEditViewModel>(Qrs(device).Create());

        Assert.Null(card.Id);
        Assert.Empty(card.Value);
        Assert.Null(qr.Id);
        Assert.Empty(qr.Value);
        Assert.Empty(device.Handler.Requests);
    }

    [Fact]
    public async Task CardCreateSendsOneCardWithValidityInUnixSeconds()
    {
        var device = new DeviceScenario();
        var controller = Cards(device);
        device.Handler.EnqueueJson("""{"ids":[41]}""");
        var card = new CardEditViewModel
        {
            UserId = 9,
            Value = "00071",
            Type = "RFID",
            Status = "active",
            BeginTime = DateTimeOffset.FromUnixTimeSeconds(1700000000).UtcDateTime,
            EndTime = DateTimeOffset.FromUnixTimeSeconds(1700003600).UtcDateTime
        };

        AssertRedirect(controller, await controller.Create(card), "success");
        var body = AssertRequest(Assert.Single(device.Handler.Requests), "create", "cards");
        AssertJson("""
            [{"user_id":9,"value":"00071","type":"RFID","status":"active",
              "begin_time":1700000000,"end_time":1700003600}]
            """, body.GetProperty("values"));
    }

    [Fact]
    public async Task CardEditClearsDatesAndOmitsBlankStatusOnlyForTargetCard()
    {
        var device = new DeviceScenario();
        var controller = Cards(device);
        device.Handler.EnqueueJson("""{"changes":1}""");
        var card = new CardEditViewModel { Id = 41, UserId = 12, Value = "00072", Type = "RFID", Status = " " };

        AssertRedirect(controller, await controller.Edit(41, card), "success");
        var body = AssertRequest(Assert.Single(device.Handler.Requests), "modify", "cards", 41);
        AssertJson("""{"user_id":12,"value":"00072","type":"RFID","begin_time":null,"end_time":null}""",
            body.GetProperty("values"));
    }

    [Fact]
    public async Task QrCreateSendsOneEntryAndEditTargetsOnlySelectedQr()
    {
        var device = new DeviceScenario();
        device.Handler.EnqueueJson("""{"ids":[41]}""");
        device.Handler.EnqueueJson("""{"changes":1}""");
        var create = Qrs(device);
        var edit = Qrs(device);

        AssertRedirect(create, await create.Create(new QRCodeEditViewModel { UserId = 9, Value = "QR-071" }), "success");
        AssertRedirect(edit, await edit.Edit(41, new QRCodeEditViewModel { Id = 41, UserId = 12, Value = "QR-072" }), "success");

        Assert.Collection(device.Handler.Requests,
            request => AssertJson("""[{"user_id":9,"value":"QR-071"}]""",
                AssertRequest(request, "create", "qrcodes").GetProperty("values")),
            request => AssertJson("""{"user_id":12,"value":"QR-072"}""",
                AssertRequest(request, "modify", "qrcodes", 41).GetProperty("values")));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "success")]
    [InlineData(HttpStatusCode.Conflict, "danger")]
    public async Task DeleteReportsDeviceOutcomeAndDoesNotRetry(HttpStatusCode status, string expected)
    {
        var device = new DeviceScenario();
        var cards = Cards(device);
        var qrs = Qrs(device);
        device.Handler.Respond = _ => (status, status == HttpStatusCode.OK ? """{"changes":1}""" : Rejection);

        AssertRedirect(cards, await cards.DeleteConfirmed(41), expected);
        AssertRedirect(qrs, await qrs.Delete(41L), expected);

        Assert.Collection(device.Handler.Requests,
            request => AssertRequest(request, "destroy", "cards", 41),
            request => AssertRequest(request, "destroy", "qrcodes", 41));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EmptyOrRejectedIndexReturnsNoRowsAndAppropriateFeedback(bool rejected)
    {
        var device = new DeviceScenario();
        device.Handler.Respond = _ => rejected
            ? (HttpStatusCode.BadRequest, Rejection)
            : (HttpStatusCode.OK, """{"cards":[],"qrcodes":[]}""");

        var cards = Model<CardListViewModel>(await Cards(device).Index());
        var qrs = Model<QRCodeListViewModel>(await Qrs(device).Index());

        Assert.Empty(cards.Cards);
        Assert.Empty(qrs.QRCodes);
        if (rejected)
        {
            AssertSafeFailure(cards.ErrorMessage);
            AssertSafeFailure(qrs.ErrorMessage);
        }
        else
        {
            Assert.Empty(cards.ErrorMessage);
            Assert.Empty(qrs.ErrorMessage);
        }

        Assert.Collection(device.Handler.Requests,
            request => AssertRequest(request, "load", "cards"),
            request => AssertRequest(request, "load", "qrcodes"));
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    public async Task MissingOrUnavailableRecordsNeverOpenResourceViews(bool connected, bool missingId, bool rejected)
    {
        var device = new DeviceScenario(connected);
        var cards = Cards(device);
        var qrs = Qrs(device);
        long? id = missingId ? null : 41;
        device.Handler.Respond = _ => rejected
            ? (HttpStatusCode.Forbidden, Rejection)
            : (HttpStatusCode.OK, """{"cards":[],"qrcodes":[]}""");

        Assert.IsType<NotFoundResult>(await cards.Details(id));
        Assert.IsType<NotFoundResult>(await cards.Edit(id));
        Assert.IsType<NotFoundResult>(await cards.Delete(id));
        Assert.IsType<NotFoundResult>(await qrs.Details(id));
        Assert.IsType<NotFoundResult>(await qrs.Edit(id));
        Assert.IsType<NotFoundResult>(await qrs.Delete(id));

        if (!connected || missingId)
        {
            Assert.Empty(device.Handler.Requests);
            return;
        }

        AssertFilteredReads(device.Handler.Requests.Take(3), "cards");
        AssertFilteredReads(device.Handler.Requests.Skip(3), "qrcodes");
    }

    [Fact]
    public async Task DisconnectedIndexAndDeleteReportFailureWithoutSending()
    {
        var device = new DeviceScenario(connected: false);
        var cards = Cards(device);
        var qrs = Qrs(device);

        var cardList = Model<CardListViewModel>(await cards.Index());
        var qrList = Model<QRCodeListViewModel>(await qrs.Index());
        Assert.Empty(cardList.Cards);
        Assert.Empty(qrList.QRCodes);
        Assert.Contains("conectar", cardList.ErrorMessage);
        Assert.Contains("conectar", qrList.ErrorMessage);
        AssertRedirect(cards, await cards.DeleteConfirmed(41), "danger");
        AssertRedirect(qrs, await qrs.Delete(41L), "danger");
        Assert.Empty(device.Handler.Requests);
    }

    [Fact]
    public async Task MismatchedEditIdsReturnNotFoundWithoutWriting()
    {
        var device = new DeviceScenario();
        var card = new CardEditViewModel { Id = 42, UserId = 9, Value = "00071", Type = "RFID" };
        var qr = new QRCodeEditViewModel { Id = 42, UserId = 9, Value = "QR-071" };

        Assert.IsType<NotFoundResult>(await Cards(device).Edit(41, card));
        Assert.IsType<NotFoundResult>(await Qrs(device).Edit(41, qr));
        Assert.Empty(device.Handler.Requests);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    public async Task FailedSubmissionsKeepInputAndErrorsWithoutSuccessFeedback(bool edit, bool connected, bool invalid)
    {
        var device = new DeviceScenario(connected);
        device.Handler.Respond = _ => (HttpStatusCode.Conflict, Rejection);
        var cards = Cards(device);
        var qrs = Qrs(device);
        long? id = edit ? 41 : null;
        var card = new CardEditViewModel { Id = id, UserId = 9, Value = invalid ? "" : "00071", Type = "RFID" };
        var qr = new QRCodeEditViewModel { Id = id, UserId = 9, Value = invalid ? "" : "QR-071" };
        if (invalid)
        {
            cards.ModelState.AddModelError(nameof(card.Value), "Required");
            qrs.ModelState.AddModelError(nameof(qr.Value), "Required");
        }

        var cardResult = edit ? await cards.Edit(41, card) : await cards.Create(card);
        var qrResult = edit ? await qrs.Edit(41, qr) : await qrs.Create(qr);

        Assert.Same(card, Model<CardEditViewModel>(cardResult));
        Assert.Same(qr, Model<QRCodeEditViewModel>(qrResult));
        foreach (var controller in new Controller[] { cards, qrs })
        {
            Assert.False(controller.ModelState.IsValid);
            Assert.Empty(controller.TempData);
            var error = Assert.Single(controller.ModelState[invalid ? "Value" : string.Empty]!.Errors);
            if (invalid)
                Assert.Equal("Required", error.ErrorMessage);
            else if (!connected)
                Assert.Contains("conectar", error.ErrorMessage);
            else
                AssertSafeFailure(error.ErrorMessage);
        }

        if (!connected || invalid)
        {
            Assert.Empty(device.Handler.Requests);
            return;
        }

        var operation = edit ? "modify" : "create";
        Assert.Collection(device.Handler.Requests,
            request => AssertRequest(request, operation, "cards", id),
            request => AssertRequest(request, operation, "qrcodes", id));
    }

    private static CardsController Cards(DeviceScenario device) =>
        device.Attach(new CardsController(device.Api, NullLogger<CardsController>.Instance));

    private static QRCodesController Qrs(DeviceScenario device) =>
        device.Attach(new QRCodesController(device.Api, NullLogger<QRCodesController>.Instance));

    private static void AssertRedirect(Controller controller, IActionResult result, string status)
    {
        Assert.Equal("Index", Assert.IsType<RedirectToActionResult>(result).ActionName);
        Assert.Equal(status, controller.TempData.Peek("StatusType"));
        var message = Assert.IsType<string>(controller.TempData.Peek("StatusMessage"));
        Assert.NotEmpty(message);
        Assert.DoesNotContain("synthetic-private-detail", message);
    }

    private static void AssertSafeFailure(string message)
    {
        Assert.Contains("HTTP", message);
        Assert.DoesNotContain("synthetic-private-detail", message);
    }

    private static void AssertFilteredReads(IEnumerable<RecordedHttpRequest> requests, string resource)
    {
        Assert.Collection(requests,
            request => AssertRequest(request, "load", resource, 41),
            request => AssertRequest(request, "load", resource, 41),
            request => AssertRequest(request, "load", resource, 41));
    }

    private static JsonElement AssertRequest(RecordedHttpRequest request, string operation, string resource, long? id = null)
    {
        Assert.Equal("POST", request.Method);
        Assert.Equal($"/{operation}_objects.fcgi", new Uri(request.Url).AbsolutePath);
        Assert.Equal("application/json", request.ContentType);
        var body = JsonSerializer.Deserialize<JsonElement>(request.BodyBytes);
        Assert.Equal(resource, body.GetProperty("object").GetString());
        if (id.HasValue)
            AssertJson(JsonSerializer.Serialize(new Dictionary<string, object> { [resource] = new { id } }),
                body.GetProperty("where"));
        else
            Assert.False(body.TryGetProperty("where", out _));

        Assert.Equal(operation is "create" or "modify", body.TryGetProperty("values", out _));
        return body;
    }

    private static void AssertJson(string expected, JsonElement actual)
    {
        Assert.True(JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(expected), actual),
            $"Expected {expected}, received {actual.GetRawText()}");
    }
}
