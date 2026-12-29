using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using InControl.Services.Web;
using Xunit;

namespace InControl.Services.Tests.Web;

public class WebToolsTests
{
    private static string Sample() =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Web", "duckduckgo-sample.html"));

    /// <summary>
    /// Answers every request with one canned response and remembers what was asked.
    /// </summary>
    private sealed class CannedHandler(string body, string mediaType = "text/html") : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, mediaType),
                RequestMessage = request
            });
        }
    }

    [Fact]
    public void ParseDuckDuckGo_ReadsTitlesRealLinksAndSnippets()
    {
        var results = WebTools.ParseDuckDuckGo(Sample());

        results.Should().HaveCount(2);
        results[0].Url.Should().Be("https://github.com/mcp-tool-shop-org/incontrol");
        results[0].Title.Should().StartWith("GitHub - mcp-tool-shop-org/incontrol");
        results[0].Snippet.Should().Contain("Ollama chat for Windows");
        results[0].Snippet.Should().NotContain("<b>");
        results[1].Url.Should().Be("https://github.com/mcp-tool-shop-org");
    }

    [Fact]
    public void ParseDuckDuckGo_WithNoResults_IsEmpty()
    {
        WebTools.ParseDuckDuckGo("<html><body>No results.</body></html>").Should().BeEmpty();
    }

    [Fact]
    public async Task Search_SendsTheQueryToDuckDuckGo_AndNumbersTheResults()
    {
        var handler = new CannedHandler(Sample());
        var tools = new WebTools(NullLogger<WebTools>.Instance, handler);

        var text = await tools.SearchAsTextAsync("incontrol github", CancellationToken.None);

        handler.Requests.Single().AbsoluteUri.Should().Be("https://html.duckduckgo.com/html/?q=incontrol%20github");
        text.Should().StartWith("1. GitHub - mcp-tool-shop-org/incontrol");
        text.Should().Contain("\nhttps://github.com/mcp-tool-shop-org/incontrol\n");
        text.Should().Contain("2. ");
    }

    [Fact]
    public async Task Search_WithAnEmptyQuery_DoesNotGoOnline()
    {
        var handler = new CannedHandler(Sample());
        var tools = new WebTools(NullLogger<WebTools>.Instance, handler);

        (await tools.SearchAsTextAsync("  ", CancellationToken.None)).Should().Contain("empty");
        handler.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("http://127.0.0.1:11434/api/tags")]
    [InlineData("http://localhost:8080/")]
    [InlineData("http://192.168.1.10/")]
    [InlineData("http://10.0.0.5/")]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    [InlineData("http://[::1]/")]
    public async Task ReadPage_RefusesThisPcAndPrivateNetworks(string url)
    {
        var handler = new CannedHandler("secret");
        var tools = new WebTools(NullLogger<WebTools>.Instance, handler);

        var text = await tools.ReadPageAsync(url, CancellationToken.None);

        text.Should().Contain("only reads public pages");
        handler.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("file:///C:/Windows/win.ini")]
    [InlineData("ftp://example.com/x")]
    [InlineData("not a url")]
    public async Task ReadPage_RefusesAnythingButHttp(string url)
    {
        var tools = new WebTools(NullLogger<WebTools>.Instance, new CannedHandler("x"));

        (await tools.ReadPageAsync(url, CancellationToken.None)).Should().Contain("not an http or https address");
    }

    [Fact]
    public async Task ReadPage_ReturnsThePageAsText()
    {
        var html = "<html><head><title>t</title><script>var x=1;</script></head><body><h1>Release notes</h1><p>Version 2.0 adds <b>attachments</b>.</p></body></html>";
        var tools = new WebTools(NullLogger<WebTools>.Instance, new CannedHandler(html));

        var text = await tools.ReadPageAsync("https://93.184.215.14/notes", CancellationToken.None);

        text.Should().Contain("Release notes");
        text.Should().Contain("Version 2.0 adds attachments.");
        text.Should().NotContain("var x");
        text.Should().NotContain("<p>");
    }

    [Fact]
    public async Task ReadPage_RefusesBinaryContent()
    {
        var tools = new WebTools(NullLogger<WebTools>.Instance, new CannedHandler("PK", "application/zip"));

        (await tools.ReadPageAsync("https://93.184.215.14/a.zip", CancellationToken.None)).Should().Contain("not a text page");
    }

    [Fact]
    public void HtmlToText_DropsStylesAndDecodesEntities()
    {
        WebTools.HtmlToText("<style>p{}</style><p>Fish &amp; chips</p><p>Two</p>").Should().Be("Fish & chips\nTwo");
    }

    [Fact]
    public void Tools_DescribeWhatTheyDid()
    {
        var tools = new WebTools(NullLogger<WebTools>.Instance, new CannedHandler("")).Tools;

        tools.Select(t => t.Name).Should().Equal("web_search", "read_web_page");
        tools[0].Describe(new Dictionary<string, string> { ["query"] = "ollama" }).Should().Be("Searched the web: ollama");
        tools[1].Describe(new Dictionary<string, string> { ["url"] = "https://github.com/x" }).Should().Be("Read github.com");
    }

    private sealed class SequenceHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
        : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request.RequestUri!);
            return respond(request, ct);
        }
    }

    private static HttpResponseMessage RedirectResponse(HttpStatusCode status, string location, HttpRequestMessage request)
    {
        var response = new HttpResponseMessage(status) { RequestMessage = request };
        response.Headers.TryAddWithoutValidation("Location", location);
        return response;
    }

    [Theory]
    [InlineData(HttpStatusCode.MovedPermanently, "http://127.0.0.1:11434/api/tags")]
    [InlineData(HttpStatusCode.Found, "http://192.168.1.1/admin")]
    [InlineData(HttpStatusCode.SeeOther, "http://10.0.0.1/secret")]
    [InlineData(HttpStatusCode.TemporaryRedirect, "http://169.254.169.254/latest/meta-data/")]
    [InlineData(HttpStatusCode.PermanentRedirect, "http://[::1]/")]
    public async Task ReadPage_RejectsRedirectToPrivateAddress_WithoutRequestingPrivateTarget(HttpStatusCode status, string location)
    {
        var handler = new SequenceHandler((req, _) =>
            Task.FromResult(RedirectResponse(status, location, req)));
        using var tools = new WebTools(NullLogger<WebTools>.Instance, handler);

        var text = await tools.ReadPageAsync("https://93.184.215.14/start", CancellationToken.None);

        text.Should().Contain("redirected to a private address");
        handler.Requests.Should().ContainSingle(u => u.AbsoluteUri == "https://93.184.215.14/start");
    }

    [Theory]
    [InlineData("file:///C:/Windows/win.ini")]
    [InlineData("ftp://93.184.215.14/archive.txt")]
    [InlineData("javascript:alert(1)")]
    public async Task ReadPage_RejectsRedirectToNonHttpScheme(string location)
    {
        var handler = new SequenceHandler((req, _) =>
            Task.FromResult(RedirectResponse(HttpStatusCode.Found, location, req)));
        using var tools = new WebTools(NullLogger<WebTools>.Instance, handler);

        var text = await tools.ReadPageAsync("https://93.184.215.14/start", CancellationToken.None);

        text.Should().Contain("not an http or https address");
        handler.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task ReadPage_FollowsMultiHopPublicRedirectChainAndRelativeLocation()
    {
        var handler = new SequenceHandler((req, _) =>
        {
            return req.RequestUri!.AbsoluteUri switch
            {
                "https://93.184.215.14/hop0" => Task.FromResult(RedirectResponse(HttpStatusCode.MovedPermanently, "https://93.184.215.15/dir/hop1", req)),
                "https://93.184.215.15/dir/hop1" => Task.FromResult(RedirectResponse(HttpStatusCode.Found, "hop2", req)),
                "https://93.184.215.15/dir/hop2" => Task.FromResult(RedirectResponse(HttpStatusCode.TemporaryRedirect, "/final", req)),
                "https://93.184.215.15/final" => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("<html><body><p>Reached final page</p></body></html>", System.Text.Encoding.UTF8, "text/html"),
                    RequestMessage = req
                }),
                _ => throw new InvalidOperationException($"Unexpected request {req.RequestUri}")
            };
        });

        using var tools = new WebTools(NullLogger<WebTools>.Instance, handler);
        var text = await tools.ReadPageAsync("https://93.184.215.14/hop0", CancellationToken.None);

        text.Should().StartWith("https://93.184.215.15/final\n\n");
        text.Should().Contain("Reached final page");
        handler.Requests.Select(u => u.AbsoluteUri).Should().Equal(
            "https://93.184.215.14/hop0",
            "https://93.184.215.15/dir/hop1",
            "https://93.184.215.15/dir/hop2",
            "https://93.184.215.15/final");
    }

    [Fact]
    public async Task ReadPage_RejectsRedirectChainExceedingHopLimit()
    {
        var count = 0;
        var handler = new SequenceHandler((req, _) =>
        {
            count++;
            return Task.FromResult(RedirectResponse(HttpStatusCode.Found, $"/hop{count}", req));
        });

        using var tools = new WebTools(NullLogger<WebTools>.Instance, handler);
        var text = await tools.ReadPageAsync("https://93.184.215.14/hop0", CancellationToken.None);

        text.Should().Contain("redirected too many times");
        handler.Requests.Should().HaveCount(WebTools.MaxRedirects + 1);
    }

    [Fact]
    public async Task ConnectToPublicEndpointAsync_RejectsPrivateCgnatAndIpv4MappedIpv6Addresses()
    {
        var privateCases = new[]
        {
            new[] { IPAddress.Loopback },
            new[] { IPAddress.Parse("10.0.0.1") },
            new[] { IPAddress.Parse("100.64.0.1") },
            new[] { IPAddress.Parse("169.254.169.254") },
            new[] { IPAddress.Parse("192.168.0.10") },
            new[] { IPAddress.Parse("::ffff:127.0.0.1") },
            new[] { IPAddress.Parse("fc00::1") },
            // Mixed public + private DNS response must be rejected as a whole.
            new[] { IPAddress.Parse("93.184.215.14"), IPAddress.Parse("10.1.2.3") }
        };

        foreach (var addresses in privateCases)
        {
            var act = async () => await WebTools.ConnectToPublicEndpointAsync(
                new DnsEndPoint("rebind.example", 443),
                (_, _) => Task.FromResult(addresses),
                CancellationToken.None);

            await act.Should().ThrowAsync<WebTools.PrivateNetworkAddressException>();
        }
    }

    [Fact]
    public async Task ReadPage_CatchesConnectTimePrivateNetworkException_AndReturnsPrivateRefusal()
    {
        var handler = new SequenceHandler((_, _) =>
            throw new WebTools.PrivateNetworkAddressException("rebind.example"));
        using var tools = new WebTools(
            NullLogger<WebTools>.Instance,
            handler,
            dnsResolver: (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.215.14") }));

        var text = await tools.ReadPageAsync("https://rebind.example/page", CancellationToken.None);

        text.Should().Contain("only reads public pages");
    }

    [Fact]
    public async Task Search_FollowsPublicRedirect_AndRejectsPrivateRedirect()
    {
        var okHandler = new SequenceHandler((req, _) =>
        {
            if (req.RequestUri!.Host == "html.duckduckgo.com")
                return Task.FromResult(RedirectResponse(HttpStatusCode.Found, "https://93.184.215.14/search", req));

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Sample(), System.Text.Encoding.UTF8, "text/html"),
                RequestMessage = req
            });
        });

        using var okTools = new WebTools(NullLogger<WebTools>.Instance, okHandler);
        var okText = await okTools.SearchAsTextAsync("incontrol", CancellationToken.None);
        okText.Should().StartWith("1. GitHub - mcp-tool-shop-org/incontrol");

        var badHandler = new SequenceHandler((req, _) =>
            Task.FromResult(RedirectResponse(HttpStatusCode.Found, "http://127.0.0.1/internal", req)));
        using var badTools = new WebTools(NullLogger<WebTools>.Instance, badHandler);
        var badText = await badTools.SearchAsTextAsync("incontrol", CancellationToken.None);
        badText.Should().Contain("redirected to a private address");
        badHandler.Requests.Should().ContainSingle();
    }
}
