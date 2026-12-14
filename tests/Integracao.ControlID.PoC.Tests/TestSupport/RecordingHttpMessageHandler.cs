using System.Net;
using System.Text;

namespace Integracao.ControlID.PoC.Tests.TestSupport;

public sealed class RecordingHttpMessageHandler : HttpMessageHandler
{
    private readonly Queue<HttpResponseMessage> _responses = [];

    public List<RecordedHttpRequest> Requests { get; } = [];
    public Func<Task>? BeforeSend { get; init; }
    public Func<RecordedHttpRequest, (HttpStatusCode Status, string Json)>? Respond { get; set; }

    public void EnqueueJson(string json, HttpStatusCode statusCode = HttpStatusCode.OK)
    {
        _responses.Enqueue(new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        });
    }

    public void EnqueueResponse(HttpResponseMessage response)
    {
        _responses.Enqueue(response);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (BeforeSend != null)
            await BeforeSend();
        var bodyBytes = request.Content == null
            ? []
            : await request.Content.ReadAsByteArrayAsync(cancellationToken);
        var body = Encoding.UTF8.GetString(bodyBytes);

        var recorded = new RecordedHttpRequest(
            request.Method.Method,
            request.RequestUri?.ToString() ?? string.Empty,
            body,
            bodyBytes,
            request.Content?.Headers.ContentType?.MediaType ?? string.Empty,
            request.Headers.ToDictionary(
                header => header.Key,
                header => string.Join(",", header.Value),
                StringComparer.OrdinalIgnoreCase));

        lock (Requests)
        {
            Requests.Add(recorded);
            if (Respond != null)
            {
                var response = Respond(recorded);
                return new HttpResponseMessage(response.Status)
                {
                    Content = new StringContent(response.Json, Encoding.UTF8, "application/json")
                };
            }

            return _responses.Count == 0
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json")
                }
                : _responses.Dequeue();
        }
    }
}

public sealed record RecordedHttpRequest(
    string Method,
    string Url,
    string Body,
    byte[] BodyBytes,
    string ContentType,
    IReadOnlyDictionary<string, string> Headers);
