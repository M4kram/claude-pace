using System.Windows.Threading;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace ClaudePace;

/// <summary>
/// The spark in the taskbar's notification area. It turns orange or red when you're over pace,
/// spins while usage is being checked, and can show the weekly or 5-hour % instead of the spark.
/// Left-click shows the card; right-click opens the menu.
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    readonly AppController app;
    readonly Forms.NotifyIcon notify = new();
    readonly Forms.ContextMenuStrip menu = new();
    readonly Forms.ToolStripMenuItem weeklyLine = InfoLine();
    readonly Forms.ToolStripMenuItem verdictLine = InfoLine();
    readonly Forms.ToolStripMenuItem sessionLine = InfoLine();
    readonly Forms.ToolStripMenuItem updatedLine = InfoLine();
    readonly Forms.ToolStripMenuItem lockItem;
    readonly Forms.ToolStripMenuItem startupItem;
    readonly Dictionary<string, Forms.ToolStripMenuItem> displayItems = [];
    readonly DispatcherTimer spinTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    readonly DispatcherTimer minuteTimer = new() { Interval = TimeSpan.FromMinutes(1) };
    double angle;
    IntPtr iconHandle;

    public TrayIcon(AppController app)
    {
        this.app = app;

        var showIn = new Forms.ToolStripMenuItem("Show in Tray");
        foreach (var (key, title) in new[] { ("spark", "Spark Icon"), ("weekly", "Weekly %"), ("session", "5-Hour %") })
        {
            var item = Item(title, () => { CardSettings.Update(s => s.Tray = key); UpdateIcon(); });
            displayItems[key] = item;
            showIn.DropDownItems.Add(item);
        }

        menu.Items.AddRange(new Forms.ToolStripItem[]
        {
            weeklyLine, verdictLine, sessionLine, updatedLine,
            new Forms.ToolStripSeparator(),
            Item("Show Card", app.ShowCard),
            lockItem = Item("Lock Card on Screen", app.ToggleLock),
            Item("Reset Card Position and Size", app.ResetCard),
            Item("Refresh Now", () => UsageStore.Shared.Refresh()),
            new Forms.ToolStripSeparator(),
            showIn,
            startupItem = Item("Start with Windows", ToggleStartup),
            new Forms.ToolStripSeparator(),
            Item("Quit Claude Pace", app.Quit),
        });
        menu.Opening += (_, _) =>
        {
            UpdateMenu();
            if (!UsageStore.Shared.IsFresh) UsageStore.Shared.Refresh();
        };

        notify.ContextMenuStrip = menu;
        notify.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) app.ShowCard(); };

        UsageStore.Shared.RefreshStarted += OnRefreshStarted;
        UsageStore.Shared.Changed += OnUsageChanged;
        spinTimer.Tick += (_, _) => SpinStep();
        minuteTimer.Tick += (_, _) => UpdateIcon();
        minuteTimer.Start();

        UpdateIcon();
        UpdateMenu();
        notify.Visible = true;
    }

    static Forms.ToolStripMenuItem InfoLine() => new() { Enabled = false };

    static Forms.ToolStripMenuItem Item(string text, Action action)
    {
        var item = new Forms.ToolStripMenuItem(text);
        item.Click += (_, _) => action();
        return item;
    }

    // ------------------------------------------------------------------ icon

    void UpdateIcon()
    {
        if (spinTimer.IsEnabled) return;   // the spin finishes on the resting pose by itself
        var now = DateTimeOffset.UtcNow;
        var snap = UsageStore.Shared.Latest;
        double? weekly = snap is not null && snap.IsSameWeek(now) ? snap.WeeklyPercent : null;
        var session = snap is null ? null : SessionPace.From(snap, now);

        var text = CardSettings.Load().Tray switch
        {
            "weekly" => weekly is double w ? Number(w) : null,
            "session" => session is not null ? Number(session.Used) : null,
            _ => null,
        };
        Draw(0, text);

        var tip = $"Claude: {(weekly is double ww ? Number(ww) + "%" : "–")} this week";
        if (snap is not null && weekly is not null)
            tip += $" (target {Number(Pace.At(snap.CurrentReset(now), now).Target)}%)";
        if (session is not null) tip += $" · 5-hour {Number(session.Used)}%";
        notify.Text = tip.Length > 127 ? tip[..127] : tip;
    }

    static string Number(double value) => Math.Round(value, MidpointRounding.AwayFromZero).ToString("0");

    /// <summary>None while you're fine; orange or red when you're burning too fast.</summary>
    static Drawing.Color? Tint()
    {
        var now = DateTimeOffset.UtcNow;
        if (UsageStore.Shared.Latest is not { } snap) return null;
        Drawing.Color? tint = null;
        if (snap.IsSameWeek(now))
        {
            var level = Verdict.For(snap.WeeklyPercent, Pace.At(snap.CurrentReset(now), now), "").Level;
            tint = level switch
            {
                VerdictLevel.Over => Drawing.Color.FromArgb(0xF7, 0x63, 0x0C),
                VerdictLevel.WayOver or VerdictLevel.AlmostOut => Drawing.Color.FromArgb(0xE5, 0x48, 0x4D),
                _ => null,
            };
        }
        if (SessionPace.From(snap, now) is { Used: >= 90 }) tint = Drawing.Color.FromArgb(0xE5, 0x48, 0x4D);
        return tint;
    }

    void Draw(double rotation, string? text)
    {
        var color = Tint() ?? (Theme.TaskbarLight ? Drawing.Color.FromArgb(0x1C, 0x1C, 0x1C) : Drawing.Color.White);
        var size = Forms.SystemInformation.SmallIconSize.Width;   // follows the display scale
        using var bitmap = new Drawing.Bitmap(size, size, Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Drawing.Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Drawing.Color.Transparent);
            if (text is null) DrawSpark(g, size, rotation, color);
            else DrawNumber(g, size, text, color);
        }
        var handle = bitmap.GetHicon();
        notify.Icon = Drawing.Icon.FromHandle(handle);
        if (iconHandle != IntPtr.Zero) Native.DestroyIcon(iconHandle);
        iconHandle = handle;
    }

    static void DrawSpark(Drawing.Graphics g, int size, double rotation, Drawing.Color color)
    {
        var centre = size / 2.0;
        var radius = size / 2.0 - 0.75;
        foreach (var ray in Spark.Rays(radius, rotation))
        {
            var width = (float)(ray.Width * 1.35);   // a bit bolder so it reads at 16 px
            using var pen = new Drawing.Pen(color, width)
            {
                StartCap = Drawing.Drawing2D.LineCap.Round,
                EndCap = Drawing.Drawing2D.LineCap.Round,
            };
            double dx = Math.Sin(ray.Angle), dy = -Math.Cos(ray.Angle);
            double from = 0, to = ray.End - width / 2;
            g.DrawLine(pen, (float)(centre + dx * from), (float)(centre + dy * from),
                            (float)(centre + dx * to), (float)(centre + dy * to));
        }
    }

    static void DrawNumber(Drawing.Graphics g, int size, string text, Drawing.Color color)
    {
        g.TextRenderingHint = Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        using var format = new Drawing.StringFormat(Drawing.StringFormat.GenericTypographic)
        {
            Alignment = Drawing.StringAlignment.Center,
            LineAlignment = Drawing.StringAlignment.Center,
        };
        var fontSize = size * 0.8f;
        Drawing.Font font;
        while (true)
        {
            font = new Drawing.Font("Segoe UI", fontSize, Drawing.FontStyle.Bold, Drawing.GraphicsUnit.Pixel);
            if (g.MeasureString(text, font, size * 4, format).Width <= size + 1 || fontSize <= 6) break;
            font.Dispose();
            fontSize -= 0.5f;
        }
        using (font)
        using (var brush = new Drawing.SolidBrush(color))
        {
            g.DrawString(text, font, brush, new Drawing.RectangleF(-2, 0, size + 4, size), format);
        }
    }

    // ------------------------------------------------------------------ spinning while usage is checked

    void OnRefreshStarted()
    {
        UpdateMenu();
        if (!spinTimer.IsEnabled) spinTimer.Start();
    }

    void SpinStep()
    {
        angle += 5;
        if (angle >= Spark.PeriodDegrees)
        {
            angle -= Spark.PeriodDegrees;
            if (!UsageStore.Shared.IsRefreshing)
            {
                // Stop on the resting pose (the spark looks the same every 72°).
                angle = 0;
                spinTimer.Stop();
                UpdateIcon();
                return;
            }
        }
        Draw(angle, null);
    }

    void OnUsageChanged()
    {
        UpdateIcon();
        UpdateMenu();
    }

    // ------------------------------------------------------------------ menu

    void UpdateMenu()
    {
        var now = DateTimeOffset.UtcNow;
        var store = UsageStore.Shared;
        if (store.Latest is { } snap)
        {
            var pace = Pace.At(snap.CurrentReset(now), now);
            double? weekly = snap.IsSameWeek(now) ? snap.WeeklyPercent : null;
            weeklyLine.Text = weekly is double w
                ? $"Weekly  {Number(w)}%   ·   target {Number(pace.Target)}%   ·   day {pace.Day} of 7"
                : $"Weekly  –   ·   target {Number(pace.Target)}%   ·   day {pace.Day} of 7";
            verdictLine.Text = weekly is double v
                ? Verdict.For(v, pace, Zones.Format(pace.Reset, snap.TimeZone, "dddd")).Text
                : "A new week has started.";
            verdictLine.Visible = true;
            if (SessionPace.From(snap, now) is { } session)
            {
                sessionLine.Text = $"5-hour  {Number(session.Used)}%   ·   {session.ResetText(now)}";
                sessionLine.Visible = true;
            }
            else
            {
                sessionLine.Visible = false;
            }
            var week = $"Week resets {Zones.Format(pace.Reset, snap.TimeZone, "ddd h:mm tt")}";
            updatedLine.Text = store.IsRefreshing ? $"{week}   ·   updating…"
                : store.LastError is not null ? $"{week}   ·   couldn't refresh"
                : $"{week}   ·   updated {Ago(snap.FetchedAt, now)}";
        }
        else
        {
            weeklyLine.Text = store.IsRefreshing ? "Checking your usage…" : store.LastError?.Message ?? "No usage data yet.";
            verdictLine.Visible = false;
            sessionLine.Visible = false;
            updatedLine.Text = store.LastError?.Hint ?? "";
        }

        lockItem.Text = app.VisibleCard?.IsLocked == true ? "Unlock Card" : "Lock Card on Screen";
        startupItem.Checked = Startup.IsEnabled;
        var display = CardSettings.Load().Tray;
        foreach (var (key, item) in displayItems) item.Checked = key == display;
    }

    static string Ago(DateTimeOffset then, DateTimeOffset now)
    {
        var span = now - then;
        if (span.TotalMinutes < 1) return "just now";
        if (span.TotalHours < 1) return $"{(int)span.TotalMinutes} min ago";
        return $"{(int)span.TotalHours} hr ago";
    }

    void ToggleStartup()
    {
        try
        {
            if (Startup.IsEnabled) Startup.Disable();
            else Startup.Enable();
        }
        catch (Exception e)
        {
            Storage.Log($"couldn't change Start with Windows: {e.Message}");
        }
    }

    public void Dispose()
    {
        spinTimer.Stop();
        minuteTimer.Stop();
        UsageStore.Shared.RefreshStarted -= OnRefreshStarted;
        UsageStore.Shared.Changed -= OnUsageChanged;
        notify.Visible = false;
        notify.Dispose();
        menu.Dispose();
        if (iconHandle != IntPtr.Zero) Native.DestroyIcon(iconHandle);
    }
}
