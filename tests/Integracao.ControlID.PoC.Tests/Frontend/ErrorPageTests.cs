using System.Diagnostics;
using Integracao.ControlID.PoC.Controllers;
using Integracao.ControlID.PoC.ViewModels.Errors;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging.Abstractions;

namespace Integracao.ControlID.PoC.Tests.Frontend;

public sealed class ErrorPageTests : IClassFixture<PocWebApplicationFactory>
{
    private readonly PocWebApplicationFactory _factory;

    public ErrorPageTests(PocWebApplicationFactory factory) => _factory = factory;

    [Theory]
    [InlineData(403)]
    [InlineData(404)]
    public void Client_errors_prefer_the_active_trace_over_the_request_identifier(int status)
    {
        using var activity = new Activity("fixture-client-error").Start();
        var context = new DefaultHttpContext { TraceIdentifier = "fallback" };
        using var controller = new ErrorsController(NullLogger<ErrorsController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };

        var result = status == 403 ? controller.AccessDenied() : controller.NotFoundPage();
        var model = Assert.IsType<ErrorViewModel>(Assert.IsType<ViewResult>(result).Model);

        Assert.Equal(status, context.Response.StatusCode);
        Assert.True(model.ShowRequestId);
        Assert.Equal(activity.Id, model.RequestId);
    }

    [Theory]
    [InlineData("not-found", 404)]
    [InlineData("denied", 403)]
    [InlineData("general", 500)]
    [InlineData("server", 500)]
    public void Without_activity_error_pages_use_request_trace_and_omit_query(string route, int status)
    {
        var previous = Activity.Current;
        try
        {
            Activity.Current = null;
            var context = new DefaultHttpContext { TraceIdentifier = "fixture-trace" };
            context.Request.Path = "/fixture";
            context.Request.QueryString = new QueryString("?detail=private-marker");
            context.Features.Set<IExceptionHandlerPathFeature>(new ExceptionHandlerFeature
            {
                Path = "/fixture",
                Error = new InvalidOperationException("private-marker")
            });
            using var controller = new ErrorsController(NullLogger<ErrorsController>.Instance)
            {
                ControllerContext = new ControllerContext { HttpContext = context }
            };
            var result = route switch
            {
                "not-found" => controller.NotFoundPage(),
                "denied" => controller.AccessDenied(),
                "general" => controller.General(),
                "server" => controller.ServerError(),
                _ => throw new ArgumentOutOfRangeException(nameof(route))
            };
            var model = Assert.IsType<ErrorViewModel>(Assert.IsType<ViewResult>(result).Model);
            Assert.Equal(status, context.Response.StatusCode);
            Assert.Equal("fixture-trace", model.RequestId);
            Assert.Equal("/fixture", model.Path);
            Assert.DoesNotContain("private-marker", model.Message);
            Assert.Empty(model.StackTrace);
        }
        finally
        {
            Activity.Current = previous;
        }
    }

    [Theory]
    [InlineData("NotFound", 404, "Página não encontrada (404)")]
    [InlineData("AccessDenied", 403, "Acesso Negado (403)")]
    [InlineData("ServerError", 500, "Erro Interno do Servidor (500)")]
    [InlineData("General", 500, "Ocorreu um erro")]
    public async Task Anonymous_error_route_renders_its_html_and_preserves_status(string route, int status, string title)
    {
        using var client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var response = await client.GetAsync("/Errors/" + route, TestContext.Current.CancellationToken);
        Assert.Equal(status, (int)response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        var html = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains(title, html);
        Assert.Contains("Voltar para", html);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Unhandled_errors_keep_correlation_but_not_internal_details(bool serverError)
    {
        using var activity = new Activity("test-error").Start();
        var context = new DefaultHttpContext();
        context.Features.Set<IExceptionHandlerPathFeature>(new ExceptionHandlerFeature
        {
            Path = "/example",
            Error = new InvalidOperationException("internal-db-detail", new Exception("inner-detail"))
        });
        using var controller = new ErrorsController(NullLogger<ErrorsController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };
        var result = Assert.IsType<ViewResult>(serverError ? controller.ServerError() : controller.General());
        var model = Assert.IsType<ErrorViewModel>(result.Model);
        Assert.Equal(500, context.Response.StatusCode);
        Assert.Equal(activity.Id, model.RequestId);
        Assert.True(model.ShowRequestId);
        Assert.Equal("/example", model.Path);
        Assert.Contains("Erro interno", model.Message);
        Assert.DoesNotContain("internal-db-detail", model.Message);
        Assert.Empty(model.StackTrace);
        Assert.Empty(model.InnerException);
    }
}
