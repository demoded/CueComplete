using System.Net;
using CueComplete.Core;
using CueComplete.Core.Metadata;
using Xunit;

namespace CueComplete.Tests;

public class DiscogsProviderTests
{
    [Fact]
    public async Task PerformDiscogsCatNoSearchAsync_PopulatesLabelAndCatNoFromFullReleaseWhenSearchResultHasCompanyAndEmptyCatNo()
    {
        const string searchJson = """
        {
            "results": [
                {
                    "title": "Frozen Crown - The Fallen King",
                    "country": "Japan",
                    "year": "2018",
                    "label": ["Scarlet", "Avalon", "Marquee Inc."],
                    "catno": "",
                    "barcode": ["4 527516 017286", "JASRAC"],
                    "resource_url": "https://api.discogs.com/releases/11737396"
                }
            ]
        }
        """;

        const string releaseJson = """
        {
            "id": 11737396,
            "title": "The Fallen King",
            "country": "Japan",
            "released": "2018-01-24",
            "artists": [{ "name": "Frozen Crown", "anv": "" }],
            "labels": [{ "name": "Avalon", "catno": "MICP-11393", "entity_type_name": "Label" }],
            "companies": [
                { "name": "Scarlet", "catno": "", "entity_type_name": "Licensed From" },
                { "name": "Marquee Inc.", "catno": "", "entity_type_name": "Manufactured By" }
            ],
            "identifiers": [{ "type": "Barcode", "value": "4 527516 017286" }]
        }
        """;

        var handler = new RoutingMockHttpMessageHandler(new Dictionary<string, string>
        {
            ["https://api.discogs.com/database/search?catno=MICP-11393&type=release"] = searchJson,
            ["https://api.discogs.com/releases/11737396"] = releaseJson
        });

        using var httpClient = new HttpClient(handler);
        var provider = new DiscogsProvider("key", "secret", "token", httpClient);
        var sourceData = new CueData
        {
            Artist = "Frozen Crown",
            Album = "The Fallen King",
            CatalogNumber = "MICP-11393"
        };
        var results = new List<CueData>();

        await provider.PerformDiscogsCatNoSearchAsync("MICP-11393", sourceData, results);

        var result = Assert.Single(results);
        Assert.Equal("Avalon", result.Label);
        Assert.Equal("MICP-11393", result.CatalogNumber);
    }

    [Fact]
    public async Task FetchAndApplyDiscogsDataAsync_FillsMissingCatNoWithoutOverwritingExistingMusicBrainzLabel()
    {
        const string releaseJson = """
        {
            "title": "The Fallen King",
            "labels": [{ "name": "Avalon", "catno": "MICP-11393" }]
        }
        """;

        var handler = new RoutingMockHttpMessageHandler(new Dictionary<string, string>
        {
            ["https://api.discogs.com/releases/11737396"] = releaseJson
        });

        using var httpClient = new HttpClient(handler);
        var provider = new DiscogsProvider("key", "secret", "token", httpClient);
        var cueData = new CueData
        {
            Source = "[MB]",
            Label = "Avalon (JP)"
        };

        await provider.FetchAndApplyDiscogsDataAsync(cueData, "https://api.discogs.com/releases/11737396", isDirectReleaseUrl: true);

        Assert.Equal("Avalon (JP)", cueData.Label);
        Assert.Equal("MICP-11393", cueData.CatalogNumber);
    }

    [Fact]
    public async Task FetchAndApplyDiscogsDataAsync_PreservesExistingMusicBrainzCatNo()
    {
        const string releaseJson = """
        {
            "title": "The Fallen King",
            "labels": [{ "name": "Avalon", "catno": "MICP-11393" }]
        }
        """;

        var handler = new RoutingMockHttpMessageHandler(new Dictionary<string, string>
        {
            ["https://api.discogs.com/releases/11737396"] = releaseJson
        });

        using var httpClient = new HttpClient(handler);
        var provider = new DiscogsProvider("key", "secret", "token", httpClient);
        var cueData = new CueData
        {
            Source = "[MB]",
            Label = "Avalon",
            CatalogNumber = "EXISTING-123"
        };

        await provider.FetchAndApplyDiscogsDataAsync(cueData, "https://api.discogs.com/releases/11737396", isDirectReleaseUrl: true);

        Assert.Equal("Avalon", cueData.Label);
        Assert.Equal("EXISTING-123", cueData.CatalogNumber);
    }

