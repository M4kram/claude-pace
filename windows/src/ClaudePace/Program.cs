// Claude Pace for Windows: a card that appears when the Claude app opens and shows whether
// your weekly and 5-hour usage is on pace, plus a tray icon you can check at any time.
//
// Usage numbers come from the official `claude` CLI (`claude -p /usage`), which handles
// sign-in itself. This app never reads your login.
//
//   ClaudePace.exe            run in the tray and watch for Claude (what "Start with Windows" runs)
//   ClaudePace.exe --show     same, and show the card now (also: running it again shows the card)
//   ClaudePace.exe --demo 70  preview the card with a pretend 70%, then quit when it closes
//   ClaudePace.exe --print    print the numbers in the terminal, no UI
//   add --keep to --demo to keep the card open until you close it

using System.Globalization;
using System.Windows;

namespace ClaudePace;

public static class Program
{
    const string InstanceName = @"Local\ClaudePace.Instance";
    const string ShowEventName = @"Local\ClaudePace.ShowCard";

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Contains("--print")) return ConsoleOutput.PrintUsage();

        AppDomain.CurrentDomain.UnhandledException += (_, e) => Storage.Log($"crash: {e.ExceptionObject}");
        // The tray uses Windows Forms; don't let it replace WPF's threading.
        System.Windows.Forms.WindowsFormsSynchronizationContext.AutoInstall = false;

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.DispatcherUnhandledException += (_, e) =>
        {
            Storage.Log($"error: {e.Exception}");
            e.Handled = true;   // keep the tray icon alive
        };
        System.Windows.Forms.Application.EnableVisualStyles();
#pragma warning disable WFO5001 // dark menus that follow the Windows setting
        System.Windows.Forms.Application.SetColorMode(System.Windows.Forms.SystemColorMode.System);
#pragma warning restore WFO5001

        var demoIndex = Array.IndexOf(args, "--demo");
        if (demoIndex >= 0)
        {
            // Preview only: one card with a made-up number, no tray, quits when the card closes.
            var percent = demoIndex + 1 < args.Length &&
                          double.TryParse(args[demoIndex + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 50;
            app.Startup += (_, _) =>
            {
                var card = new CardWindow(demoPercent: percent, keepOpen: args.Contains("--keep"));
                card.Closed += (_, _) => app.Shutdown();
                card.Present();
            };
            app.Run();
            return 0;
        }

        using var instance = new Mutex(true, InstanceName, out var isFirst);
        if (!isFirst)
        {
            // Already running: ask that copy to show its card, then leave.
            if (EventWaitHandle.TryOpenExisting(ShowEventName, out var existing))
            {
                existing.Set();
                existing.Dispose();
            }
            return 0;
        }

        using var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        var controller = new AppController(app);
        new Thread(() =>
        {
            try
            {
                while (showEvent.WaitOne()) app.Dispatcher.BeginInvoke(controller.ShowCard);
            }
            catch (ObjectDisposedException) { /* quitting */ }
        }) { IsBackground = true, Name = "show-card listener" }.Start();

        app.Startup += (_, _) => controller.Start(showNow: args.Contains("--show"));
        app.Run();
        return 0;
    }
}

/// <summary>--print: the numbers in the terminal that started the app.</summary>
internal static class ConsoleOutput
{
    public static int PrintUsage()
    {
        Native.AttachConsole(Native.ATTACH_PARENT_PROCESS);
        Console.WriteLine();
        var result = UsageFetcher.Fetch();
        if (result.Snapshot is not { } s)
        {
            Console.WriteLine($"Error: {result.Error?.Message}");
            if (result.Error?.Hint is { } hint) Console.WriteLine(hint);
            return 1;
        }
        Storage.Save(s);
        var now = DateTimeOffset.UtcNow;
        var pace = Pace.At(s.CurrentReset(now), now);
        Console.WriteLine($"Weekly used : {s.WeeklyPercent}%");
        Console.WriteLine($"Target now  : {pace.Target:0.0}%  (day {pace.Day} of 7)");
        Console.WriteLine($"Resets      : {Zones.Format(pace.Reset, s.TimeZone, "ddd MMM d, h:mm tt")} ({s.TimeZoneId})");
        Console.WriteLine($"Days left   : {pace.DaysLeft:0.00}");
        if (SessionPace.From(s, now) is { } session)
            Console.WriteLine($"5-hour used : {session.Used}%  ({session.ResetText(now)})");
        return 0;
    }
}
