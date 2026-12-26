using System.Net;
using Mailkeep.Infrastructure;
using Mailkeep.WinForms;

namespace Mailkeep.Tests;

public sealed class EditorBoundaryTests
{
    [Fact]
    public void DraftLoadStripsActiveMarkupAndPreservesFormatting()
    {
        var page = EditorHtml.Document("<html><head><base href='discard'><script>discard</script></head><body><b onclick='discard'>Keep</b></body></html>");
        Assert.DoesNotContain("discard", page);
        Assert.Contains("<b>Keep</b>", page);
    }

    [Fact]
    public void EditorRestrictsImageFetchesAndRetainsSourcesForSending()
    {
        const string pictures = "<img src='https://example.invalid/mail.png'><img src='data:image/png;base64,AA=='>";
        var page = EditorHtml.Document(pictures);
        Assert.Contains("http-equiv=\"Content-Security-Policy\"", page);
        Assert.Contains("; img-src data:;", page);
        Assert.Contains(pictures, page);
        Assert.Equal(pictures, EditorHtml.Fragment(pictures));
    }

    [Theory]
    [InlineData("::ffff:127.0.0.1", false)]
    [InlineData("169.254.10.1", false)]
    [InlineData("172.31.1.2", false)]
    [InlineData("fc00::1", false)]
    [InlineData("2002::1", false)]
    [InlineData("8.8.8.8", true)]
    [InlineData("2606:4700:4700::1111", true)]
    public void ImageConnectionsUsePublicAddresses(string address, bool allowed)
        => Assert.Equal(allowed, RemoteImageConnection.IsPublic(IPAddress.Parse(address)));

    // Both edges of the RFC 1918 192/168 block, and the public addresses either side of it.
    [Theory]
    [InlineData(167, 255, 255, true)]
    [InlineData(168, 0, 0, false)]
    [InlineData(168, 1, 1, false)]
    [InlineData(168, 255, 255, false)]
    [InlineData(169, 0, 0, true)]
    public void ImageConnectionsRefuseTheWholePrivate192Block(byte second, byte third, byte fourth, bool allowed)
    {
        var address = new IPAddress(new byte[] { 192, second, third, fourth });
        Assert.Equal(allowed, RemoteImageConnection.IsPublic(address));
        Assert.Equal(allowed, RemoteImageConnection.IsPublic(address.MapToIPv6()));
    }
}
