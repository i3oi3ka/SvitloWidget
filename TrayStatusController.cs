using System.Drawing;
using System.Globalization;
using System.Windows.Forms;

namespace VinnytsiaLightWidget;

internal sealed class TrayStatusController : IDisposable
{
    private readonly PowerWidgetProvider _provider;
    private readonly Action _openWidgetsBoard;
    private readonly Action _requestExit;

    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _menu;
    private readonly ToolStripMenuItem _statusItem;
    private readonly ToolStripMenuItem _refreshItem;
    private readonly ToolStripMenuItem _openWidgetsItem;
    private readonly ToolStripMenuItem _exitItem;

    private readonly object _syncLock = new();
    private string? _lastNotifiedOffKey;
    private Icon? _currentIcon;
    private bool _disposed;

    public TrayStatusController(
        PowerWidgetProvider provider,
        Action openWidgetsBoard,
        Action requestExit)
    {
        _provider = provider;
        _openWidgetsBoard = openWidgetsBoard;
        _requestExit = requestExit;

        _statusItem = new ToolStripMenuItem("Очікування даних...")
        {
            Enabled = false
        };

        _refreshItem = new ToolStripMenuItem("Оновити зараз");
        _refreshItem.Click += (_, _) => _ = _provider.RefreshAllAsync(forceFetch: true);

        _openWidgetsItem = new ToolStripMenuItem("Відкрити віджети (Win+W)");
        _openWidgetsItem.Click += (_, _) => _openWidgetsBoard();

        _exitItem = new ToolStripMenuItem("Вихід");
        _exitItem.Click += (_, _) => _requestExit();

        _menu = new ContextMenuStrip();
        _menu.Items.Add(_statusItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(_refreshItem);
        _menu.Items.Add(_openWidgetsItem);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add(_exitItem);

        _currentIcon = CreateStatusIcon(StatusVisual.Unknown);

        _notifyIcon = new NotifyIcon
        {
            Icon = _currentIcon,
            Text = "Світло Вінниця",
            Visible = true,
            ContextMenuStrip = _menu
        };

        _notifyIcon.MouseClick += OnMouseClick;
        _notifyIcon.DoubleClick += (_, _) => _openWidgetsBoard();
    }

    private void OnMouseClick(object? sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left)
        {
            _ = _provider.RefreshAllAsync(forceFetch: false);
        }
    }

    public void UpdateFromSnapshot(PowerScheduleSnapshot snapshot, DateTimeOffset now)
    {
        if (_disposed)
        {
            return;
        }

        if (_menu.IsHandleCreated && _menu.InvokeRequired)
        {
            try
            {
                _menu.BeginInvoke(() => UpdateFromSnapshot(snapshot, now));
            }
            catch
            {
                // Ignore if UI thread is shutting down
            }
            return;
        }

        lock (_syncLock)
        {
            if (_disposed)
            {
                return;
            }

            StatusVisual visual = ResolveVisual(snapshot, now);
            string stateLabel = ResolveStateLabel(visual);
            var nextOff = FindNextOffTransition(snapshot, now);

            string detailLine;
            if (nextOff.HasValue)
            {
                int minsLeft = (int)Math.Ceiling((nextOff.Value.TransitionTime - now.DateTime).TotalMinutes);
                string timeStr = nextOff.Value.TransitionTime.ToString("HH:mm", CultureInfo.InvariantCulture);

                if (visual == StatusVisual.On && minsLeft > 0)
                {
                    detailLine = $"Відкл. о {timeStr} ({FormatMinutes(minsLeft)})";

                    if (minsLeft <= 15)
                    {
                        string eventKey = $"{snapshot.QueueId}|{nextOff.Value.TransitionTime:yyyy-MM-dd HH:mm}";
                        if (_lastNotifiedOffKey != eventKey)
                        {
                            _lastNotifiedOffKey = eventKey;
                            ShowOffReminder(snapshot.QueueId, timeStr, minsLeft);
                        }
                    }
                }
                else if (minsLeft > 0)
                {
                    detailLine = $"Наступне відкл. {timeStr} ({FormatMinutes(minsLeft)})";
                }
                else
                {
                    detailLine = $"Відкл. о {timeStr}";
                }
            }
            else if (visual == StatusVisual.Off)
            {
                detailLine = snapshot.Today.IsPublished ? "Світло є згодом" : "Графік не опубліковано";
            }
            else
            {
                detailLine = snapshot.Today.IsPublished ? "Відключень не заплановано" : "Графік не опубліковано";
            }

            string alertSuffix = snapshot.AlertMode switch
            {
                AlertMode.EmergencyGav => " [ГАВ]",
                AlertMode.SpecialSgav => " [СГАВ]",
                AlertMode.LocalRepair => " [Ремонт]",
                _ => string.Empty
            };

            // NotifyIcon.Text limit in Win32 is 127 characters (63 in legacy mode)
            string fullText = $"{snapshot.QueueId}{alertSuffix}: {stateLabel} • {detailLine}";
            string safeTooltip = fullText.Length <= 120 ? fullText : fullText[..119] + "…";

            _notifyIcon.Text = safeTooltip;
            _statusItem.Text = safeTooltip;

            Icon nextIcon = CreateStatusIcon(visual, snapshot.AlertMode);
            Icon? oldIcon = _currentIcon;
            _currentIcon = nextIcon;
            _notifyIcon.Icon = nextIcon;
            oldIcon?.Dispose();
        }
    }

