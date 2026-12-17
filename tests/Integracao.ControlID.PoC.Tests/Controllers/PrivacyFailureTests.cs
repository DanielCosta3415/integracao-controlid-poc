using System.Text;
using System.Text.Json;
using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.Models.Database;
using Integracao.ControlID.PoC.Services.Privacy;
using Integracao.ControlID.PoC.Tests.TestSupport;
using Integracao.ControlID.PoC.ViewModels.Privacy;
using Microsoft.AspNetCore.Mvc;

namespace Integracao.ControlID.PoC.Tests.Controllers;

public class PrivacyFailureTests
{
    private const string Registration = "SYNTH-REG-041";

    [Fact]
    public async Task Index_InvalidModel_PreservesValidationErrorWithoutReport()
    {
        using var database = new SqliteTestDatabase();
        using var controller = CreateController(database);
        var request = new PrivacySubjectRequestViewModel();
        controller.ModelState.AddModelError(nameof(request.Identifier), "Required");

        var view = Assert.IsType<ViewResult>(await controller.Index(request, TestContext.Current.CancellationToken));

        Assert.Same(request, view.Model);
        Assert.False(view.ViewData.ModelState.IsValid);
        Assert.Null(request.Report);
    }

    [Fact]
    public async Task Export_InvalidModel_ReturnsBadRequestWithoutEchoingIdentifier()
    {
        using var database = new SqliteTestDatabase();
        using var controller = CreateController(database);
        var request = RegistrationRequest();
        controller.ModelState.AddModelError(nameof(request.Identifier), "Invalid");

        var result = Assert.IsType<BadRequestObjectResult>(await controller.Export(request, TestContext.Current.CancellationToken));

        Assert.Equal("Informe um identificador do titular.", result.Value);
    }

    [Fact]
    public async Task Index_SharedRegistration_ShowsAmbiguityWithoutCombiningSubjects()
    {
        using var database = new SqliteTestDatabase();
        using var controller = CreateController(database);
        database.Context.Users.AddRange(Subject("first"), Subject("second"));
        await database.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var view = Assert.IsType<ViewResult>(await controller.Index(RegistrationRequest(), TestContext.Current.CancellationToken));

        var model = Assert.IsType<PrivacySubjectRequestViewModel>(view.Model);
        Assert.NotNull(model.Report);
        Assert.True(model.Report.IsAmbiguous);
        Assert.Empty(model.Report.MatchedUserRefs);
        Assert.Empty(model.Report.DataCategories);
    }

    [Fact]
    public async Task Export_SharedRegistration_ReturnsConflictInsteadOfFile()
    {
        using var database = new SqliteTestDatabase();
        using var controller = CreateController(database);
        database.Context.Users.AddRange(Subject("first"), Subject("second"));
        await database.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = Assert.IsType<ConflictObjectResult>(await controller.Export(RegistrationRequest(), TestContext.Current.CancellationToken));

        var message = Assert.IsType<string>(result.Value);
        Assert.Contains("ID da conta", message, StringComparison.Ordinal);
        Assert.DoesNotContain(Registration, message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Export_UniqueRegistration_DownloadsPseudonymizedJson()
    {
        using var database = new SqliteTestDatabase();
        using var controller = CreateController(database);
        var subject = Subject("first");
        database.Context.Users.Add(subject);
        await database.Context.SaveChangesAsync(TestContext.Current.CancellationToken);

        var file = Assert.IsType<FileContentResult>(await controller.Export(RegistrationRequest(), TestContext.Current.CancellationToken));

        Assert.Equal("application/json", file.ContentType);
        Assert.Matches(@"^privacy-subject-report-[0-9]{14}\.json$", file.FileDownloadName);
        var json = Encoding.UTF8.GetString(file.FileContents);
        var report = JsonSerializer.Deserialize<PrivacySubjectReportViewModel>(json);
        Assert.NotNull(report);
        Assert.False(report.IsAmbiguous);
        Assert.True(report.HasMatches);
        var reference = Assert.Single(report.MatchedUserRefs);
        Assert.NotEqual($"ref:{subject.Id}", reference);
        Assert.Equal(Integracao.ControlID.PoC.Helpers.PrivacyLogHelper.PseudonymizeIdentifier(subject.Id), reference);
        Assert.Equal(Integracao.ControlID.PoC.Helpers.PrivacyLogHelper.PseudonymizeIdentifier(Registration), report.IdentifierRef);
        foreach (var raw in new[] { Registration, subject.Username, subject.Name, subject.PasswordHash, subject.Salt })
            Assert.DoesNotContain(raw, json, StringComparison.OrdinalIgnoreCase);
    }

    private static PrivacyController CreateController(SqliteTestDatabase database) =>
        new(new PrivacySubjectReportService(database.Context));

    private static PrivacySubjectRequestViewModel RegistrationRequest() =>
        new() { Identifier = Registration, IdentifierKind = PrivacyIdentifierKind.Registration };

    private static UserLocal Subject(string suffix) => new()
    {
        Registration = Registration,
        Name = $"Synthetic Subject {suffix}",
        Username = $"fixture-{suffix}",
        NormalizedUsername = $"fixture-{suffix}".ToUpperInvariant(),
        Email = $"fixture-{suffix}@example.test",
        NormalizedEmail = $"fixture-{suffix}@example.test".ToUpperInvariant(),
        PasswordHash = "fixture-hash-marker",
        Salt = "fixture-salt-marker",
        Role = "Operator",
        CreatedAt = DateTime.UnixEpoch
    };
}
