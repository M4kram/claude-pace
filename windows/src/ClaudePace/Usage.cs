using System.IO;
using System.Diagnostics;
using System.Text;
using System.Windows.Threading;

namespace ClaudePace;

/// <summary>Runs `claude -p /usage`. It is answered locally by the CLI: no model call, no usage spent.</summary>
internal static class UsageFetcher
{
    /// <summary>The CLI process we started, so the Claude watcher doesn't mistake it for the app.</summary>
    public static volatile int RunningPid;

    public static string? FindClaude()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var candidates = new List<string> { Path.Combine(home, ".local", "bin", "claude.exe") };
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "")
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var clean = dir.Trim('"');
            // Never run the desktop app by mistake.
            if (clean.Contains("AnthropicClaude", StringComparison.OrdinalIgnoreCase) ||
                clean.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase)) continue;
            candidates.Add(Path.Combine(clean, "claude.exe"));
            candidates.Add(Path.Combine(clean, "claude.cmd"));   // npm install
        }
        return candidates.FirstOrDefault(File.Exists);
    }

    public static FetchResult Fetch()
    {
        var exe = FindClaude();
        if (exe is null) return FetchResult.Fail(FetchErrorKind.ClaudeNotFound, "Couldn't find the claude command.");

        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
            WorkingDirectory = Storage.Dir,
        };
        if (exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
        {
            psi.FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
            psi.ArgumentList.Add("/d");
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(exe);
        }
        else
        {
            psi.FileName = exe;
        }
        foreach (var arg in new[] { "-p", "/usage", "--no-session-persistence", "--output-format", "json" })
            psi.ArgumentList.Add(arg);
        // Don't look like we're running inside another Claude Code session.
        foreach (var key in psi.Environment.Keys
                     .Where(k => k.StartsWith("CLAUDE_CODE", StringComparison.OrdinalIgnoreCase) ||
                                 k.Equals("CLAUDECODE", StringComparison.OrdinalIgnoreCase)).ToList())
            psi.Environment.Remove(key);

        try
        {
            using var process = Process.Start(psi)!;
            RunningPid = process.Id;
            process.StandardInput.Close();
            var stdout = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(45_000))
            {
                try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
                return FetchResult.Fail(FetchErrorKind.TimedOut, "Claude Code took too long to answer.");
            }
            process.WaitForExit();
            var now = DateTimeOffset.UtcNow;
            return UsageParser.Interpret(stdout.Result, now, Storage.LoadSnapshot()?.CurrentReset(now));
        }
        catch (Exception e)
        {
            return FetchResult.Fail(FetchErrorKind.Unreadable, $"Couldn't start claude: {e.Message}");
        }
        finally
        {
            RunningPid = 0;
        }
    }
}

/// <summary>The one place that fetches usage, so the card and the tray never ask twice at once.</summary>
internal sealed class UsageStore
{
    public static UsageStore Shared { get; } = new();

    public UsageSnapshot? Latest { get; private set; } = Storage.LoadSnapshot();
    public FetchResult? LastResult { get; private set; }
    public bool IsRefreshing { get; private set; }
    public FetchError? LastError => LastResult?.Error;

    /// <summary>True if the data is less than a minute old.</summary>
    public bool IsFresh => Latest is { } s && DateTimeOffset.UtcNow - s.FetchedAt < TimeSpan.FromMinutes(1);

    public event Action? RefreshStarted;
    public event Action? Changed;

    readonly List<Action<FetchResult>> waiting = [];

    /// <summary>Call on the UI thread; events and callbacks come back on it.</summary>
    public async void Refresh(Action<FetchResult>? done = null)
    {
        if (done is not null) waiting.Add(done);
        if (IsRefreshing) return;
        IsRefreshing = true;
        RefreshStarted?.Invoke();

        FetchResult result;
        try { result = await Task.Run(UsageFetcher.Fetch); }
        catch (Exception e) { result = FetchResult.Fail(FetchErrorKind.Unreadable, e.Message); }

        IsRefreshing = false;
        LastResult = result;
        if (result.Snapshot is { } snapshot)
        {
            Latest = snapshot;
            Storage.Save(snapshot);
        }
        else
        {
            Storage.Log($"usage fetch failed: {result.Error?.Message}");
        }
        Changed?.Invoke();
        var callbacks = waiting.ToList();
        waiting.Clear();
        foreach (var callback in callbacks) callback(result);
    }
}

/// <summary>Notices when the Claude desktop app starts (polling every 2 s: no admin rights needed).</summary>
internal sealed class ClaudeWatcher
{
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(2) };
    readonly string processName = Environment.GetEnvironmentVariable("CLAUDE_PACE_WATCH") ?? "claude";
    bool wasRunning;

    public event Action? Launched;

    public void Start()
    {
        wasRunning = IsRunning();
        timer.Tick += (_, _) =>
        {
            var running = IsRunning();
            if (running && !wasRunning) Launched?.Invoke();
            wasRunning = running;
        };
        timer.Start();
        Storage.Log($"watching for {processName}.exe (running now: {wasRunning})");
    }

    public bool IsRunning() => Scan(_ => true);

    /// <summary>The Claude app's main window, if it has one on screen yet.</summary>
    public IntPtr FindMainWindow()
    {
        var found = IntPtr.Zero;
        Scan(p =>
        {
            var handle = p.MainWindowHandle;
            if (handle == IntPtr.Zero || !Native.IsWindowVisible(handle)) return false;
            found = handle;
            return true;
        });
        return found;
    }

    bool Scan(Func<Process, bool> match)
    {
        var processes = Process.GetProcessesByName(processName);
        try
        {
            foreach (var p in processes)
            {
                if (p.Id == UsageFetcher.RunningPid || !IsDesktopApp(p)) continue;
                if (match(p)) return true;
            }
            return false;
        }
        finally
        {
            foreach (var p in processes) p.Dispose();
        }
    }

    /// <summary>The CLI is also called claude.exe; tell the desktop app apart by where it lives.</summary>
    static bool IsDesktopApp(Process p)
    {
        string? path = null;
        try { path = p.MainModule?.FileName; } catch { /* no access: fall back to the window check */ }
        if (path is not null)
        {
            string[] cli = [@"\.local\bin\", @"\npm\", @"\node_modules\", @"\.vscode", @"\.cursor"];
            if (cli.Any(part => path.Contains(part, StringComparison.OrdinalIgnoreCase))) return false;
            if (path.Contains("AnthropicClaude", StringComparison.OrdinalIgnoreCase) ||
                path.Contains(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase)) return true;
        }
        try { return p.MainWindowHandle != IntPtr.Zero; } catch { return false; }
    }
}