    private void ShowOffReminder(string queueId, string timeStr, int minsLeft)
    {
        try
        {
            string title = $"Черга {queueId} • Відключення о {timeStr}";
            string body = minsLeft == 1
                ? "Світло вимкнуть за 1 хвилину."
                : $"Світло вимкнуть через {minsLeft} хв.";

            _notifyIcon.ShowBalloonTip(
                timeout: 8000,
                tipTitle: title,
                tipText: body,
                tipIcon: ToolTipIcon.Warning);
        }
        catch
        {
            // Ignore balloon failures if notifications are suppressed
        }
    }

    private static StatusVisual ResolveVisual(PowerScheduleSnapshot snapshot, DateTimeOffset now)
    {
        if (!snapshot.Today.IsPublished || DateOnly.FromDateTime(now.DateTime) != snapshot.Today.Date)
        {
            HourState fallback = snapshot.GetCurrentHourState(now);
            return MapHourState(fallback);
        }

        HourState[] slots = ExpandToHalfHours(snapshot.Today);
        int slot = Math.Clamp(now.Hour * 2 + (now.Minute >= 30 ? 1 : 0), 0, 47);
        return MapHourState(slots[slot]);
    }

    private static StatusVisual MapHourState(HourState state) => state switch
    {
        HourState.On => StatusVisual.On,
        HourState.Off => StatusVisual.Off,
        HourState.Possible or HourState.FirstHalfOff or HourState.SecondHalfOff => StatusVisual.Warning,
        _ => StatusVisual.Unknown
    };

    private static string ResolveStateLabel(StatusVisual visual) => visual switch
    {
        StatusVisual.On => "Світло є",
        StatusVisual.Off => "Відключення",
        StatusVisual.Warning => "Можл./30хв",
        _ => "Невідомо"
    };

    private static (DateTime TransitionTime, HourState TargetState)? FindNextOffTransition(
        PowerScheduleSnapshot snapshot,
        DateTimeOffset now)
    {
        if (!snapshot.Today.IsPublished || DateOnly.FromDateTime(now.DateTime) != snapshot.Today.Date)
        {
            return null;
        }

        HourState[] todaySlots = ExpandToHalfHours(snapshot.Today);
        int currentSlot = Math.Clamp(now.Hour * 2 + (now.Minute >= 30 ? 1 : 0), 0, 47);
        HourState currentState = todaySlots[currentSlot];

        for (int s = currentSlot + 1; s < 48; s++)
        {
            HourState next = todaySlots[s];
            if (next is HourState.Off && currentState is not HourState.Off)
            {
                return (SlotToDateTime(snapshot.Today.Date, s), next);
            }
            currentState = next;
        }

        if (snapshot.Tomorrow is { IsPublished: true } tomorrow &&
            tomorrow.Date == snapshot.Today.Date.AddDays(1))
        {
            HourState[] tomorrowSlots = ExpandToHalfHours(tomorrow);
            for (int s = 0; s < 48; s++)
            {
                HourState next = tomorrowSlots[s];
                if (next is HourState.Off && currentState is not HourState.Off)
                {
                    return (SlotToDateTime(tomorrow.Date, s), next);
                }
                currentState = next;
            }
        }

        return null;
    }

