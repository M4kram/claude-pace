using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;

namespace ClaudePace;

public partial class CardWindow : Window
{
    const double BaseWidth = 340;

    readonly double? demoPercent;
    readonly bool keepOpen;
    readonly IntPtr claudeWindow;
    IntPtr hwnd;

    UsageSnapshot? snapshot;
    FetchError? error;
    bool loading, fresh;
    bool touched, closing, locked, altHeld, hovering, showLockHint, spinning;
    double scale = 1;

    Native.POINT? moveStartCursor;
    Native.RECT moveStartRect;
    bool moved;
    Native.POINT? resizeStartCursor;
    double resizeStartScale;

    readonly DispatcherTimer dismissTimer = new();
    readonly DispatcherTimer minuteTimer = new() { Interval = TimeSpan.FromMinutes(1) };
    readonly DispatcherTimer refreshTimer = new() { Interval = TimeSpan.FromMinutes(5) };
    readonly DispatcherTimer altTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };

    public bool IsClosing => closing;
    public bool IsLocked => locked;

    internal CardWindow(double? demoPercent = null, IntPtr claudeWindow = default, bool keepOpen = false)
    {
        InitializeComponent();
        this.demoPercent = demoPercent;
        this.claudeWindow = claudeWindow;
        this.keepOpen = keepOpen;

        Theme.Apply(Resources, Theme.AppsLight);
        SparkIcon.Data = SparkGeometry.Build(8);
        SparkIcon.Fill = Theme.Brush(Theme.ClaudeOrange);

        LockButton.Click += (_, _) => ToggleLock();
        CloseButton.Click += (_, _) => CloseByUser();
        Root.MouseEnter += (_, _) => { hovering = true; UpdateControls(); };
        Root.MouseLeave += (_, _) => { hovering = false; UpdateControls(); };
        Card.MouseLeftButtonDown += OnMoveStart;
        Card.MouseMove += OnMove;
        Card.MouseLeftButtonUp += (_, _) => EndMove();
        Card.LostMouseCapture += (_, _) => EndMove();
        Grip.MouseLeftButtonDown += OnResizeStart;
        Grip.MouseMove += OnResize;
        Grip.MouseLeftButtonUp += (_, _) => EndResize();
        Grip.LostMouseCapture += (_, _) => EndResize();

        dismissTimer.Tick += (_, _) => OnDismissTimer();
        minuteTimer.Tick += (_, _) => Render();
        refreshTimer.Tick += (_, _) => Refresh();
        altTimer.Tick += (_, _) => PollAlt();

        SourceInitialized += (_, _) =>
        {
            hwnd = new WindowInteropHelper(this).Handle;
            Native.AddExStyle(hwnd, Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE);
        };
        Closed += (_, _) => Cleanup();

        if (demoPercent is null)
        {
            UsageStore.Shared.RefreshStarted += OnRefreshStarted;
            UsageStore.Shared.Changed += OnUsageChanged;
        }
        SystemEvents.UserPreferenceChanged += OnSystemSettingsChanged;
    }

    // ------------------------------------------------------------------ showing

    public void Present()
    {
        var settings = CardSettings.Load();
        scale = Math.Clamp(settings.Scale, CardSettings.MinScale, CardSettings.MaxScale);
        ApplyScale();
        snapshot = UsageStore.Shared.Latest;
        fresh = false;
        loading = true;

        if (demoPercent is double demo)
        {
            var now = DateTimeOffset.UtcNow;
            var basis = snapshot ?? new UsageSnapshot { ResetsAt = now.AddDays(3), TimeZoneId = TimeZoneInfo.Local.Id };
            snapshot = basis with
            {
                WeeklyPercent = demo,
                ResetsAt = basis.CurrentReset(now),
                SessionPercent = basis.SessionPercent ?? 20,
                SessionResetsAt = now.AddHours(2.5),
                FetchedAt = now,
            };
            fresh = true;
            loading = false;
        }
        else
        {
            locked = settings.Locked;
            if (UsageStore.Shared.IsFresh && UsageStore.Shared.Latest is { } latest)
            {
                snapshot = latest;   // the tray just checked; no need to ask again
                fresh = true;
                loading = false;
                ScheduleDismiss(10);
            }
            else
            {
                Fetch(dismissAfterSeconds: 10);
            }
        }

        Render();
        Opacity = 0;
        Show();
        Place(settings);
        // Placing on a monitor with a different scale resizes the window; place again once it has.
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            Place(CardSettings.Load());
            AnimateIn();
        });

        minuteTimer.Start();
        if (locked) OnLockChanged(showHint: false);
        UpdateLockButton();
        // While loading, a long safety net in case the CLI hangs; the real 10 s starts once data arrives.
        ScheduleDismiss(loading ? 50 : 10);
    }

    /// <summary>Re-reads usage, e.g. when Claude is opened again while the card is up.</summary>
    public void Refresh()
    {
        if (demoPercent is not null || closing) return;
        Fetch(dismissAfterSeconds: null);
        Render();
    }

    void Fetch(double? dismissAfterSeconds)
    {
        loading = true;
        UsageStore.Shared.Refresh(_ =>
        {
            if (!closing && dismissAfterSeconds is double seconds) ScheduleDismiss(seconds);
        });
    }

    void OnRefreshStarted()
    {
        if (closing) return;
        loading = true;
        Render();
    }

    void OnUsageChanged()
    {
        if (closing || UsageStore.Shared.LastResult is not { } result) return;
        loading = false;
        if (result.Snapshot is { } s)
        {
            snapshot = s;
            fresh = true;
            error = null;
        }
        else
        {
            error = result.Error;
            fresh = false;
        }
        Render();
    }

    void Place(CardSettings settings)
    {
        if (hwnd == IntPtr.Zero) return;
        if (settings.Left is int left && settings.Top is int top && Native.IsOnAnyMonitor(left, top))
        {
            MoveTo(left, top);
            return;
        }
        // Top-right corner of the screen Claude opened on (or the one under the mouse).
        Native.GetWindowRect(hwnd, out var rect);
        var work = Native.WorkArea(claudeWindow);
        MoveTo(work.Right - (rect.Right - rect.Left), work.Top);
    }

    void MoveTo(int x, int y) =>
        Native.SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);

    void AnimateIn()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(300)));
        Slide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(24, 0, TimeSpan.FromMilliseconds(350)) { EasingFunction = ease });

        // The spark pops in with a little turn.
        var pop = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.6 };
        var grow = new DoubleAnimation(0.2, 1, TimeSpan.FromMilliseconds(600)) { EasingFunction = pop, BeginTime = TimeSpan.FromMilliseconds(120) };
        SparkPopScale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
        SparkPopScale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
        SparkPopTurn.BeginAnimation(RotateTransform.AngleProperty,
            new DoubleAnimation(-150, 0, TimeSpan.FromMilliseconds(650)) { EasingFunction = pop, BeginTime = TimeSpan.FromMilliseconds(120) });
    }

    // ------------------------------------------------------------------ drawing

    void Render()
    {
        var now = DateTimeOffset.UtcNow;
        SetSpinning(loading);

        if (snapshot is null)
        {
            UsagePanel.Visibility = Visibility.Collapsed;
            MessagePanel.Visibility = Visibility.Visible;
            DayChip.Visibility = Visibility.Hidden;
            MessageDot.Fill = loading ? (Brush)FindResource("Secondary") : Theme.Brush(Colors.Goldenrod);
            MessageText.Text = loading ? "Checking your usage…" : error?.Message ?? "Couldn't read your usage.";
            MessageHint.Text = loading ? "" : error?.Hint ?? "";
            MessageHint.Visibility = MessageHint.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        MessagePanel.Visibility = Visibility.Collapsed;
        UsagePanel.Visibility = Visibility.Visible;
        var zone = snapshot.TimeZone;
        var pace = Pace.At(snapshot.CurrentReset(now), now);
        double? used = fresh || snapshot.IsSameWeek(now) ? snapshot.WeeklyPercent : null;

        DayChip.Visibility = Visibility.Visible;
        DayText.Text = $"Day {pace.Day} of 7";
        UsedText.Text = used is double u ? Pct(u) : "–";
        UsedCaption.Text = fresh || used is null ? "used this week" : $"used · as of {Ago(snapshot.FetchedAt, now)}";
        TargetText.Text = Pct(pace.Target);

        if (used is double value)
        {
            var verdict = Verdict.For(value, pace, Zones.Format(pace.Reset, zone, "dddd"));
            var color = Theme.ColorFor(verdict.Level);
            WeekBar.Update(value, pace.Target, color);
            VerdictDot.Fill = Theme.Brush(color);
            VerdictText.Text = verdict.Text;
        }
        else
        {
            WeekBar.Update(null, pace.Target, Colors.Gray);
            VerdictDot.Fill = loading ? (Brush)FindResource("Secondary") : Theme.Brush(Colors.Goldenrod);
            VerdictText.Text = loading ? "Checking your usage…" : error?.Message ?? "Couldn't read your usage.";
        }

        if (SessionPace.From(snapshot, now) is { } session)
        {
            SessionPanel.Visibility = Visibility.Visible;
            SessionText.Text = Pct(session.Used);
            SessionResetText.Text = "· " + session.ResetText(now);
            SessionBar.Update(session.Used, session.Target, Theme.ColorFor(session.Level));
        }
        else
        {
            SessionPanel.Visibility = Visibility.Collapsed;
        }

        if (showLockHint)
        {
            FooterText.Text = "Locked. Clicks pass through. Hold Alt to move, unlock or close it.";
        }
        else
        {
            var footer = $"Resets {Zones.Format(pace.Reset, zone, "ddd h:mm tt")}";
            if (used is double v)
            {
                var left = Math.Max(0, 100 - v);
                footer += pace.DaysLeft >= 1
                    ? $"  ·  ≈{Pct(left / pace.DaysLeft)} a day left"
                    : $"  ·  {Pct(left)} left";
            }
            FooterText.Text = footer;
        }
    }

    static string Pct(double value) =>
        Math.Round(value, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture) + "%";

    static string Ago(DateTimeOffset then, DateTimeOffset now)
    {
        var span = now - then;
        if (span.TotalMinutes < 1) return "just now";
        if (span.TotalHours < 1) return $"{(int)span.TotalMinutes} min ago";
        if (span.TotalDays < 1) return $"{(int)span.TotalHours} hr ago";
        return $"{(int)span.TotalDays} days ago";
    }

    /// <summary>Spins the spark while usage is being checked, then eases it back to rest.</summary>
    void SetSpinning(bool on)
    {
        if (on == spinning) return;
        spinning = on;
        if (on)
        {
            SparkSpin.BeginAnimation(RotateTransform.AngleProperty,
                new DoubleAnimation(0, Spark.PeriodDegrees, TimeSpan.FromMilliseconds(900)) { RepeatBehavior = RepeatBehavior.Forever });
        }
        else
        {
            // The spark looks the same every 72°, so finishing the turn lands on the resting pose.
            var current = SparkSpin.Angle % Spark.PeriodDegrees;
            var settle = new DoubleAnimation(current, Spark.PeriodDegrees, TimeSpan.FromMilliseconds(350))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
            };
            settle.Completed += (_, _) =>
            {
                if (spinning) return;
                SparkSpin.BeginAnimation(RotateTransform.AngleProperty, null);
                SparkSpin.Angle = 0;
            };
            SparkSpin.BeginAnimation(RotateTransform.AngleProperty, settle);
        }
    }

    void UpdateControls()
    {
        var show = (hovering || moveStartCursor is not null || resizeStartCursor is not null) && !(locked && !altHeld);
        CloseButton.Visibility = show ? Visibility.Visible : Visibility.Hidden;
        Grip.Visibility = show ? Visibility.Visible : Visibility.Hidden;
    }

    void ApplyScale()
    {
        Zoom.ScaleX = scale;
        Zoom.ScaleY = scale;
    }

    // ------------------------------------------------------------------ move and resize

    void OnMoveStart(object sender, MouseButtonEventArgs e)
    {
        Native.GetCursorPos(out var cursor);
        Native.GetWindowRect(hwnd, out moveStartRect);
        moveStartCursor = cursor;
        moved = false;
        Card.CaptureMouse();
        e.Handled = true;
    }

    void OnMove(object sender, MouseEventArgs e)
    {
        if (moveStartCursor is not { } start || e.LeftButton != MouseButtonState.Pressed) return;
        Native.GetCursorPos(out var cursor);
        int dx = cursor.X - start.X, dy = cursor.Y - start.Y;
        if (!moved && Math.Abs(dx) + Math.Abs(dy) < 3) return;   // a click, not a drag
        if (!moved) { moved = true; NoteTouched(); }
        MoveTo(moveStartRect.Left + dx, moveStartRect.Top + dy);
    }

    void EndMove()
    {
        if (moveStartCursor is null) return;
        moveStartCursor = null;
        if (Card.IsMouseCaptured) Card.ReleaseMouseCapture();
        if (moved) SavePosition();
        UpdateClickThrough();
        UpdateControls();
    }

    void OnResizeStart(object sender, MouseButtonEventArgs e)
    {
        Native.GetCursorPos(out var cursor);
        resizeStartCursor = cursor;
        resizeStartScale = scale;
        Grip.CaptureMouse();
        NoteTouched();
        e.Handled = true;
    }

    void OnResize(object sender, MouseEventArgs e)
    {
        if (resizeStartCursor is not { } start || e.LeftButton != MouseButtonState.Pressed) return;
        Native.GetCursorPos(out var cursor);
        var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        // Dragging right or down grows the card; the top-left corner stays put.
        var delta = ((cursor.X - start.X) + (cursor.Y - start.Y)) / 2.0 / dpi;
        scale = Math.Clamp((BaseWidth * resizeStartScale + delta) / BaseWidth, CardSettings.MinScale, CardSettings.MaxScale);
        ApplyScale();
    }

    void EndResize()
    {
        if (resizeStartCursor is null) return;
        resizeStartCursor = null;
        if (Grip.IsMouseCaptured) Grip.ReleaseMouseCapture();
        CardSettings.Update(s => s.Scale = scale);
        SavePosition();
        UpdateClickThrough();
        UpdateControls();
    }

    void SavePosition()
    {
        Native.GetWindowRect(hwnd, out var rect);
        CardSettings.Update(s => { s.Left = rect.Left; s.Top = rect.Top; });
    }

    public void ResetPlacement()
    {
        CardSettings.Update(s => { s.Left = null; s.Top = null; s.Scale = 1; });
        scale = 1;
        ApplyScale();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => Place(CardSettings.Load()));
    }

    // ------------------------------------------------------------------ lock (click-through)

    public void SetLocked(bool value)
    {
        if (locked != value) ToggleLock();
    }

    void ToggleLock()
    {
        locked = !locked;
        altHeld = locked && Native.AltDown();
        CardSettings.Update(s => s.Locked = locked);
        NoteTouched();
        OnLockChanged(showHint: locked);
    }

    void OnLockChanged(bool showHint)
    {
        if (locked)
        {
            hovering = false;
            altTimer.Start();
            refreshTimer.Start();
            if (showHint)
            {
                showLockHint = true;
                var hide = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
                hide.Tick += (_, _) => { hide.Stop(); showLockHint = false; Render(); };
                hide.Start();
            }
        }
        else
        {
            altTimer.Stop();
            altHeld = false;
            showLockHint = false;
        }
        AltRing.Visibility = locked && altHeld ? Visibility.Visible : Visibility.Collapsed;
        UpdateLockButton();
        UpdateClickThrough();
        UpdateControls();
        Render();
    }

    void UpdateLockButton()
    {
        LockButton.Content = locked ? "" : "";
        LockButton.Foreground = locked ? Theme.Brush(Theme.ClaudeOrange) : (Brush)FindResource("Secondary");
        LockButton.ToolTip = locked ? "Unlock the card" : "Lock: keep the card on screen and let clicks pass through";
    }

    /// <summary>While locked, holding Alt makes the card clickable. Reading the key state needs no permissions.</summary>
    void PollAlt()
    {
        var down = Native.AltDown();
        if (!down && (moveStartCursor is not null || resizeStartCursor is not null)) return;   // don't drop a drag
        if (down == altHeld) return;
        altHeld = down;
        if (!down) hovering = false;
        AltRing.Visibility = down ? Visibility.Visible : Visibility.Collapsed;
        UpdateClickThrough();
        UpdateControls();
    }

    void UpdateClickThrough()
    {
        if (hwnd == IntPtr.Zero) return;
        if (locked && !altHeld) Native.AddExStyle(hwnd, Native.WS_EX_TRANSPARENT);
        else Native.RemoveExStyle(hwnd, Native.WS_EX_TRANSPARENT);
    }

    // ------------------------------------------------------------------ staying open and closing

    void NoteTouched()
    {
        touched = true;
        dismissTimer.Stop();
        if (demoPercent is null) refreshTimer.Start();
    }

    void ScheduleDismiss(double seconds)
    {
        if (touched || locked || keepOpen) return;
        dismissTimer.Stop();
        dismissTimer.Interval = TimeSpan.FromSeconds(seconds);
        dismissTimer.Start();
    }

    void OnDismissTimer()
    {
        dismissTimer.Stop();
        if (touched || locked || keepOpen) return;
        if (hovering) ScheduleDismiss(2);
        else Dismiss();
    }

    /// <summary>The ✕ button: closing a locked card also unlocks it, so it won't come back by itself.</summary>
    void CloseByUser()
    {
        if (locked) CardSettings.Update(s => s.Locked = false);
        Dismiss();
    }

    public void Dismiss()
    {
        if (closing) return;
        closing = true;
        StopTimers();
        if (hwnd != IntPtr.Zero) Native.AddExStyle(hwnd, Native.WS_EX_TRANSPARENT);
        var fade = new DoubleAnimation(Opacity, 0, TimeSpan.FromMilliseconds(250));
        fade.Completed += (_, _) => Close();
        Slide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, 24, TimeSpan.FromMilliseconds(250)));
        BeginAnimation(OpacityProperty, fade);
    }

    void StopTimers()
    {
        dismissTimer.Stop();
        minuteTimer.Stop();
        refreshTimer.Stop();
        altTimer.Stop();
    }

    void OnSystemSettingsChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        // Arrives on another thread; light/dark mode may have changed.
        Dispatcher.BeginInvoke(() =>
        {
            if (closing) return;
            Theme.Apply(Resources, Theme.AppsLight);
            UpdateLockButton();
            Render();
        });
    }

    void Cleanup()
    {
        closing = true;
        StopTimers();
        UsageStore.Shared.RefreshStarted -= OnRefreshStarted;
        UsageStore.Shared.Changed -= OnUsageChanged;
        SystemEvents.UserPreferenceChanged -= OnSystemSettingsChanged;
    }
}
