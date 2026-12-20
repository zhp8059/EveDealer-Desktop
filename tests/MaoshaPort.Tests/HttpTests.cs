using System.Net;
using MaoshaPort.Dscan;
using MaoshaPort.Http;

namespace MaoshaPort.Tests;

internal static class HttpTests
{
    public static void Register(TestRunner runner)
    {
        runner.Add("http: anonymous GET retries 503 once and succeeds", GetRetry);
        runner.Add("http: anonymous POST is not retried on 503", PostNoRetry);
    }

    private static async Task GetRetry()
    {
        var handler = new MockHandler()
            .Raw("""{"code":"unavailable","message":"later"}""", HttpStatusCode.ServiceUnavailable)
            .Raw(Fixtures.Text("incursions.json"));
        using var client = NewClient(handler);
        var incursions = await client.Incursions.GetCurrentAsync();
        AssertEx.Equal(4, incursions.Items.Count);
        AssertEx.Equal(2, handler.Requests.Count);
        AssertEx.Equal("GET", handler.Requests[0].Method);
        AssertEx.Equal("GET", handler.Requests[1].Method);
        AssertEx.Equal<string?>(null, handler.Requests[0].Authorization);
        AssertEx.Equal<string?>(null, handler.Requests[1].Authorization);
    }

    private static async Task PostNoRetry()
    {
        var handler = new MockHandler().Raw("""{"code":"unavailable","message":"later"}""", HttpStatusCode.ServiceUnavailable);
        using var client = NewClient(handler);
        var error = await AssertEx.ThrowsAsync<MaoshaApiException>(() =>
            client.Dscan.CreateAsync(new DscanCreateRequest { Manual = { new DscanManualEntry { TypeId = 11961, Count = 1 } } }));
        AssertEx.Equal(HttpStatusCode.ServiceUnavailable, error.StatusCode);
        AssertEx.Equal("unavailable", error.Code);
        AssertEx.Equal("later", error.Message);
        AssertEx.Equal(1, handler.Requests.Count);
        AssertEx.Equal("POST", handler.Requests[0].Method);
        AssertEx.Equal("/api/dscan/v1/scans", handler.Requests[0].PathAndQuery);
        AssertEx.Equal<string?>(null, handler.Requests[0].Authorization);
    }

    private static MaoshaClient NewClient(MockHandler handler)
        => new(new MaoshaClientOptions
        {
            BaseUri = new Uri("https://example.test/"),
            HttpMessageHandler = handler,
            GetRetryDelay = TimeSpan.Zero,
        });
}
