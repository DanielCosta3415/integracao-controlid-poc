using System.Net;
using System.Text.Json;
using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.Services.ProductSpecific;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Integracao.ControlID.PoC.ViewModels.DocumentedFeatures;
using Integracao.ControlID.PoC.ViewModels.ProductSpecific;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging.Abstractions;
using static Integracao.ControlID.PoC.Tests.GuardianApi.DeviceScenario;

namespace Integracao.ControlID.PoC.Tests.GuardianApi;

public class FeatureFlowTests
{
    private static DocumentedFeaturesController Features(DeviceScenario scenario) =>
        scenario.Attach(new DocumentedFeaturesController(scenario.Api, new(new()), new(), new(),
            NullLogger<DocumentedFeaturesController>.Instance));

    private static ProductSpecificController Product(DeviceScenario scenario)
    {
        var reader = new ProductSpecificJsonReader();
        var snapshot = new ProductSpecificSnapshotService(scenario.Api, reader);
        var commands = new ProductSpecificCommandService(scenario.Api, new(), snapshot, reader, new(), new(),
            NullLogger<ProductSpecificCommandService>.Instance);
        return scenario.Attach(new ProductSpecificController(scenario.Api, snapshot, commands, new()));
    }

    private static void AssertPosts(DeviceScenario scenario, params string[] paths)
    {
        Assert.Equal(paths, scenario.Handler.Requests.Select(r => new Uri(r.Url).AbsolutePath));
        Assert.All(scenario.Handler.Requests, r => Assert.Equal("POST", r.Method));
    }

    private static JsonElement Body(RecordedHttpRequest request) => JsonSerializer.Deserialize<JsonElement>(request.Body);

    private static void AssertForm(IActionResult result, object input)
    {
        var view = Assert.IsType<ViewResult>(result);
        Assert.Equal("Index", view.ViewName);
        Assert.Same(input, view.Model);
    }

    [Fact]
    public async Task Missing_session_blocks_both_indexes_and_documented_commands()
    {
        var scenario = new DeviceScenario();
        scenario.Api.ClearDeviceSession();
        var controller = Features(scenario);
        Assert.NotEmpty(Model<DocumentedFeaturesViewModel>(await controller.Index()).ErrorMessage);
        Assert.NotEmpty(Model<ProductSpecificViewModel>(await Product(scenario).Index()).ErrorMessage);
        Func<DocumentedFeaturesViewModel, Task<IActionResult>>[] commands =
        [
            controller.Attendance, controller.OnlineMode, controller.Security, controller.Visitors,
            controller.IdCloud, controller.RegenerateIdCloudCode, controller.Alarm, controller.StopAlarm,
            controller.GenerateReport, controller.ExportAfd, controller.ExportAuditLogs
        ];
        foreach (var command in commands)
        {
            var input = new DocumentedFeaturesViewModel();
            AssertForm(await command(input), input);
            Assert.NotEmpty(input.ErrorMessage);
            Assert.Empty(input.ResultMessage);
        }
        Assert.Empty(scenario.Handler.Requests);
    }

    [Fact]
    public async Task Missing_session_blocks_product_commands_including_downloads()
    {
        var scenario = new DeviceScenario();
        scenario.Api.ClearDeviceSession();
        var controller = Product(scenario);
        Func<ProductSpecificViewModel, Task<IActionResult>>[] commands =
        [
            controller.UpgradeIdFace, controller.UpgradeEnterprise, controller.FacialSettings,
            controller.QrCodeSettings, controller.PowerSettings, controller.Streaming, controller.SipSettings,
            controller.RefreshSipStatus, controller.MakeSipCall, controller.FinalizeSipCall,
            controller.CheckSipAudio, controller.UploadSipAudio, controller.DownloadSipAudio,
            controller.AccessAudioSettings, controller.CheckAccessAudio, controller.UploadAccessAudio,
            controller.DownloadAccessAudio, controller.Signals, controller.RefreshLeds
        ];
        foreach (var command in commands)
        {
            var input = new ProductSpecificViewModel();
            AssertForm(await command(input), input);
            Assert.NotEmpty(input.ErrorMessage);
            Assert.Empty(input.ResultMessage);
        }
        Assert.Empty(scenario.Handler.Requests);
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("9223372036854775808")]
    public async Task Invalid_online_server_id_never_selects_a_device(string serverId)
    {
        var scenario = new DeviceScenario();
        scenario.Handler.Respond = request => (HttpStatusCode.OK, new Uri(request.Url).AbsolutePath == "/get_configuration.fcgi"
            ? JsonSerializer.Serialize(new { online_client = new { server_id = serverId, max_request_attempts = "9" } })
            : "{}");
        var model = Model<DocumentedFeaturesViewModel>(await Features(scenario).Index());
        Assert.Null(model.OnlineCurrentServerId);
        Assert.Null(model.OnlineExistingDeviceId);
        Assert.Equal(9, model.OnlineMaxRequestAttempts);
    }

