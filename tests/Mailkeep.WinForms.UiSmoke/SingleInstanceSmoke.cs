using System.Diagnostics;
using System.Runtime.InteropServices;

internal static class SingleInstanceSmoke
{
    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? className, string title);
    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out int pid);

    public static void Run(string app, string root)
    {
        var launches = new List<Process>();
        Process Launch(string store, params string[] args)
        {
            var start = new ProcessStartInfo(app) { UseShellExecute = false, ArgumentList = { "--root", store } };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            var process = Process.Start(start)!;
            launches.Add(process);
            return process;
        }
        static void Wait(Func<bool> condition, string description)
        {
            if (!SpinWait.SpinUntil(condition, TimeSpan.FromSeconds(30))) throw new TimeoutException(description);
        }
        static void ExpectHandoff(Process process)
        {
            if (!process.WaitForExit(20_000) || process.ExitCode != 0)
                throw new InvalidOperationException($"Second launch {process.Id} failed to hand off");
        }
        static IntPtr MainWindow(Process process)
        {
            process.Refresh();
            return process.MainWindowHandle;
        }

        try
        {
            var burst = new[] { Launch(root), Launch(root + Path.DirectorySeparatorChar), Launch(root), Launch(root) };
            Wait(() => burst.Count(p => !p.HasExited) == 1, "cold launches did not converge");
            var owner = burst.Single(p => !p.HasExited);
            foreach (var child in burst.Where(p => p != owner)) ExpectHandoff(child);
            Wait(() => MainWindow(owner) != IntPtr.Zero, "mailbox window missing");
            var hwnd = MainWindow(owner);
            ShowWindow(hwnd, 6); // Minimize the disposable window.
            ExpectHandoff(Launch(root, "--no-activate"));
            if (!IsIconic(hwnd)) throw new InvalidOperationException("Background relaunch restored the window");
            ExpectHandoff(Launch(root));
            Wait(() => !IsIconic(hwnd), "interactive relaunch did not restore the window");
            ExpectHandoff(Launch(root, "mailto:test@example.invalid?subject=Singleton%20fixture"));
            Wait(() => GetWindowThreadProcessId(FindWindow(null, "New Message"), out var pid) != 0
                && pid == owner.Id, "mail link did not reach original owner");

            var other = Launch(Path.Combine(root, "other-profile"), "--no-activate");
            Wait(() => MainWindow(other) != IntPtr.Zero, "independent mailbox did not open");
            owner.Kill(true);
            owner.WaitForExit();
            var replacement = Launch(root);
            Wait(() => MainWindow(replacement) != IntPtr.Zero, "mailbox did not reopen after owner exit");
            ExpectHandoff(Launch(root, "--no-activate"));
            Console.WriteLine("PASS concurrent launches, background and minimized relaunch, mailto forwarding, separate profile, and crash recovery");
        }
        finally
        {
            foreach (var process in launches)
            {
                if (!process.HasExited) { process.Kill(true); process.WaitForExit(); }
                process.Dispose();
            }
        }
    }
}
