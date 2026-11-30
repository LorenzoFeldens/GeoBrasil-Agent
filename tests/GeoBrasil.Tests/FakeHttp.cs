using System.Net;
using System.Text;

namespace GeoBrasil.Tests;

/// <summary>Routes requests to canned responses by URL prefix; unknown URLs return 404.</summary>
internal sealed class FakeHttp(Dictionary<string, (HttpStatusCode Status, string Body)> routes) : HttpMessageHandler
{
    public List<string> Requests { get; } = [];

    /// <summary>Full requests (method, URL, headers, body) for asserting on POSTs and auth headers.</summary>
    public List<(string Method, string Url, Dictionary<string, string> Headers, string? Body)> Captured { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri!.ToString();
        var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (Requests)
        {
            Requests.Add(url);
            Captured.Add((request.Method.Method, url, headers, body));
        }
        var match = routes.FirstOrDefault(r => url.StartsWith(r.Key, StringComparison.Ordinal));
        var (status, responseBody) = match.Key is null ? (HttpStatusCode.NotFound, "{}") : match.Value;
        return new HttpResponseMessage(status)
        {
            Content = new StringContent(responseBody, Encoding.UTF8, "application/json"),
        };
    }

    public static HttpClient Client(Dictionary<string, (HttpStatusCode, string)> routes, out FakeHttp handler)
    {
        handler = new FakeHttp(routes);
        return new HttpClient(handler);
    }
}