    [Fact]
    public async Task Documented_index_combines_one_configuration_with_cloud_and_alarm_state()
    {
        var scenario = new DeviceScenario();
        scenario.Handler.Respond = r => (HttpStatusCode.OK, new Uri(r.Url).AbsolutePath switch
        {
            "/get_configuration.fcgi" => """
                {
                  "general":{"attendance_mode":"1","clear_expired_users":"all","usb_port_enabled":0},
                  "identifier":{"log_type":true},"online_client":{"server_id":"72","max_request_attempts":"bad"},
                  "snmp_agent":{"snmp_enabled":"true"},"sec_box":{"catra_collect_visitor_card":1},
                  "push_server":{"push_request_period":"12"},"alarm":{"door_sensor_delay":9}
                }
                """,
            "/system_information.fcgi" => """{"idcloud_code":"fixture-code"}""",
            "/alarm_status.fcgi" => """{"active":1,"cause":"7"}""",
            _ => throw new InvalidOperationException()
        });

        var model = Model<DocumentedFeaturesViewModel>(await Features(scenario).Index());

        Assert.Equal(3, scenario.Handler.Requests.Count);
        Assert.True(model.AttendanceModeEnabled);
        Assert.True(model.AttendanceCustomLogTypesEnabled);
        Assert.Equal("all", model.AttendanceClearExpiredUsers);
        Assert.Equal("all", model.VisitorsClearExpiredUsers);
        Assert.True(model.VisitorsCollectCardOnExit);
        Assert.Equal(72L, model.OnlineCurrentServerId);
        Assert.Equal(72L, model.OnlineExistingDeviceId);
        Assert.Equal(3, model.OnlineMaxRequestAttempts);
        Assert.False(model.SecurityUsbPortEnabled);
        Assert.True(model.SecuritySnmpEnabled);
        Assert.Equal(12, model.IdCloudPushRequestPeriod);
        Assert.Equal("fixture-code", model.IdCloudVerificationCode);
        Assert.True(model.AlarmActive);
        Assert.Equal(7, model.AlarmCause);
        Assert.Equal(9, model.AlarmDoorSensorDelay);
    }

    [Fact]
    public async Task Rejected_online_configuration_does_not_repeat_creation_or_confirm_server()
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson("""{"ids":["83",99]}""");
        scenario.Handler.EnqueueJson("""{"detail":"private-marker"}""", HttpStatusCode.BadRequest);
        var input = new DocumentedFeaturesViewModel
        {
            OnlineEnabled = true,
            OnlineServerName = "fixture",
            OnlineServerUrl = "https://fixture.invalid",
            OnlineExistingDeviceId = 44,
            OnlineUseExistingDevice = false
        };

        AssertForm(await Features(scenario).OnlineMode(input), input);

