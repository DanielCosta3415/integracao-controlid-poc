using System.Text.Json;
using Integracao.ControlID.PoC.Services.Privacy;
using Integracao.ControlID.PoC.Services.Security;
using Integracao.ControlID.PoC.ViewModels.Privacy;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Integracao.ControlID.PoC.Controllers;

[Authorize(Roles = AppSecurityRoles.Administrator)]
public sealed class PrivacyController : Controller
{
    private readonly PrivacySubjectReportService _subjectReportService;

    public PrivacyController(PrivacySubjectReportService subjectReportService)
    {
        _subjectReportService = subjectReportService;
    }

    [HttpGet]
    public IActionResult Index() => View(new PrivacySubjectRequestViewModel());

    [HttpPost]
    [ValidateAntiForgeryToken]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Index(PrivacySubjectRequestViewModel model, CancellationToken cancellationToken)
    {
        if (ModelState.IsValid)
            model.Report = await _subjectReportService.BuildReportAsync(model.Identifier, model.IdentifierKind, cancellationToken);

        return View(model);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Export(PrivacySubjectRequestViewModel model, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid)
            return BadRequest("Informe um identificador do titular.");

        var report = await _subjectReportService.BuildReportAsync(model.Identifier, model.IdentifierKind, cancellationToken);
        if (report.IsAmbiguous)
            return Conflict("O identificador corresponde a mais de um titular. Use o ID da conta.");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(report, new JsonSerializerOptions
        {
            WriteIndented = true
        });

        return File(bytes, "application/json", $"privacy-subject-report-{DateTime.UtcNow:yyyyMMddHHmmss}.json");
    }
}
