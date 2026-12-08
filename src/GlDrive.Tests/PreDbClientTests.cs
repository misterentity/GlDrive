using System.Net;
using System.Net.Http;
using GlDrive.Downloads;
using Xunit;

namespace GlDrive.Tests;

public sealed class PreDbClientTests
{
    private sealed class CaptureHandler : HttpMessageHandler
    {
        public Uri? Uri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Uri = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"status":"success","data":[{"id":12}]}""")
            });
        }
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(200, 100)]
    public async Task LatestRequestsProviderLimit(int count, int expected)
    {
        var handler = new CaptureHandler();
        using var client = new PreDbClient(handler);
        Assert.Equal(12, Assert.Single(await client.GetLatestAsync(count)).Id);
        Assert.Equal($"?limit={expected}", handler.Uri!.Query);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 2)]
    public async Task SearchUsesOneBasedProviderPage(int page, int expected)
    {
        var handler = new CaptureHandler();
        using var client = new PreDbClient(handler);
        Assert.Single(await client.SearchAsync("a&b", 7, page));
        Assert.Equal($"?q=a%26b&limit=7&page={expected}", handler.Uri!.Query);
    }
}
