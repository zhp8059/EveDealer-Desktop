using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using MaoshaPort.Common;

namespace MaoshaPort.Tests;

internal sealed class TestRunner
{
    private readonly List<(string Name, Func<Task> Body)> _tests = new();
    private readonly List<string> _failures = new();

    public void Add(string name, Action body) => _tests.Add((name, () => { body(); return Task.CompletedTask; }));
    public void Add(string name, Func<Task> body) => _tests.Add((name, body));

    public async Task<int> RunAsync()
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        foreach (var (name, body) in _tests)
        {
            try
            {
                await body();
                Console.WriteLine($"PASS  {name}");
            }
            catch (Exception ex)
            {
                _failures.Add(name);
                Console.WriteLine($"FAIL  {name}\n      {ex.GetType().Name}: {ex.Message}");
            }
        }

        Console.WriteLine($"\n{_tests.Count - _failures.Count}/{_tests.Count} passed");
        if (_failures.Count > 0)
        {
            Console.WriteLine("Failed: " + string.Join(", ", _failures));
        }

        return _failures.Count == 0 ? 0 : 1;
    }
}

internal static class AssertEx
{
    public static void True(bool condition, string? message = null)
    {
        if (!condition) throw new Exception(message ?? "Expected condition to be true.");
    }

    public static void False(bool condition, string? message = null) => True(!condition, message ?? "Expected condition to be false.");

    public static void Equal<T>(T expected, T actual, string? message = null)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new Exception($"{message ?? "Values differ"}: expected <{expected}> but got <{actual}>.");
        }
    }

    public static void SequenceEqual<T>(IEnumerable<T> expected, IEnumerable<T> actual, string? message = null)
    {
        var left = expected.ToList();
        var right = actual.ToList();
        if (!left.SequenceEqual(right))
        {
            throw new Exception($"{message ?? "Sequences differ"}: expected [{string.Join(", ", left)}] but got [{string.Join(", ", right)}].");
        }
    }

    public static void Near(double expected, double actual, double tolerance = 1e-9, string? message = null)
    {
        if (double.IsNaN(actual) || Math.Abs(expected - actual) > tolerance)
        {
            throw new Exception($"{message ?? "Numbers differ"}: expected {expected} ± {tolerance}, got {actual}.");
        }
    }

    public static T Throws<T>(Action action) where T : Exception
    {
        try
        {
            action();
        }
        catch (T ex)
        {
            return ex;
        }
        catch (Exception ex)
        {
            throw new Exception($"Expected {typeof(T).Name}, got {ex.GetType().Name}: {ex.Message}");
        }

        throw new Exception($"Expected {typeof(T).Name}, but no exception was thrown.");
    }

    public static async Task<T> ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try
        {
            await action();
        }
        catch (T ex)
        {
            return ex;
        }
        catch (Exception ex)
        {
            throw new Exception($"Expected {typeof(T).Name}, got {ex.GetType().Name}: {ex.Message}");
        }

        throw new Exception($"Expected {typeof(T).Name}, but no exception was thrown.");
    }
}

internal static class Fixtures
{
    private static readonly string Root = Path.Combine(AppContext.BaseDirectory, "Fixtures");

    public static string Text(string name) => File.ReadAllText(Path.Combine(Root, name));

    public static T Read<T>(string name)
    {
        var value = JsonSerializer.Deserialize<T>(Text(name), JsonOptions.Default);
        return value ?? throw new Exception($"Fixture {name} deserialized to null.");
    }
}

internal sealed record RecordedRequest(string Method, string Url, string PathAndQuery, string? Authorization, string? DscanToken, string Body);

internal sealed class MockHandler : HttpMessageHandler
{
    private readonly Queue<Func<HttpRequestMessage, HttpResponseMessage>> _responses = new();
    public List<RecordedRequest> Requests { get; } = new();

    public MockHandler Enqueue(Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        _responses.Enqueue(responder);
        return this;
    }

    public MockHandler Json(object body, HttpStatusCode status = HttpStatusCode.OK)
        => Enqueue(_ => new HttpResponseMessage(status)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
        });

    public MockHandler Raw(string text, HttpStatusCode status = HttpStatusCode.OK, string mediaType = "application/json")
        => Enqueue(_ => new HttpResponseMessage(status) { Content = new StringContent(text, Encoding.UTF8, mediaType) });

    public MockHandler Status(HttpStatusCode status) => Enqueue(_ => new HttpResponseMessage(status));

    public MockHandler Throws(Exception exception) => Enqueue(_ => throw exception);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        var headers = request.Headers;
        Requests.Add(new RecordedRequest(
            request.Method.Method,
            request.RequestUri!.ToString(),
            request.RequestUri.PathAndQuery,
            headers.Authorization?.ToString(),
            headers.TryGetValues("X-Dscan-Token", out var tokens) ? tokens.Single() : null,
            body));
        if (_responses.Count == 0)
        {
            throw new InvalidOperationException($"Unexpected HTTP request {request.Method} {request.RequestUri}");
        }

        return _responses.Dequeue()(request);
    }
}
