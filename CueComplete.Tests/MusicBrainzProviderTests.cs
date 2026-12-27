using System.Net;
using System.Net.Http.Headers;
using CueComplete.Core;
using CueComplete.Core.Metadata;
using MetaBrainz.Common;
using MetaBrainz.MusicBrainz;
using Xunit;

namespace CueComplete.Tests;

public class MusicBrainzProviderTests
{
    private static MusicBrainzProvider CreateProvider(
        HttpClient? httpClient = null,
        Action<string>? log = null,
        string? contact = null,
        TimeSpan? minInterval = null,
        int maxRetries = 3,
        TimeSpan? maxRetryDelay = null,
        List<TimeSpan>? recordedDelays = null,
        FakeClock? clock = null,
        Query? mbClient = null)
    {
        clock ??= new FakeClock(new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero));
        recordedDelays ??= new List<TimeSpan>();

        return new MusicBrainzProvider(
            httpClient ?? new HttpClient(new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)))),
            log,
            contact,
            new MusicBrainzProvider.RateLimiterState(),
            minInterval ?? TimeSpan.FromMilliseconds(1100),
            maxRetries,
            maxRetryDelay ?? TimeSpan.FromSeconds(30),
            (delay, _) =>
            {
                recordedDelays.Add(delay);
                clock.Advance(delay);
                return Task.CompletedTask;
            },
            () => clock.Now,
            mbClient);
    }

    [Theory]
    [InlineData(null, "https://github.com/demoded/CueComplete")]
    [InlineData("", "https://github.com/demoded/CueComplete")]
    [InlineData("   ", "https://github.com/demoded/CueComplete")]
    [InlineData("https://example.com/contact", "https://example.com/contact")]
    [InlineData("http://example.com/contact", "http://example.com/contact")]
    [InlineData("mailto:me@example.com", "mailto:me@example.com")]
    [InlineData("me@example.com", "mailto:me@example.com")]
    [InlineData("  me@example.com  ", "mailto:me@example.com")]
    public void NormalizeContact_ReturnsExpectedFormat(string? input, string expected)
    {
        Assert.Equal(expected, MusicBrainzProvider.NormalizeContact(input));
    }

    [Fact]
    public void Constructor_SetsUserAgentWithVersionAndNormalizedContact_WhenEmpty()
    {
        var httpClient = new HttpClient();
        _ = CreateProvider(httpClient: httpClient, contact: "test@example.com");

        var userAgent = httpClient.DefaultRequestHeaders.UserAgent.ToString();
        Assert.Contains($"CueComplete/{MusicBrainzProvider.GetAppVersion()}", userAgent);
        Assert.Contains("(mailto:test@example.com)", userAgent);
    }

    [Fact]
    public void Constructor_SetsDefaultRepoUrl_WhenContactNotProvided()
    {
        var httpClient = new HttpClient();
        _ = CreateProvider(httpClient: httpClient, contact: null);

        var userAgent = httpClient.DefaultRequestHeaders.UserAgent.ToString();
        Assert.Contains($"CueComplete/{MusicBrainzProvider.GetAppVersion()}", userAgent);
        Assert.Contains("(https://github.com/demoded/CueComplete)", userAgent);
    }

    [Fact]
    public void Constructor_PreservesExistingUserAgent_WhenAlreadySet()
    {
        var httpClient = new HttpClient();
        httpClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("CustomApp", "9.9"));

        _ = CreateProvider(httpClient: httpClient, contact: "test@example.com");

        Assert.Equal("CustomApp/9.9", httpClient.DefaultRequestHeaders.UserAgent.ToString());
    }

    [Fact]
    public async Task ExecuteThrottledWithRetryAsync_EnforcesPostCompletionDelay_EvenAfterFailure()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero));
        var delays = new List<TimeSpan>();
        var provider = CreateProvider(minInterval: TimeSpan.FromMilliseconds(1100), recordedDelays: delays, clock: clock);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.ExecuteThrottledWithRetryAsync<int>("first", _ =>
            {
                clock.Advance(TimeSpan.FromMilliseconds(1500));
                throw new InvalidOperationException("boom");
            }));

        Assert.Empty(delays);

        var callTime = DateTimeOffset.MinValue;
        var result = await provider.ExecuteThrottledWithRetryAsync("second", _ =>
        {
            callTime = clock.Now;
            return Task.FromResult(42);
        });

        Assert.Equal(42, result);
        Assert.Single(delays);
        Assert.Equal(TimeSpan.FromMilliseconds(1100), delays[0]);
        Assert.Equal(new DateTimeOffset(2026, 12, 27, 12, 0, 2, 600, TimeSpan.Zero), callTime);
    }

    [Fact]
    public async Task ExecuteThrottledWithRetryAsync_RetriesNestedHttp503WithExponentialBackoff()
    {
        var delays = new List<TimeSpan>();
        var logs = new List<string>();
        var provider = CreateProvider(log: logs.Add, recordedDelays: delays);

        int attempts = 0;
        var result = await provider.ExecuteThrottledWithRetryAsync("CatNo search", _ =>
        {
            attempts++;
            if (attempts < 4)
            {
                var inner = new HttpError(HttpStatusCode.ServiceUnavailable, "Service Unavailable", new Version(1, 1), "busy");
                throw new HttpError(HttpStatusCode.ServiceUnavailable, "Service Unavailable", new Version(1, 1), "outer busy", inner);
            }
            return Task.FromResult("ok");
        });

        Assert.Equal("ok", result);
        Assert.Equal(4, attempts);
        Assert.Equal(new[] { TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8) }, delays);
        Assert.Equal(3, logs.Count);
    }

    [Fact]
    public async Task ExecuteThrottledWithRetryAsync_HonorsRetryAfterHeaderAndCapsDelay()
    {
        var clock = new FakeClock(new DateTimeOffset(2026, 12, 27, 12, 0, 0, TimeSpan.Zero));
        var delays = new List<TimeSpan>();
        var provider = CreateProvider(maxRetryDelay: TimeSpan.FromSeconds(10), recordedDelays: delays, clock: clock);

        int attempts = 0;
        var result = await provider.ExecuteThrottledWithRetryAsync("lookup", async _ =>
        {
            attempts++;
            if (attempts == 1)
            {
                using var resp = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                resp.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(5));
                throw await HttpError.FromResponseAsync(resp, CancellationToken.None);
            }
            if (attempts == 2)
            {
                using var resp = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                resp.Headers.RetryAfter = new RetryConditionHeaderValue(clock.Now.AddSeconds(60));
                throw await HttpError.FromResponseAsync(resp, CancellationToken.None);
            }
            return "recovered";
        });

        Assert.Equal("recovered", result);
        Assert.Equal(new[] { TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10) }, delays);
    }

    [Fact]
    public async Task ExecuteThrottledWithRetryAsync_ThrowsAfterMaxRetriesOnPersistent503()
    {
        var delays = new List<TimeSpan>();
        var provider = CreateProvider(maxRetries: 2, recordedDelays: delays);

        int attempts = 0;
        await Assert.ThrowsAsync<HttpError>(() =>
            provider.ExecuteThrottledWithRetryAsync<string>("lookup", _ =>
            {
                attempts++;
                throw new HttpError(HttpStatusCode.ServiceUnavailable, "Service Unavailable", new Version(1, 1), "busy");
            }));

        Assert.Equal(3, attempts);
        Assert.Equal(new[] { TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4) }, delays);
    }

    [Fact]
    public async Task ExecuteThrottledWithRetryAsync_DoesNotRetryNon503HttpError()
    {
        var delays = new List<TimeSpan>();
        var provider = CreateProvider(recordedDelays: delays);

        int attempts = 0;
        await Assert.ThrowsAsync<HttpError>(() =>
            provider.ExecuteThrottledWithRetryAsync<string>("lookup", _ =>
            {
                attempts++;
                throw new HttpError(HttpStatusCode.NotFound, "Not Found", new Version(1, 1), "missing");
            }));

        Assert.Equal(1, attempts);
        Assert.Empty(delays);
    }

    [Fact]
    public async Task GetReleaseIdsFromFreeDbAsync_Retries503WithFreshRequestAndParsesReleaseIds()
    {
        var seenRequests = new List<HttpRequestMessage>();
        var delays = new List<TimeSpan>();
        var logs = new List<string>();
        int callCount = 0;

        var handler = new StubHttpMessageHandler((req, _) =>
        {
            seenRequests.Add(req);
            callCount++;
            if (callCount == 1)
            {
                var busy = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                busy.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(3));
                return Task.FromResult(busy);
            }

            var ok = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""<html><body><a href="/release/11111111-2222-3333-4444-555555555555">Match</a></body></html>""")
            };
            return Task.FromResult(ok);
        });

        var httpClient = new HttpClient(handler);
        var provider = CreateProvider(httpClient: httpClient, log: logs.Add, recordedDelays: delays);

        var result = await provider.GetReleaseIdsFromFreeDbAsync("840F0209");

        Assert.Equal(2, callCount);
        Assert.NotSame(seenRequests[0], seenRequests[1]);
        Assert.Single(delays);
        Assert.Equal(TimeSpan.FromSeconds(3), delays[0]);
        Assert.Single(result.ReleaseIds);
        Assert.Equal("11111111-2222-3333-4444-555555555555", result.ReleaseIds[0]);
        Assert.Contains(logs, l => l.Contains("HTTP 503") && l.Contains("retrying"));
    }

    [Fact]
    public async Task SearchAsync_QueriesCatNoBeforeDiscIdAndSkipsDiscIdWhenCatNoMatches()
    {
        var requestedUris = new List<string>();
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var uri = req.RequestUri!.ToString();
            requestedUris.Add(uri);

            string json;
            if (uri.Contains("/ws/2/release/?"))
            {
                json = """
                {
                  "created": "2026-12-27T00:00:00Z",
                  "count": 1,
                  "offset": 0,
                  "releases": [
                    {
                      "id": "5c229f1f-6474-4a75-af89-a5ed9f14e3c6",
                      "score": 100,
                      "title": "Pawn and Prophecy",
                      "date": "2018-02-14",
                      "country": "JP",
                      "barcode": "4527516017323",
                      "artist-credit": [{ "name": "Mike LePond's Silent Assassins", "artist": { "id": "00000000-0000-0000-0000-000000000001", "name": "Mike LePond's Silent Assassins" } }]
                    }
                  ]
                }
                """;
            }
            else
            {
                json = """
                {
                  "id": "5c229f1f-6474-4a75-af89-a5ed9f14e3c6",
                  "title": "Pawn and Prophecy",
                  "date": "2018-02-14",
                  "country": "JP",
                  "barcode": "4527516017323",
                  "artist-credit": [{ "name": "Mike LePond's Silent Assassins", "artist": { "id": "00000000-0000-0000-0000-000000000001", "name": "Mike LePond's Silent Assassins" } }],
                  "label-info": [{ "catalog-number": "MICP-11397", "label": { "id": "00000000-0000-0000-0000-000000000002", "name": "Avalon" } }],
                  "media": [{ "position": 1, "track-count": 9, "discs": [], "tracks": [] }],
                  "relations": []
                }
                """;
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
            });
        });

        var mbHttpClient = new HttpClient(handler);
        var mbClient = new Query(mbHttpClient, takeOwnership: true);
        var provider = CreateProvider(minInterval: TimeSpan.Zero, mbClient: mbClient);

        var source = new CueData
        {
            Artist = "Mike Lepond's Silent Assassins",
            Album = "Pawn And Prophecy (Japan)",
            CatalogNumber = "MICP-11397",
            DiscId = "840F0209",
            MusicBrainzDiscId = "UsSwL3uq71YJ3D0rgox_X.VJ5qI-",
            MusicBrainzToc = new[] { 1, 9, 100000, 150, 10000, 20000, 30000, 40000, 50000, 60000, 70000, 80000 }
        };

        var results = await provider.SearchAsync(source);

        Assert.Single(results);
        Assert.Equal("Pawn and Prophecy", results[0].Album);
        Assert.DoesNotContain(requestedUris, u => u.Contains("/ws/2/discid/"));
        Assert.DoesNotContain(requestedUris, u => u.Contains("freedbid"));
    }

    [Fact]
    public async Task SearchAsync_FallsBackToDiscIdWithTocAndSkipsMismatchedArtists_WithoutLuceneDiscIdQuery()
    {
        var requestedUris = new List<string>();
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            var uri = req.RequestUri!.ToString();
            requestedUris.Add(uri);

            string json;
            if (uri.Contains("/ws/2/release/?"))
            {
                json = """{ "created": "2026-12-27T00:00:00Z", "count": 0, "offset": 0, "releases": [] }""";
            }
            else if (uri.Contains("/ws/2/discid/"))
            {
                json = """
                {
                  "id": "cIBS12MIDnSpEAmeLttThOELY9I-",
                  "offset-count": 11,
                  "offsets": [150, 19670, 38395, 63795, 81590, 106595, 128860, 143125, 164837, 185740, 214945],
                  "sectors": 237622,
                  "releases": [
                    {
                      "id": "11111111-1111-1111-1111-111111111111",
                      "title": "x x x",
                      "artist-credit": [{ "name": "Sawako", "artist": { "id": "00000000-0000-0000-0000-000000000010", "name": "Sawako" } }]
                    },
                    {
                      "id": "af41373e-b8c9-43c4-b20d-c94a0c8b6227",
                      "title": "Pump",
                      "date": "1989-09-25",
                      "country": "JP",
                      "barcode": "4988014729543",
                      "artist-credit": [{ "name": "Aerosmith", "artist": { "id": "3d2b98e5-556f-4451-a3ff-c50ea18d57cb", "name": "Aerosmith" } }],
                      "label-info": [{ "catalog-number": "22P2-2954", "label": { "id": "0fadc2ce-f7de-4e27-bbe6-612b317e716b", "name": "Geffen" } }]
                    }
                  ]
                }
                """;
            }
            else if (uri.Contains("/ws/2/release/af41373e-b8c9-43c4-b20d-c94a0c8b6227"))
            {
                json = """
                {
                  "id": "af41373e-b8c9-43c4-b20d-c94a0c8b6227",
                  "title": "Pump",
                  "date": "1989-09-25",
                  "country": "JP",
                  "barcode": "4988014729543",
                  "artist-credit": [{ "name": "Aerosmith", "artist": { "id": "3d2b98e5-556f-4451-a3ff-c50ea18d57cb", "name": "Aerosmith" } }],
                  "label-info": [{ "catalog-number": "22P2-2954", "label": { "id": "0fadc2ce-f7de-4e27-bbe6-612b317e716b", "name": "Geffen" } }],
                  "media": [{ "position": 1, "track-count": 11, "discs": [{ "id": "cIBS12MIDnSpEAmeLttThOELY9I-", "sectors": 237622, "offset-count": 11, "offsets": [150, 19670, 38395, 63795, 81590, 106595, 128860, 143125, 164837, 185740, 214945] }], "tracks": [] }],
                  "relations": []
                }
                """;
            }
            else
            {
                throw new InvalidOperationException($"Unexpected request URI: {uri}");
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
            });
        });

        var mbHttpClient = new HttpClient(handler);
        var mbClient = new Query(mbHttpClient, takeOwnership: true);
        var logs = new List<string>();
        var provider = CreateProvider(log: logs.Add, minInterval: TimeSpan.Zero, mbClient: mbClient);

        var source = new CueData
        {
            Artist = "Aerosmith",
            Album = "Pump",
            CatalogNumber = "NO-MATCH",
            MusicBrainzDiscId = "cIBS12MIDnSpEAmeLttThOELY9I-",
            MusicBrainzToc = new[] { 1, 11, 237622, 150, 19670, 38395, 63795, 81590, 106595, 128860, 143125, 164837, 185740, 214945 }
        };

        var results = await provider.SearchAsync(source);

        Assert.True(results.Count == 1, $"Expected 1 result, got {results.Count}. URIs: {string.Join(" | ", requestedUris)}\nLogs:\n{string.Join("\n", logs)}");
        Assert.Equal("Pump", results[0].Album);
        Assert.Equal("22P2-2954", results[0].CatalogNumber);
        Assert.Equal("4988014729543", results[0].Barcode);
        Assert.Contains(requestedUris, u => u.Contains("/ws/2/discid/cIBS12MIDnSpEAmeLttThOELY9I-") && u.Contains("toc=") && !u.Contains("discids"));
        Assert.DoesNotContain(requestedUris, u => u.Contains("cdtoc"));
        Assert.DoesNotContain(requestedUris, u => u.Contains("11111111-1111-1111-1111-111111111111"));
        Assert.Contains(logs, l => l.Contains("af41373e-b8c9-43c4-b20d-c94a0c8b6227"));
    }

    private sealed class FakeClock
    {
        public DateTimeOffset Now { get; private set; }
        public FakeClock(DateTimeOffset initial) => Now = initial;
        public void Advance(TimeSpan duration) => Now += duration;
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;
        public StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) => _handler = handler;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => _handler(request, cancellationToken);
    }
}
