using System.IO.Pipes;
using System.Diagnostics;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Mailkeep.Core;
using Mailkeep.Infrastructure;

namespace Mailkeep.WinForms;

internal sealed record LaunchRequest(string? Mailto, string? Archive, bool ShowArchive, bool Background);

/// <summary>Routes desktop launches, including mailto links, to the window for the same mailbox.</summary>
internal static class MailtoHandoff
{
    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);
    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out int processId);

    public static string? Find(string[] args) => args.FirstOrDefault(MailtoLink.IsMailto);

    /// <summary>One pipe per store, so a test copy run with --root never receives the live mailbox's links.</summary>
    public static string PipeName(string? root)
    {
        var store = Path.TrimEndingDirectorySeparator(new AppPaths(root).Root).ToLowerInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(store)))[..16];
        using var process = Process.GetCurrentProcess();
        using var identity = WindowsIdentity.GetCurrent();
        return $"Mailkeep.Desktop.{identity.User}.{process.SessionId}.{hash}";
    }

    /// <summary>Elect a mailbox window before opening its store. A second launch can arrive before
    /// that window is ready to listen, or while the previous owner is exiting.</summary>
    public static bool TakeOwnershipOrForward(Mutex owner, string name, LaunchRequest launch)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            try { if (owner.WaitOne(0)) return true; }
            catch (AbandonedMutexException) { return true; }
            if (launch.Background && launch.Mailto is null && launch.Archive is null && !launch.ShowArchive) return false;
            using var pipe = new NamedPipeClientStream(".", name, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            try { pipe.Connect(250); }
            catch (TimeoutException) when (elapsed.Elapsed < TimeSpan.FromSeconds(15)) { continue; }
            if (!launch.Background && GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var pid))
                AllowSetForegroundWindow(pid);
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false));
            writer.Write(JsonSerializer.Serialize(launch));
            return false;
        }
    }
}

internal sealed partial class MainForm
{
    private readonly CancellationTokenSource _mailtoListening = new();

    /// <summary>Takes requests from later launches until this window closes.</summary>
    internal void ListenForLaunches(string name)
    {
        FormClosed += (_, _) => _mailtoListening.Cancel();
        _ = Task.Run(async () =>
        {
            while (!_mailtoListening.IsCancellationRequested)
            {
                try
                {
                    await using var pipe = new NamedPipeServerStream(name, PipeDirection.In, 1,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await pipe.WaitForConnectionAsync(_mailtoListening.Token);
                    using var reader = new StreamReader(pipe, Encoding.UTF8);
                    var request = JsonSerializer.Deserialize<LaunchRequest>(await reader.ReadToEndAsync(_mailtoListening.Token));
                    if (request is not null)
                        BeginInvoke(new Action(() => HandleLaunch(request, first: false)));
                }
                catch (OperationCanceledException) { return; }
                catch (InvalidOperationException) when (_mailtoListening.IsCancellationRequested) { return; }
                catch (JsonException) { } // An incomplete request must not stop the listener.
                catch (IOException) { await Task.Delay(250); }   // a broken handover; keep listening
            }
        });
    }

    internal void HandleLaunch(LaunchRequest launch, bool first)
    {
        if (!first && !launch.Background)
        {
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            var window = Application.OpenForms.Cast<Form>().LastOrDefault(form => form.Visible && form.Modal) ?? this;
            window.Activate();
        }
        if (launch.Mailto is { } link && MailtoLink.IsMailto(link)) ComposeMailtoWhenReady(link);
        if (launch.Archive is not null || launch.ShowArchive) AttachArchiveWhenReady(launch.Archive, launch.ShowArchive);
    }

    /// <summary>Opens a compose for the link once the mailbox has loaded: a link that starts Mailkeep arrives
    /// before the identities a compose needs are ready.</summary>
    internal void ComposeMailtoWhenReady(string link)
    {
        if (_ready) { ComposeMailto(link); return; }
        var waited = 0;
        var timer = new System.Windows.Forms.Timer { Interval = 200 };
        timer.Tick += (_, _) =>
        {
            waited += timer.Interval;
            if (!_ready && waited < 120_000 && !IsDisposed) return;
            timer.Stop();
            timer.Dispose();
            if (_ready) ComposeMailto(link);
        };
        timer.Start();
    }

    private void ComposeMailto(string link)
    {
        MailtoLink parsed;
        try { parsed = MailtoLink.Parse(link); }
        catch (Exception error) { ShowError("Could not open the mail link", error); return; }
        _ = ComposeAsync(new ComposeSeed("New Message", To: parsed.To, Cc: parsed.Cc, Bcc: parsed.Bcc,
            Subject: parsed.Subject, Body: parsed.Body));
    }
}