    [Fact]
    public async Task SendWithRateLimitAndRetryAsync_EnforcesMinimumIntervalBetweenRequests()
    {
        var now = new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero);
        var delays = new List<TimeSpan>();
        int calls = 0;

        var handler = new DelegateMockHttpMessageHandler((req, ct) =>
        {
            calls++;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        });

        using var httpClient = new HttpClient(handler);
        var provider = CreateTestProvider(httpClient, TimeSpan.FromMilliseconds(1050), 3, TimeSpan.FromSeconds(60),
            delayAsync: (d, _) => { delays.Add(d); now += d; return Task.CompletedTask; },
            utcNow: () => now);

        using var res1 = await provider.SendWithRateLimitAndRetryAsync("op1", () => new HttpRequestMessage(HttpMethod.Get, "https://api.discogs.com/releases/1"));
        now += TimeSpan.FromMilliseconds(200);
        using var res2 = await provider.SendWithRateLimitAndRetryAsync("op2", () => new HttpRequestMessage(HttpMethod.Get, "https://api.discogs.com/releases/2"));

        Assert.Equal(2, calls);
        Assert.Single(delays);
        Assert.Equal(TimeSpan.FromMilliseconds(850), delays[0]);
    }

    [Fact]
    public async Task SendWithRateLimitAndRetryAsync_RetriesOn429WithExponentialBackoffAndFreshRequest()
    {
        var now = new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero);
        var delays = new List<TimeSpan>();
        var logs = new List<string>();
        var seenRequests = new List<HttpRequestMessage>();
        int calls = 0;

        var handler = new DelegateMockHttpMessageHandler((req, ct) =>
        {
            seenRequests.Add(req);
            Assert.NotNull(req.Headers.Authorization);
            calls++;
            return calls < 3
                ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        });

        using var httpClient = new HttpClient(handler);
        var provider = CreateTestProvider(httpClient, TimeSpan.FromMilliseconds(1050), 3, TimeSpan.FromSeconds(60),
            delayAsync: (d, _) => { delays.Add(d); now += d; return Task.CompletedTask; },
            utcNow: () => now,
            logCallback: logs.Add);

        using var res = await provider.SendWithRateLimitAndRetryAsync("search", () => new HttpRequestMessage(HttpMethod.Get, "https://api.discogs.com/database/search?catno=X"));

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal(3, calls);
        Assert.Equal(new[] { TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4) }, delays);
        Assert.Equal(3, seenRequests.Distinct().Count());
        Assert.Equal(2, logs.Count(l => l.Contains("HTTP 429")));
    }

    [Fact]
    public async Task SendWithRateLimitAndRetryAsync_HonorsRetryAfterHeaderClampedToMaxDelay()
    {
        var now = new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero);
        var delays = new List<TimeSpan>();
        int calls = 0;

        var handler = new DelegateMockHttpMessageHandler((req, ct) =>
        {
            calls++;
            if (calls == 1)
            {
                var r = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(120));
                return r;
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        });

        using var httpClient = new HttpClient(handler);
        var provider = CreateTestProvider(httpClient, TimeSpan.FromMilliseconds(1050), 3, TimeSpan.FromSeconds(60),
            delayAsync: (d, _) => { delays.Add(d); now += d; return Task.CompletedTask; },
            utcNow: () => now);

        using var res = await provider.SendWithRateLimitAndRetryAsync("search", () => new HttpRequestMessage(HttpMethod.Get, "https://api.discogs.com/database/search?catno=X"));

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal(new[] { TimeSpan.FromSeconds(60) }, delays);
    }

    [Fact]
    public async Task SendWithRateLimitAndRetryAsync_StopsAfterMaxRetriesAndReturns429()
    {
        var now = new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero);
        var delays = new List<TimeSpan>();
        int calls = 0;

        var handler = new DelegateMockHttpMessageHandler((req, ct) =>
        {
            calls++;
            return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        });

        using var httpClient = new HttpClient(handler);
        var provider = CreateTestProvider(httpClient, TimeSpan.FromMilliseconds(1050), 2, TimeSpan.FromSeconds(60),
            delayAsync: (d, _) => { delays.Add(d); now += d; return Task.CompletedTask; },
            utcNow: () => now);

        using var res = await provider.SendWithRateLimitAndRetryAsync("search", () => new HttpRequestMessage(HttpMethod.Get, "https://api.discogs.com/database/search?catno=X"));

        Assert.Equal(HttpStatusCode.TooManyRequests, res.StatusCode);
        Assert.Equal(3, calls); // initial + 2 retries
        Assert.Equal(new[] { TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4) }, delays);
    }

    [Fact]
    public async Task SendWithRateLimitAndRetryAsync_AppliesCooldownWhenRemainingRateLimitIsZero()
    {
        var now = new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero);
        var delays = new List<TimeSpan>();
        int calls = 0;

        var handler = new DelegateMockHttpMessageHandler((req, ct) =>
        {
            calls++;
            var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
            if (calls == 1)
                r.Headers.TryAddWithoutValidation("X-Discogs-Ratelimit-Remaining", "0");
            return r;
        });

        using var httpClient = new HttpClient(handler);
        var provider = CreateTestProvider(httpClient, TimeSpan.FromMilliseconds(1050), 3, TimeSpan.FromSeconds(60),
            delayAsync: (d, _) => { delays.Add(d); now += d; return Task.CompletedTask; },
            utcNow: () => now);

        using var res1 = await provider.SendWithRateLimitAndRetryAsync("op1", () => new HttpRequestMessage(HttpMethod.Get, "https://api.discogs.com/releases/1"));
        using var res2 = await provider.SendWithRateLimitAndRetryAsync("op2", () => new HttpRequestMessage(HttpMethod.Get, "https://api.discogs.com/releases/2"));

        Assert.Equal(2, calls);
        Assert.Single(delays);
        Assert.Equal(DiscogsProvider.LowRemainingCooldown, delays[0]);
    }

    [Fact]
    public async Task FetchAndApplyDiscogsDataAsync_CachesMasterUrlAcrossReleases()
    {
        var now = new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero);
        int masterCalls = 0;

        const string release1Json = """
        { "title": "Ainsi Soit Je...", "master_url": "https://api.discogs.com/masters/50067" }
        """;
        const string release2Json = """
        { "title": "Ainsi Soit Je... (Repress)", "master_url": "https://api.discogs.com/masters/50067" }
        """;
        const string masterJson = """
        { "id": 50067, "year": 1988 }
        """;

        var handler = new DelegateMockHttpMessageHandler((req, ct) =>
        {
            var uri = req.RequestUri?.ToString() ?? "";
            if (uri == "https://api.discogs.com/releases/1")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(release1Json) };
            if (uri == "https://api.discogs.com/releases/2")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(release2Json) };
            if (uri == "https://api.discogs.com/masters/50067")
            {
                masterCalls++;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(masterJson) };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var httpClient = new HttpClient(handler);
        var provider = CreateTestProvider(httpClient, TimeSpan.Zero, 3, TimeSpan.FromSeconds(60),
            delayAsync: (_, _) => Task.CompletedTask,
            utcNow: () => now);

        var data1 = new CueData { Source = "[DC]" };
        var data2 = new CueData { Source = "[DC]" };

        await provider.FetchAndApplyDiscogsDataAsync(data1, "https://api.discogs.com/releases/1", isDirectReleaseUrl: true);
        await provider.FetchAndApplyDiscogsDataAsync(data2, "https://api.discogs.com/releases/2", isDirectReleaseUrl: true);

        Assert.Equal("1988", data1.Date);
        Assert.Equal("1988", data2.Date);
        Assert.Equal(1, masterCalls);
    }

    private static DiscogsProvider CreateTestProvider(
        HttpClient httpClient,
        TimeSpan minInterval,
        int maxRetries,
        TimeSpan maxRetryDelay,
        Func<TimeSpan, CancellationToken, Task> delayAsync,
        Func<DateTimeOffset> utcNow,
        Action<string>? logCallback = null)
    {
        return new DiscogsProvider(
            "key",
            "secret",
            "token",
            httpClient,
            logCallback,
            new DiscogsProvider.RateLimiterState(),
            minInterval,
            maxRetries,
            maxRetryDelay,
            delayAsync,
            utcNow);
    }

    private sealed class DelegateMockHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> _handler;

        public DelegateMockHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_handler(request, cancellationToken));
    }

    private sealed class RoutingMockHttpMessageHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, string> _responses;

        public RoutingMockHttpMessageHandler(Dictionary<string, string> responses)
        {
            _responses = responses;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri?.ToString() ?? "";
            if (_responses.TryGetValue(uri, out var json))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json)
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
