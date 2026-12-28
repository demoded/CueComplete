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
