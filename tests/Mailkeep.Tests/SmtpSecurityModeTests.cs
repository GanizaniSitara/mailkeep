using System.Net;
using System.Net.Sockets;
using Mailkeep.Core;
using Mailkeep.Infrastructure;
using Microsoft.Data.Sqlite;

namespace Mailkeep.Tests;

public sealed class SmtpSecurityModeTests
{
    private static SendingIdentity Identity(string host, int port, string security) => new(
        "fixture", null, "Fixture", "fixture@example.com", null, true, "custom",
        new(host, port, security), null, null, "synthetic", SendingIdentityStates.Ready);

    [Theory]
    [InlineData("localhost")]
    [InlineData("LOCALHOST")]
    [InlineData("relay.localhost")]
    [InlineData("127.0.0.1")]
    [InlineData("127.0.0.2")]
    [InlineData("::1")]
    public void LoopbackHostsAreRecognised(string host) => Assert.True(SmtpOutgoingTransport.IsLoopback(host));

    [Theory]
    [InlineData("smtp.example.invalid")]
    [InlineData("localhost.example.invalid")]
    [InlineData("192.0.2.20")]
    [InlineData("10.0.0.5")]
    [InlineData("172.16.0.9")]
    public void RemoteHostsAreNotLoopback(string host) => Assert.False(SmtpOutgoingTransport.IsLoopback(host));

    [Fact]
    public async Task NoneSecurityIsRejectedForARemoteHostBeforeAnyConnectionIsAttempted()
    {
        var transport = new SmtpOutgoingTransport(new OAuthClient());
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => transport.VerifyAsync(Identity("smtp.example.invalid", 25, MailSecurityModes.None)));
        Assert.Contains("unencrypted", error.Message);
        Assert.Contains("loopback", error.Message);
    }

    [Fact]
    public async Task NoneSecurityOnLoopbackPassesTheGuardAndFailsOnlyAtTheConnection()
    {
        // A port that has just been closed refuses the connection at once; the point of the test is
        // that the security guard did not fire, not that the connection succeeded.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var transport = new SmtpOutgoingTransport(new OAuthClient());
        var error = await Assert.ThrowsAnyAsync<Exception>(
            () => transport.VerifyAsync(Identity("127.0.0.1", port, MailSecurityModes.None)));
        Assert.DoesNotContain("unencrypted", error.Message);
    }

    [Fact]
    public async Task IdentityTestRecordsFailedTestForNoneSecurityOnARemoteHost()
    {
        var root = Path.Combine(Path.GetTempPath(), "mailkeep-smtp-security-" + Guid.NewGuid().ToString("N"));
        try
        {
            var services = new MailkeepServices(root);
            services.Database.Initialize();
            services.Identities.Save([Identity("smtp.example.invalid", 25, MailSecurityModes.None)]);
            var test = await services.Send.TestAsync("fixture");
            Assert.False(test.Ok);
            Assert.Equal(SendingIdentityStates.FailedTest, test.Status);
            Assert.NotNull(test.Error);
            Assert.Contains("unencrypted", test.Error);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }
}
