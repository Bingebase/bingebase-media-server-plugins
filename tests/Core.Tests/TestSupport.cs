// Bingebase media server plugins. GPL-3.0-only.
using System.Collections.Concurrent;
using System.Net;
using System.Text;

namespace Bingebase.MediaServers.Core.Tests;

/// <summary>A clock the test moves by hand.</summary>
public sealed class FakeClock : IClock
{
    public FakeClock(DateTime start) => UtcNow = DateTime.SpecifyKind(start, DateTimeKind.Utc);

    public DateTime UtcNow { get; set; }

    public void Advance(TimeSpan by) => UtcNow += by;
}

/// <summary>One request as the fake server saw it.</summary>
public sealed record SeenRequest(HttpMethod Method, string Path, string? Authorization, string? Body, IReadOnlyDictionary<string, string> Headers, string Query = "")
{
    public Dictionary<string, object?> Json => (Core.Json.Parse(Body ?? "{}") as Dictionary<string, object?>)!;
}

/// <summary>An HTTP handler that answers from a script and records every request.</summary>
public sealed class FakeServer : HttpMessageHandler
{
    private readonly Func<SeenRequest, HttpResponseMessage> _answer;

    public FakeServer(Func<SeenRequest, HttpResponseMessage> answer) => _answer = answer;

    public ConcurrentQueue<SeenRequest> Requests { get; } = new();

    public List<SeenRequest> All => Requests.ToList();

    public static HttpResponseMessage Reply(int status, string? json = null, IDictionary<string, string>? headers = null)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status);
        if (json != null)
        {
            response.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        foreach (var pair in headers ?? new Dictionary<string, string>())
        {
            response.Headers.TryAddWithoutValidation(pair.Key, pair.Value);
        }

        return response;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(" ", h.Value), StringComparer.OrdinalIgnoreCase);
        var seen = new SeenRequest(request.Method, request.RequestUri!.AbsolutePath, request.Headers.Authorization?.ToString(), body, headers, request.RequestUri!.Query);
        Requests.Enqueue(seen);
        return _answer(seen);
    }
}

/// <summary>A handler that fails like a dead network.</summary>
public sealed class DeadNetwork : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => throw new HttpRequestException("Connection refused (bingebase.test:443)");
}

/// <summary>A logger that keeps every line.</summary>
public sealed class MemoryLogger : ICoreLogger
{
    public ConcurrentQueue<string> Lines { get; } = new();

    public string Text => string.Join("\n", Lines);

    public void Debug(string message) => Lines.Enqueue("DEBUG " + message);

    public void Info(string message) => Lines.Enqueue("INFO " + message);

    public void Warn(string message) => Lines.Enqueue("WARN " + message);

    public void Error(string message, Exception? exception = null) => Lines.Enqueue("ERROR " + message + (exception == null ? string.Empty : " " + exception.Message));
}

/// <summary>A fresh folder, deleted after the test.</summary>
public sealed class TempDir : IDisposable
{
    public TempDir()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "bb-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, true);
        }
        catch (IOException)
        {
        }
    }
}

/// <summary>Delays that do not wait, but are recorded.</summary>
public sealed class Delays
{
    public ConcurrentQueue<TimeSpan> Seen { get; } = new();

    public FakeClock? Clock { get; set; }

    public Task Delay(TimeSpan wait, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Seen.Enqueue(wait);
        Clock?.Advance(wait);
        return Task.CompletedTask;
    }
}

public static class Make
{
    public const string Token = "bbms_Zr3SecretTokenValue0123456789abcdefghijklm";
    public const string UserId = "ab12cd34ef5678901234567890abcdef";

    public static readonly DateTime Now = new(2026, 12, 11, 20, 15, 3, 250, DateTimeKind.Utc);

    public static ServerIdentity Server() => new()
    {
        Kind = "jellyfin",
        ProductName = "Jellyfin",
        ServerId = "4a1b77c0e5f14f1c9d6f0e2b1a3c5d7e",
        ServerName = "Den",
        ServerVersion = "12.4.0",
        PluginName = "Bingebase.Jellyfin",
        PluginVersion = "1.0.0.0",
        Runtime = "net10.0",
        OsArch = "linux-x64",
    };

    public static BingebaseApiClient Api(HttpMessageHandler handler, IClock? clock = null)
        => new(new HttpClient(handler), () => "https://bingebase.test", Server(), clock);

    public static MediaItem Movie(string title = "Heat", string? tmdb = "949") => new()
    {
        Kind = MediaKind.Movie,
        Title = title,
        Year = 1995,
        ProviderIds = tmdb == null ? null : new Dictionary<string, string?> { ["Tmdb"] = tmdb, ["Imdb"] = "tt0113277" },
        ServerItemId = "5f2a",
    };

    public static MediaItem Episode() => new()
    {
        Kind = MediaKind.Episode,
        Title = "Holston",
        SeriesTitle = "Silo",
        Year = 2023,
        SeriesProviderIds = new Dictionary<string, string?> { ["Tmdb"] = "125988", ["Tvdb"] = "403245" },
        ProviderIds = new Dictionary<string, string?> { ["Tmdb"] = "991002", ["Tvdb"] = "9400001" },
        SeasonNumber = 1,
        EpisodeNumber = 2,
        ServerItemId = "a9f0",
    };

    public static LinkStore LinkedStore(string folder, IClock clock, string userId = UserId, string token = Token, long linkId = 182, ICoreLogger? log = null)
    {
        var store = new LinkStore(folder, null, clock, log);
        store.SaveLink(userId, "anna", new DeviceTokenAnswer(token, linkId, "Anna"));
        return store;
    }

    public static string EventsOk(SeenRequest request)
    {
        var events = (List<object?>)request.Json["events"]!;
        var results = events.Select(e => new Dictionary<string, object?> { ["id"] = ((Dictionary<string, object?>)e!)["id"], ["status"] = "ok" }).ToList<object?>();
        return Core.Json.Serialize(new Dictionary<string, object?> { ["results"] = results });
    }
}