        AssertPosts(scenario, "/create_objects.fcgi", "/set_configuration.fcgi");
        var create = Body(scenario.Handler.Requests[0]);
        Assert.Equal("devices", create.GetProperty("object").GetString());
        var device = Assert.Single(create.GetProperty("values").EnumerateArray());
        Assert.Equal("fixture", device.GetProperty("name").GetString());
        Assert.Equal("https://fixture.invalid", device.GetProperty("ip").GetString());
        Assert.Equal("83", Body(scenario.Handler.Requests[1]).GetProperty("online_client").GetProperty("server_id").GetString());
        Assert.Null(input.OnlineCurrentServerId);
        Assert.NotEmpty(input.ErrorMessage);
        Assert.DoesNotContain("private-marker", input.ErrorMessage);
        Assert.Empty(input.ResultMessage);
    }

    [Theory]
    [InlineData("attendance", "identifier", "log_type")]
    [InlineData("security", "snmp_agent", "snmp_enabled")]
    [InlineData("visitors", "sec_box", "catra_collect_visitor_card")]
    public async Task Feature_settings_send_selected_flag_as_string(string section, string module, string key)
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson("""{"saved":true}""");
        var controller = Features(scenario);
        var input = new DocumentedFeaturesViewModel
        {
            AttendanceCustomLogTypesEnabled = true,
            SecuritySnmpEnabled = true,
            VisitorsCollectCardOnExit = true
        };
        var result = section switch
        {
            "attendance" => await controller.Attendance(input),
            "security" => await controller.Security(input),
            "visitors" => await controller.Visitors(input),
            _ => throw new ArgumentOutOfRangeException(nameof(section))
        };

        AssertForm(result, input);
        AssertPosts(scenario, "/set_configuration.fcgi");
        Assert.Equal("1", Body(scenario.Handler.Requests[0]).GetProperty(module).GetProperty(key).GetString());
        Assert.Equal(section, input.ActiveSection);
        Assert.Equal("success", input.ResultStatusType);
        using var response = JsonDocument.Parse(input.ResponseJson);
        Assert.True(response.RootElement.GetProperty("saved").GetBoolean());
    }

    [Theory]
    [InlineData("cloud", true)]
    [InlineData("regenerate", true)]
    [InlineData("alarm", true)]
    [InlineData("stop", true)]
    [InlineData("regenerate", false)]
    [InlineData("stop", false)]
    public async Task Commands_refresh_only_the_affected_section_after_acceptance(string action, bool accepted)
    {
        var scenario = new DeviceScenario();
        var controller = Features(scenario);
        var cloud = action is "cloud" or "regenerate";
        var input = new DocumentedFeaturesViewModel
        {
            IdCloudPushRemoteAddress = "https://push.invalid",
            IdCloudPushRequestPeriod = 13,
            AlarmDoorSensorDelay = 14,
            AlarmActive = true
        };
        if (!accepted)
            scenario.Handler.EnqueueJson("""{"detail":"private-marker"}""", HttpStatusCode.BadRequest);
        else
        {
            scenario.Handler.EnqueueJson("""{"accepted":true}""");
            scenario.Handler.EnqueueJson(cloud ? """{"push_server":{"push_request_period":"21"}}""" : """{"active":"0","cause":2}""");
            scenario.Handler.EnqueueJson(cloud ? """{"iDCloud_code":"new-code"}""" : """{"alarm":{"door_sensor_delay":"22"}}""");
        }

        var result = action switch
        {
            "cloud" => await controller.IdCloud(input),
            "regenerate" => await controller.RegenerateIdCloudCode(input),
            "alarm" => await controller.Alarm(input),
            "stop" => await controller.StopAlarm(input),
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };

        AssertForm(result, input);
        Assert.Equal(cloud ? "idcloud" : "alarm", input.ActiveSection);
        var requests = scenario.Handler.Requests;
        Assert.Equal(accepted ? 3 : 1, requests.Count);
        Assert.Equal(action == "regenerate" ? "GET" : "POST", requests[0].Method);
        var path = new Uri(requests[0].Url).AbsolutePath;
        if (action == "regenerate")
            Assert.Equal("/change_idcloud_code.fcgi", path);
        else if (action == "stop")
        {
            Assert.Equal("/alarm_status.fcgi", path);
            Assert.True(Body(requests[0]).GetProperty("stop").GetBoolean());
        }
        else
        {
            Assert.Equal("/set_configuration.fcgi", path);
            var settings = Body(requests[0]).GetProperty(cloud ? "push_server" : "alarm");
            Assert.Equal(cloud ? "13" : "14", settings.GetProperty(cloud ? "push_request_period" : "door_sensor_delay").GetString());
        }

        if (!accepted)
        {
            Assert.NotEmpty(input.ErrorMessage);
            Assert.DoesNotContain("private-marker", input.ErrorMessage);
            Assert.Empty(input.ResultMessage);
            Assert.Empty(input.ResponseJson);
            return;
        }

        Assert.Equal("success", input.ResultStatusType);
        using var response = JsonDocument.Parse(input.ResponseJson);
        Assert.True(response.RootElement.GetProperty("accepted").GetBoolean());
        Assert.Equal("/get_configuration.fcgi", new Uri(requests[cloud ? 1 : 2].Url).AbsolutePath);
        if (cloud)
        {
            Assert.Equal("/system_information.fcgi", new Uri(requests[2].Url).AbsolutePath);
            Assert.Equal(21, input.IdCloudPushRequestPeriod);
            Assert.Equal("new-code", input.IdCloudVerificationCode);
        }
        else
        {
            Assert.Equal("/alarm_status.fcgi", new Uri(requests[1].Url).AbsolutePath);
            Assert.False(Body(requests[1]).TryGetProperty("stop", out _));
            Assert.False(input.AlarmActive);
            Assert.Equal(2, input.AlarmCause);
            Assert.Equal(22, input.AlarmDoorSensorDelay);
        }
    }

    [Fact]
    public async Task Malformed_report_never_reaches_device()
    {
        var scenario = new DeviceScenario();
        var input = new DocumentedFeaturesViewModel { ReportPayload = "{" };
        AssertForm(await Features(scenario).GenerateReport(input), input);
        Assert.Equal("reports", input.ActiveSection);
        Assert.NotEmpty(input.ErrorMessage);
        Assert.Empty(scenario.Handler.Requests);
    }

    [Theory]
    [InlineData("report", "/report_generate.fcgi", "report-generate.txt")]
    [InlineData("595", "/export_afd.fcgi", "AFD-595.txt")]
    [InlineData("671", "/export_afd.fcgi", "AFD-671.txt")]
    [InlineData("audit", "/export_audit_logs.fcgi", "audit-logs.txt")]
    public async Task Exports_preserve_filters_and_return_file_only_on_success(string kind, string path, string name)
    {
        var scenario = new DeviceScenario();
        var controller = Features(scenario);
        var input = new DocumentedFeaturesViewModel
        {
            ReportPayload = """{"object":"groups","delimiter":";"}""",
            AfdMode = kind == "671" ? "671" : "595",
            AfdInitialNsr = 42,
            AfdInitialDate = new DateTime(2025, 3, 17),
            AuditApi = true,
            AuditUsb = false
        };
        Task<IActionResult> Export() => kind switch
        {
            "report" => controller.GenerateReport(input),
            "audit" => controller.ExportAuditLogs(input),
            _ => controller.ExportAfd(input)
        };

        scenario.Handler.EnqueueResponse(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("fixture;42\r\n")
        });
        var file = Assert.IsType<FileContentResult>(await Export());
        Assert.Equal(name, file.FileDownloadName);
        Assert.Equal("text/plain", file.ContentType);
        Assert.Equal("fixture;42\r\n"u8.ToArray(), file.FileContents);
        AssertPosts(scenario, path);
        var request = scenario.Handler.Requests[0];
        var body = Body(request);
        if (kind == "report")
        {
            Assert.Equal("groups", body.GetProperty("object").GetString());
            Assert.Equal(";", body.GetProperty("delimiter").GetString());
        }
        else if (kind == "audit")
        {
            Assert.Equal(1, body.GetProperty("api").GetInt32());
            Assert.Equal(0, body.GetProperty("usb").GetInt32());
        }
        else
        {
            var query = QueryHelpers.ParseQuery(new Uri(request.Url).Query);
            if (kind == "671")
                Assert.Equal("671", query["mode"].ToString());
            else
                Assert.False(query.ContainsKey("mode"));
            Assert.Equal(kind, body.GetProperty("mode").GetString());
            Assert.Equal(42, body.GetProperty("initial_nsr").GetInt32());
            var date = body.GetProperty("initial_date");
            Assert.Equal(17, date.GetProperty("day").GetInt32());
            Assert.Equal(3, date.GetProperty("month").GetInt32());
            Assert.Equal(2025, date.GetProperty("year").GetInt32());
        }

        scenario.Handler.EnqueueJson("""{"detail":"private-marker"}""", HttpStatusCode.BadRequest);
        AssertForm(await Export(), input);
        AssertPosts(scenario, path, path);
        Assert.Equal("reports", input.ActiveSection);
        Assert.NotEmpty(input.ErrorMessage);
        Assert.DoesNotContain("private-marker", input.ErrorMessage);
    }

    [Fact]
    public async Task Product_index_prefers_barcode_module_and_merges_independent_status_reads()
    {
        var scenario = new DeviceScenario();
        scenario.Handler.Respond = r => (HttpStatusCode.OK, new Uri(r.Url).AbsolutePath switch
        {
            "/get_configuration.fcgi" => """
                {
                  "barras":{"qrcode_legacy_mode_enabled":"0","totp_window_size":"45"},
                  "face_id":{"totp_window_size":"60","vehicle_mode":"1"},
                  "onvif":{"rtsp_port":"8554"},"general":{"relay1_timeout":"1400"},
                  "pjsip":{"server_port":"5071"},"buzzer":{"audio_message_volume_gain":"4"}
                }
                """,
            "/get_sip_status.fcgi" => """{"status":"2","in_call":1}""",
            "/has_pjsip_audio_message.fcgi" => """{"file_exists":true}""",
            "/has_audio_access_messages.fcgi" => """{"not_authorized":true,"authorized":false}""",
            _ => throw new InvalidOperationException()
        });

        var model = Model<ProductSpecificViewModel>(await Product(scenario).Index());

        Assert.Equal(4, scenario.Handler.Requests.Count);
        Assert.Equal("barras", model.QrModule);
        Assert.Equal(45, model.QrTotpWindowSize);
        Assert.True(model.FaceVehicleModeEnabled);
        Assert.Equal(8554, model.StreamingRtspPort);
        Assert.Equal(1400, model.SignalRelayTimeout);
        Assert.Equal(5071, model.SipServerPort);
        Assert.Equal(2, model.SipStatusCode);
        Assert.True(model.SipInCall);
        Assert.True(model.SipAudioExists);
        Assert.Equal("4", model.AccessAudioVolumeGain);
        Assert.True(model.AccessAudioHasNotAuthorized);
        Assert.False(model.AccessAudioHasAuthorized);
    }

    [Theory]
    [InlineData("facial", "led_white", "brightness", "43")]
    [InlineData("qr", "face_id", "totp_window_size", "60")]
    [InlineData("power", "general", "energy_mode", "2")]
    [InlineData("streaming", "onvif", "rtsp_port", "8555")]
    [InlineData("access-audio", "buzzer", "audio_message_volume_gain", "5")]
    [InlineData("signals", "general", "relay1_timeout", "1600")]
    public async Task Product_forms_route_to_selected_configuration(string section, string module, string key, string value)
    {
        var scenario = new DeviceScenario();
        scenario.Handler.EnqueueJson("""{"applied":true}""");
        var controller = Product(scenario);
        var input = new ProductSpecificViewModel
        {
            FaceLedBrightness = 43,
            QrModule = "face_id",
            QrTotpWindowSize = 60,
            EnergyMode = "2",
            StreamingRtspPort = 8555,
            AccessAudioVolumeGain = "5",
            SignalRelayTimeout = 1600
        };

        var result = section switch
        {
            "facial" => await controller.FacialSettings(input),
            "qr" => await controller.QrCodeSettings(input),
            "power" => await controller.PowerSettings(input),
            "streaming" => await controller.Streaming(input),
            "access-audio" => await controller.AccessAudioSettings(input),
            "signals" => await controller.Signals(input),
            _ => throw new ArgumentOutOfRangeException(nameof(section))
        };

        AssertForm(result, input);
        AssertPosts(scenario, "/set_configuration.fcgi");
        Assert.Equal(value, Body(scenario.Handler.Requests[0]).GetProperty(module).GetProperty(key).GetString());
        Assert.Equal(section, input.ActiveSection);
        Assert.Equal("success", input.ResultStatusType);
        using var response = JsonDocument.Parse(input.ResponseJson);
        Assert.True(response.RootElement.GetProperty("applied").GetBoolean());
    }

    [Theory]
    [InlineData("face", "/upgrade_ten_thousand_face_templates.fcgi")]
    [InlineData("enterprise", "/idflex_upgrade_enterprise.fcgi")]
    [InlineData("leds", "/reread_leds_settings.fcgi")]
    public async Task Product_commands_route_once_and_keep_rejection_out_of_response(string action, string path)
    {
        foreach (var accepted in new[] { true, false })
        {
            var scenario = new DeviceScenario();
            var controller = Product(scenario);
            var input = new ProductSpecificViewModel
            {
                IdFaceProPassword = Guid.NewGuid().ToString("N"),
                IdFlexEnterprisePassword = Guid.NewGuid().ToString("N")
            };
            if (accepted)
                scenario.Handler.EnqueueJson("""{"accepted":true}""");
            else
                scenario.Handler.EnqueueJson("""{"detail":"private-marker"}""", HttpStatusCode.BadRequest);

            var result = action switch
            {
                "face" => await controller.UpgradeIdFace(input),
                "enterprise" => await controller.UpgradeEnterprise(input),
                "leds" => await controller.RefreshLeds(input),
                _ => throw new ArgumentOutOfRangeException(nameof(action))
            };

            AssertForm(result, input);
            AssertPosts(scenario, path);
            Assert.Equal(action == "leds" ? "signals" : "upgrades", input.ActiveSection);
            var request = scenario.Handler.Requests[0];
            if (action != "leds")
            {
                var license = action == "face" ? input.IdFaceProPassword : input.IdFlexEnterprisePassword;
                var field = Assert.Single(Body(request).EnumerateObject());
                Assert.Equal("password", field.Name);
                Assert.Equal(license, field.Value.GetString());
                Assert.DoesNotContain(license, request.Url);
            }
            if (accepted)
            {
                Assert.Equal("success", input.ResultStatusType);
                Assert.NotEmpty(input.ResultMessage);
            }
            else
            {
                Assert.NotEmpty(input.ErrorMessage);
                Assert.DoesNotContain("private-marker", input.ErrorMessage);
                Assert.Empty(input.ResponseJson);
                Assert.Empty(input.ResultMessage);
            }
        }
    }

    [Theory]
    [InlineData("settings", "/set_configuration.fcgi")]
    [InlineData("call", "/make_sip_call.fcgi")]
    [InlineData("finalize", "/finalize_sip_call.fcgi")]
    public async Task Sip_commands_read_back_effective_state_only_after_acceptance(string action, string path)
    {
        foreach (var accepted in new[] { true, false })
        {
            var scenario = new DeviceScenario();
            var controller = Product(scenario);
            var input = new ProductSpecificViewModel
            {
                SipCallTarget = "0047",
                SipServerPort = 5070,
                SipInCall = action == "finalize"
            };
            scenario.Handler.EnqueueJson("{}", accepted ? HttpStatusCode.OK : HttpStatusCode.BadRequest);
            if (accepted)
            {
                scenario.Handler.EnqueueJson("""{"pjsip":{"server_port":"5072"}}""");
                scenario.Handler.EnqueueJson(action == "finalize" ? """{"status":2,"in_call":0}""" : """{"status":2,"in_call":1}""");
            }

            var result = action switch
            {
                "settings" => await controller.SipSettings(input),
                "call" => await controller.MakeSipCall(input),
                "finalize" => await controller.FinalizeSipCall(input),
                _ => throw new ArgumentOutOfRangeException(nameof(action))
            };

            AssertForm(result, input);
            Assert.Equal("sip", input.ActiveSection);
            if (accepted)
            {
                AssertPosts(scenario, path, "/get_configuration.fcgi", "/get_sip_status.fcgi");
                Assert.Equal(5072, input.SipServerPort);
                Assert.Equal(2, input.SipStatusCode);
                Assert.Equal(action != "finalize", input.SipInCall);
                Assert.Equal("success", input.ResultStatusType);
            }
            else
            {
                AssertPosts(scenario, path);
                Assert.NotEmpty(input.ErrorMessage);
                Assert.Empty(input.ResultMessage);
                Assert.Equal(5070, input.SipServerPort);
                Assert.Equal(action == "finalize", input.SipInCall);
            }
            var request = scenario.Handler.Requests[0];
            if (action == "call")
                Assert.Equal("0047", Body(request).GetProperty("target").GetString());
            if (action == "settings")
                Assert.Equal("5070", Body(request).GetProperty("pjsip").GetProperty("server_port").GetString());
        }
    }
}
