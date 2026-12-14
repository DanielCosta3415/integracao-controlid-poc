using System.Net;
using System.Text.Json;
using Integracao.ControlID.PoC.Helpers;
using Integracao.ControlID.PoC.Tests.TestSupport;

namespace Integracao.ControlID.PoC.Tests.Helpers;

public class HttpHelperContractTests
{
    private const string Endpoint = "https://service.invalid/items";
    private sealed record Item(int Id, string Name);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Operations_preserve_content_and_scope_authorization_to_the_request(bool authorized)
    {
        var handler = new RecordingHttpMessageHandler();
        using var client = new HttpClient(handler);
        var token = authorized ? Guid.NewGuid().ToString("N") : null;
        var input = new Item(1, "Ação");
        var output = new Item(2, "Concluído");
        for (var i = 0; i < 4; i++)
            handler.EnqueueJson("""{"id":2,"NAME":"Concluído"}""");
        byte[] data = [0, 1, 127, 255];
        handler.EnqueueResponse(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) });
        handler.EnqueueResponse(new HttpResponseMessage(HttpStatusCode.NoContent));
        handler.EnqueueJson("{}", HttpStatusCode.NotFound);

        Assert.Equal(output, await HttpHelper.GetAsync<Item>(client, Endpoint, token));
        Assert.Equal(output, await HttpHelper.PostAsync<Item>(client, Endpoint, input, token));
        Assert.Equal(output, await HttpHelper.PutAsync<Item>(client, Endpoint, input, token));
        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(data), "document", "sample.bin");
        Assert.Equal(output, await HttpHelper.PostMultipartAsync<Item>(client, Endpoint, form, token));
        Assert.Equal(data, await HttpHelper.DownloadBytesAsync(client, Endpoint, token));
        Assert.True(await HttpHelper.DeleteAsync(client, Endpoint, token));
        Assert.False(await HttpHelper.DeleteAsync(client, Endpoint));

        var calls = handler.Requests;
        Assert.Equal(new[] { "GET", "POST", "PUT", "POST", "GET", "DELETE", "DELETE" }, calls.Select(c => c.Method));
        Assert.All(calls, c => Assert.Equal(Endpoint, c.Url));
        Assert.All(calls.Take(6), c =>
        {
            if (authorized)
                Assert.Equal($"Bearer {token}", c.Headers["Authorization"]);
            else
                Assert.False(c.Headers.ContainsKey("Authorization"));
        });
        Assert.False(calls[^1].Headers.ContainsKey("Authorization"));
        Assert.Null(client.DefaultRequestHeaders.Authorization);
        Assert.All(calls.Skip(1).Take(2), c =>
        {
            Assert.Equal("application/json", c.ContentType);
            Assert.Equal(input, JsonSerializer.Deserialize<Item>(c.Body));
        });
        Assert.Equal("multipart/form-data", calls[3].ContentType);
        Assert.Contains("sample.bin", calls[3].Body);
        Assert.True(calls[3].BodyBytes.AsSpan().IndexOf(data) >= 0);
    }

    [Fact]
    public async Task Invalid_json_http_failure_and_transport_failure_are_distinct_and_not_retried()
    {
        var handler = new RecordingHttpMessageHandler();
        using var client = new HttpClient(handler);
        handler.EnqueueJson("not-json");
        handler.EnqueueJson("not-json", HttpStatusCode.ServiceUnavailable);
        await Assert.ThrowsAsync<JsonException>(() => HttpHelper.GetAsync<Item>(client, Endpoint));
        var unavailable = await Assert.ThrowsAsync<HttpRequestException>(() => HttpHelper.PostAsync<Item>(client, Endpoint, new { }));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, unavailable.StatusCode);
        handler.Respond = _ => throw new HttpRequestException("offline");
        var offline = await Assert.ThrowsAsync<HttpRequestException>(() => HttpHelper.DownloadBytesAsync(client, Endpoint));
        Assert.Null(offline.StatusCode);
        Assert.Equal(3, handler.Requests.Count);
    }
}
