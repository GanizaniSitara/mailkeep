using System.Net;
using System.Net.Sockets;
using System.Text;
using Mailkeep.Core;
using Mailkeep.Infrastructure;
using MailKit.Net.Smtp;
using MimeKit;

namespace Mailkeep.Tests;

/// <summary>Drives the real SMTP transport against a scripted loopback server, so the point where a
/// failure becomes an uncertain delivery is tested rather than assumed. Loopback only; no real mail.</summary>
public sealed class SmtpTransportFailureTests
{
    private static SendingIdentity Identity(int port) => new(
        "fixture", null, "Fixture", "fixture@example.com", null, true, "custom",
        new("127.0.0.1", port, MailSecurityModes.None), null, null, "synthetic", SendingIdentityStates.Ready);

    private static MimeMessage Message()
    {
        var message = new MimeMessage { Subject = "fixture", Body = new TextPart("plain") { Text = "fixture" } };
        message.From.Add(new MailboxAddress("Fixture", "fixture@example.com"));
        message.To.Add(new MailboxAddress("Target", "target@example.com"));
        return message;
    }

    [Fact]
    public async Task DropAfterAuthenticationIsReportedAsUncertainSend()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var port = ((IPEndPoint)server.LocalEndpoint).Port;
        var serving = Task.Run(async () =>
        {
            using var client = await server.AcceptTcpClientAsync();
            var stream = client.GetStream();
            await WriteAsync(stream, "220 fixture ESMTP\r\n");
            await ReadLineAsync(stream); // EHLO
            await WriteAsync(stream, "250-fixture\r\n250-AUTH PLAIN\r\n250 OK\r\n");
            await ReadLineAsync(stream); // AUTH PLAIN ...
            await WriteAsync(stream, "235 Accepted\r\n");
            // The socket closes here, inside the client's SendAsync, before MAIL FROM is answered.
        });
        try
        {
            var transport = new SmtpOutgoingTransport(new OAuthClient());
            using var message = Message();
            var error = await Assert.ThrowsAsync<UncertainSendException>(() => transport.SendAsync(Identity(port), message));
            Assert.Contains("transmitted", error.Message);
            await serving;
        }
        finally { server.Stop(); }
    }

    // The reply to the message data decides whether the message can be called not sent.
    [Theory]
    [InlineData("451 4.3.0 try later", false)]
    [InlineData("554 5.6.0 rejected", false)]
    [InlineData("251 forwarded elsewhere", true)]
    [InlineData("354 still waiting", true)]
    public async Task OnlyAnAmbiguousReplyToTheMessageDataIsUncertain(string reply, bool uncertain)
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var port = ((IPEndPoint)server.LocalEndpoint).Port;
        var serving = Task.Run(async () =>
        {
            using var client = await server.AcceptTcpClientAsync();
            var stream = client.GetStream();
            await WriteAsync(stream, "220 fixture ESMTP\r\n");
            await ReadLineAsync(stream); // EHLO
            await WriteAsync(stream, "250-fixture\r\n250-AUTH PLAIN\r\n250 OK\r\n");
            await ReadLineAsync(stream); // AUTH PLAIN ...
            await WriteAsync(stream, "235 Accepted\r\n");
            await ReadLineAsync(stream); // MAIL FROM
            await WriteAsync(stream, "250 OK\r\n");
            await ReadLineAsync(stream); // RCPT TO
            await WriteAsync(stream, "250 OK\r\n");
            await ReadLineAsync(stream); // DATA
            await WriteAsync(stream, "354 go ahead\r\n");
            string line;
            do line = (await ReadLineAsync(stream)).TrimEnd('\r'); while (line != ".");
            await WriteAsync(stream, reply + "\r\n");
        });
        try
        {
            var transport = new SmtpOutgoingTransport(new OAuthClient());
            using var message = Message();
            var error = await Record.ExceptionAsync(() => transport.SendAsync(Identity(port), message));
            if (uncertain) Assert.IsType<UncertainSendException>(error);
            else Assert.IsType<SmtpCommandException>(error);
            await serving;
        }
        finally { server.Stop(); }
    }

    [Fact]
    public async Task RefusedConnectionIsNotUncertainBecauseNothingWasTransmitted()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var transport = new SmtpOutgoingTransport(new OAuthClient());
        using var message = Message();
        var error = await Record.ExceptionAsync(() => transport.SendAsync(Identity(port), message));
        Assert.NotNull(error);
        Assert.IsNotType<UncertainSendException>(error);
    }

    private static async Task WriteAsync(NetworkStream stream, string text)
        => await stream.WriteAsync(Encoding.ASCII.GetBytes(text));

    private static async Task<string> ReadLineAsync(NetworkStream stream)
    {
        var buffer = new byte[1];
        var line = new List<byte>();
        while (true)
        {
            if (await stream.ReadAsync(buffer) == 0) break;
            if (buffer[0] == (byte)'\n') break;
            line.Add(buffer[0]);
        }
        return Encoding.ASCII.GetString(line.ToArray());
    }
}
