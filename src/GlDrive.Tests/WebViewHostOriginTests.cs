using GlDrive.UI;
using Xunit;

namespace GlDrive.Tests;

public sealed class WebViewHostOriginTests
{
    [Theory]
    [InlineData("https://host.example.test/", true)]
    [InlineData("https://host.example.test/watch?v=1#t", true)]
    [InlineData("https://HOST.example.test:443/a", true)]
    [InlineData("https://user@host.example.test/a", true)]
    [InlineData("https://host.example.test.evil.test/", false)]
    [InlineData("https://host.example.test@evil.test/", false)]
    [InlineData("https://host.example.test:8443/", false)]
    [InlineData("http://host.example.test/", false)]
    [InlineData("https://sub.host.example.test/", false)]
    [InlineData("about:blank", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("data:text/html,x", false)]
    [InlineData("/relative", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Navigation_is_allowed_only_to_the_same_scheme_host_and_port(string? candidate, bool allowed) =>
        Assert.Equal(allowed, WebViewHost.IsSameOrigin(new Uri("https://host.example.test/start"), candidate));

    [Fact]
    public void A_non_default_port_is_part_of_the_origin()
    {
        var allowed = new Uri("http://127.0.0.1:8096/web");
        Assert.True(WebViewHost.IsSameOrigin(allowed, "http://127.0.0.1:8096/item"));
        Assert.False(WebViewHost.IsSameOrigin(allowed, "http://127.0.0.1:80960/item"));
        Assert.False(WebViewHost.IsSameOrigin(allowed, "http://127.0.0.1/item"));
    }
}