    private static HourState[] ExpandToHalfHours(DaySchedule schedule)
    {
        HourState[] slots = new HourState[48];
        int maxHours = Math.Min(24, schedule.Hours.Length);

        for (int h = 0; h < maxHours; h++)
        {
            (HourState first, HourState second) = schedule.Hours[h] switch
            {
                HourState.On => (HourState.On, HourState.On),
                HourState.Off => (HourState.Off, HourState.Off),
                HourState.FirstHalfOff => (HourState.Off, HourState.On),
                HourState.SecondHalfOff => (HourState.On, HourState.Off),
                HourState.Possible => (HourState.Possible, HourState.Possible),
                _ => (HourState.Unknown, HourState.Unknown)
            };

            slots[h * 2] = first;
            slots[h * 2 + 1] = second;
        }

        return slots;
    }

    private static DateTime SlotToDateTime(DateOnly date, int slot) =>
        date.ToDateTime(new TimeOnly(slot / 2, (slot % 2) * 30));

    private static string FormatMinutes(int totalMinutes)
    {
        int h = totalMinutes / 60;
        int m = totalMinutes % 60;
        if (h == 0) return $"{m}хв";
        if (m == 0) return $"{h}г";
        return $"{h}г {m}хв";
    }

    private static Icon CreateStatusIcon(StatusVisual visual, AlertMode alertMode = AlertMode.None)
    {
        const int size = 16;
        using var bmp = new Bitmap(size, size);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        Color baseColor = visual switch
        {
            StatusVisual.On => Color.FromArgb(255, 22, 163, 74),      // Смарагдово-зелений
            StatusVisual.Off => Color.FromArgb(255, 217, 45, 32),     // Насичений червоний
            StatusVisual.Warning => Color.FromArgb(255, 234, 179, 8), // Теплий жовтий
            _ => Color.FromArgb(255, 113, 113, 122)                   // Сірий
        };

        // Фон у вигляді заокругленої плашки під стиль Windows 11
        using var bgBrush = new SolidBrush(baseColor);
        using var borderPen = new Pen(Color.FromArgb(230, 255, 255, 255), 1f);
        g.FillEllipse(bgBrush, 0.5f, 0.5f, size - 1f, size - 1f);
        g.DrawEllipse(borderPen, 0.5f, 0.5f, size - 1f, size - 1f);

        using var fgBrush = new SolidBrush(Color.White);
        using var fgPen = new Pen(Color.White, 1.7f)
        {
            StartCap = System.Drawing.Drawing2D.LineCap.Round,
            EndCap = System.Drawing.Drawing2D.LineCap.Round
        };

        switch (visual)
        {
            case StatusVisual.On:
                // Стилізована блискавка всередині зеленого кола
                PointF[] bolt =
                [
                    new(9.2f, 3.0f),
                new(4.8f, 8.6f),
                new(7.8f, 8.6f),
                new(6.8f, 13.0f),
                new(11.2f, 7.4f),
                new(8.2f, 7.4f)
                ];
                g.FillPolygon(fgBrush, bolt);
                break;

            case StatusVisual.Off:
                // Чіткий символ вимкнення — розірване кільце / горизонтальна планка
                g.DrawLine(fgPen, 4.5f, 8.0f, 11.5f, 8.0f);
                break;

            case StatusVisual.Warning:
                // Знак уваги / півгодинний слот
                g.FillEllipse(fgBrush, 6.8f, 4.2f, 2.4f, 2.4f);
                g.DrawLine(fgPen, 8.0f, 7.8f, 8.0f, 11.6f);
                break;

            default:
                g.FillEllipse(fgBrush, 6.5f, 6.5f, 3.0f, 3.0f);
                break;
        }

        // Маркер аварійного режиму (ГАВ / СГАВ) у правому верхньому кутку
        if (alertMode != AlertMode.None)
        {
            using var alertBrush = new SolidBrush(Color.FromArgb(255, 255, 138, 0));
            using var alertBorder = new Pen(Color.FromArgb(255, 24, 24, 27), 1f);
            g.FillEllipse(alertBrush, 9.5f, 0.5f, 6.0f, 6.0f);
            g.DrawEllipse(alertBorder, 9.5f, 0.5f, 6.0f, 6.0f);
        }

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using Icon temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public void Dispose()
    {
        lock (_syncLock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
        }

        try
        {
            if (_menu.IsHandleCreated && _menu.InvokeRequired)
            {
                _menu.Invoke(CleanupUi);
            }
            else
            {
                CleanupUi();
            }
        }
        catch
        {
            CleanupUi();
        }
    }

    private void CleanupUi()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _menu.Dispose();
        _currentIcon?.Dispose();
        _currentIcon = null;
    }

    private enum StatusVisual
    {
        Unknown,
        On,
        Off,
        Warning
    }
}