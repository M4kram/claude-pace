using System.Windows;
using System.Windows.Threading;

namespace ClaudePace;

/// <summary>Ties the Claude watcher, the tray icon and the card together.</summary>
internal sealed class AppController
{
    readonly Application application;
    readonly ClaudeWatcher watcher = new();
    readonly DispatcherTimer refreshTimer = new() { Interval = TimeSpan.FromMinutes(10) };
    TrayIcon? tray;
    CardWindow? card;

    public AppController(Application application) => this.application = application;

    /// <summary>The card on screen, if any.</summary>
    public CardWindow? VisibleCard => card is { IsClosing: false } c ? c : null;

    public void Start(bool showNow)
    {
        Storage.Log("started");
        var settings = CardSettings.Load();
        if (!settings.StartupConfigured)
        {
            // First run: start with Windows, like the Mac version starts at login. The tray menu turns it off.
            try { Startup.Enable(); }
            catch (Exception e) { Storage.Log($"couldn't add to startup: {e.Message}"); }
            CardSettings.Update(s => s.StartupConfigured = true);
        }
        else if (Startup.IsEnabled)
        {
            // The exe may have moved (say from Downloads into its install folder): point startup at this copy.
            try { Startup.Enable(); }
            catch (Exception e) { Storage.Log($"couldn't update startup: {e.Message}"); }
        }

        tray = new TrayIcon(this);
        watcher.Launched += OnClaudeLaunched;
        watcher.Start();

        UsageStore.Shared.Refresh();
        refreshTimer.Tick += (_, _) => UsageStore.Shared.Refresh();   // keeps the tray icon current
        refreshTimer.Start();

        // A locked card stays on screen, even after a restart.
        if (showNow || settings.Locked) ShowCard();
    }

    async void OnClaudeLaunched()
    {
        Storage.Log("Claude launched");
        if (VisibleCard is { } visible)
        {
            visible.Refresh();
            return;
        }
        // Wait (up to ~5 s) for Claude's window so the card lands on the same screen, just after it.
        var window = IntPtr.Zero;
        for (var i = 0; i < 10 && window == IntPtr.Zero; i++)
        {
            await Task.Delay(500);
            window = watcher.FindMainWindow();
        }
        await Task.Delay(400);
        Storage.Log(window == IntPtr.Zero ? "Claude window not found, using the screen under the mouse" : "showing card on Claude's screen");
        ShowCardOn(window);
    }

    public void ShowCard() => ShowCardOn(watcher.FindMainWindow());

    void ShowCardOn(IntPtr claudeWindow)
    {
        if (VisibleCard is { } visible)
        {
            visible.Refresh();
            return;
        }
        var window = new CardWindow(demoPercent: null, claudeWindow: claudeWindow);
        window.Closed += (_, _) => { if (card == window) card = null; };
        card = window;
        window.Present();
    }

    public void ToggleLock()
    {
        if (VisibleCard is { } visible)
        {
            visible.SetLocked(!visible.IsLocked);
        }
        else
        {
            CardSettings.Update(s => s.Locked = true);
            ShowCard();
        }
    }

    public void ResetCard()
    {
        if (VisibleCard is { } visible) visible.ResetPlacement();
        else CardSettings.Update(s => { s.Left = null; s.Top = null; s.Scale = 1; });
    }

    public void Quit()
    {
        Storage.Log("quit from the tray menu");
        refreshTimer.Stop();
        tray?.Dispose();
        card?.Close();
        application.Shutdown();
    }
}
