using System.Net;
using System.Text;
using CouchHud.Sdk;

namespace CouchHud.Core.Tests;

/// <summary>A web that answers by a part of the address; the last route set for a part wins, an unknown address is a 404. No socket.</summary>
internal sealed class TestWeb : HttpMessageHandler
{
    private sealed record Route(string Part, Func<CancellationToken, Task<HttpResponseMessage>> Answer);

    private readonly List<Route> _routes = [];

    public List<string> Requests { get; } = [];

    public int Count(string part)
    {
        lock (Requests) return Requests.Count(r => r.Contains(part, StringComparison.Ordinal));
    }

    private void Add(string part, Func<CancellationToken, Task<HttpResponseMessage>> answer)
    {
        lock (_routes)
        {
            _routes.RemoveAll(r => r.Part == part);
            _routes.Insert(0, new Route(part, answer));
        }
    }

    public TestWeb Json(string part, string body, HttpStatusCode status = HttpStatusCode.OK)
    {
        Add(part, _ => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") }));
        return this;
    }

    public TestWeb Bytes(string part, byte[] body)
    {
        Add(part, _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }));
        return this;
    }

    public TestWeb Redirect(string part, string target)
    {
        Add(part, _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri(target, UriKind.RelativeOrAbsolute) } }));
        return this;
    }

    public TestWeb Throws(string part, Exception error)
    {
        Add(part, _ => Task.FromException<HttpResponseMessage>(error));
        return this;
    }

    /// <summary>Never answers: only the caller's time limit ends it.</summary>
    public TestWeb Hangs(string part)
    {
        Add(part, async ct =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        return this;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var url = request.RequestUri!.ToString();
        lock (Requests) Requests.Add(url);
        Route? route;
        lock (_routes) route = _routes.FirstOrDefault(r => url.Contains(r.Part, StringComparison.Ordinal));
        return route?.Answer(ct) ?? Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    public HttpClient Client() => new(this);

    public static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "gameinfo", name + ".json"));

    public static LibraryItem Game(string id, string name) => new()
    {
        Id = id,
        Source = id.Split(':')[0],
        Name = name,
        Launch = new LaunchTarget(LaunchKind.Url, "x://")
    };
}
