namespace VinnytsiaLightWidget;

public enum HourState
{
    Unknown = 0,
    On = 1,
    Off = 2,
    Possible = 3,
    FirstHalfOff = 4,  // :00–:30 без світла, :30–:00 є
    SecondHalfOff = 5
}

public enum AlertMode
{
    None = 0,
    EmergencyGav = 1,
    SpecialSgav = 2,
    LocalRepair = 3
}

public sealed class DaySchedule
{
    public DateOnly Date { get; set; }
    public HourState[] Hours { get; set; } = new HourState[24];
    public bool IsPublished { get; set; }
}

public sealed class PowerScheduleSnapshot
{
    public static readonly string[] AllQueues =
    [
        "1.1", "1.2",
        "2.1", "2.2",
        "3.1", "3.2",
        "4.1", "4.2",
        "5.1", "5.2",
        "6.1", "6.2"
    ];

    public string QueueId { get; set; } = "1.1";
    public DaySchedule Today { get; set; } = new();
    public DaySchedule? Tomorrow { get; set; }
    public AlertMode AlertMode { get; set; } = AlertMode.None;
    public string? AlertTitle { get; set; }
    public string? AlertDetails { get; set; }
    public DateTimeOffset FetchedAt { get; set; } = DateTimeOffset.Now;
    public string? SourceUpdatedText { get; set; }
    public string SourceName { get; set; } = "Mock (Вінницяобленерго)";
    public bool IsFromCache { get; set; }

    public HourState GetHourState(int hour, bool tomorrow = false)
    {
        if (hour < 0 || hour > 23)
        {
            return HourState.Unknown;
        }

        DaySchedule? target = tomorrow ? Tomorrow : Today;
        if (target is null || !target.IsPublished || target.Hours.Length < 24)
        {
            return HourState.Unknown;
        }

        return target.Hours[hour];
    }

    public HourState GetCurrentHourState(DateTimeOffset now) => GetHourState(now.Hour);

    public string GetNextChangeSummary(DateTimeOffset now)
    {
        if (!Today.IsPublished || Today.Hours.Length < 24)
        {
            return "Графік на сьогодні не опубліковано";
        }

        int currentHour = now.Hour;
        HourState currentState = Today.Hours[currentHour];

        for (int h = currentHour + 1; h < 24; h++)
        {
            HourState next = Today.Hours[h];
            if (next != currentState)
            {
                return $"{DescribeTransition(next)} о {h:00}:00";
            }
        }

        if (Tomorrow is { IsPublished: true, Hours.Length: >= 24 })
        {
            for (int h = 0; h < 24; h++)
            {
                HourState next = Tomorrow.Hours[h];
                if (next != currentState)
                {
                    return $"{DescribeTransition(next)} завтра о {h:00}:00";
                }
            }
        }

        return "Без змін до кінця доби";
    }

    private static string DescribeTransition(HourState state) => state switch
    {
        HourState.On => "Світло",
        HourState.Off => "Відключення",
        HourState.Possible => "Можливе відключ.",
        _ => "Невідомо"
    };
}

public sealed class WidgetUserState
{
    public string QueueId { get; set; } = "1.1";
    public bool IsSelectingQueue { get; set; }
    public DateTimeOffset? LastUpdated { get; set; }
}

public sealed class PersistedAppState
{
    public string DefaultQueueId { get; set; } = "1.1";
    public Dictionary<string, WidgetUserState> Widgets { get; set; } = new(StringComparer.Ordinal);
}

public interface IPowerDataSource
{
    Task<PowerScheduleSnapshot> GetScheduleAsync(string queueId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Deterministic mock data source for queues 1.1–6.2.
/// Demonstrates both regular GPV schedules and non-hiding GAV/SGAV/repair banners.
/// </summary>
public sealed class MockPowerDataSource : IPowerDataSource
{
    public Task<PowerScheduleSnapshot> GetScheduleAsync(string queueId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        string normalizedQueue = PowerScheduleSnapshot.AllQueues.Contains(queueId) ? queueId : "1.1";
        DateOnly todayDate = DateOnly.FromDateTime(DateTime.Now);
        DateOnly tomorrowDate = todayDate.AddDays(1);
        int queueIndex = Array.IndexOf(PowerScheduleSnapshot.AllQueues, normalizedQueue);

        DaySchedule today = BuildMockDay(todayDate, queueIndex, dayOffset: 0);
        DaySchedule? tomorrow = normalizedQueue == "5.2"
            ? new DaySchedule { Date = tomorrowDate, IsPublished = false }
            : BuildMockDay(tomorrowDate, queueIndex, dayOffset: 3);

        (AlertMode alertMode, string? alertTitle, string? alertDetails) = normalizedQueue switch
        {
            "6.2" => (
                AlertMode.EmergencyGav,
                "Діє ГАВ (аварійне відключення)",
                "За розпорядженням НЕК «Укренерго» застосовано ГАВ. Плановий графік нижче лишається орієнтиром."
            ),
            "4.2" => (
                AlertMode.SpecialSgav,
                "Застосовано СГАВ (екстрене)",
                "Екстрені розвантаження в області. Плановий ГПВ нижче збережено для довідки."
            ),
            "3.2" => (
                AlertMode.LocalRepair,
                "Локальні аварійні роботи",
                "Уточнюються відновлювальні роботи на лінії 10 кВ. Плановий графік ГПВ показано нижче."
            ),
            _ => (AlertMode.None, null, null)
        };

        var snapshot = new PowerScheduleSnapshot
        {
            QueueId = normalizedQueue,
            Today = today,
            Tomorrow = tomorrow,
            AlertMode = alertMode,
            AlertTitle = alertTitle,
            AlertDetails = alertDetails,
            FetchedAt = DateTimeOffset.Now,
            SourceName = "Mock (Вінницяобленерго)",
            IsFromCache = false
        };

        return Task.FromResult(snapshot);
    }

    private static DaySchedule BuildMockDay(DateOnly date, int queueIndex, int dayOffset)
    {
        HourState[] hours = new HourState[24];
        for (int h = 0; h < 24; h++)
        {
            hours[h] = HourState.On;
        }

        int shift = (queueIndex * 2 + dayOffset) % 6;
        MarkRange(hours, (0 + shift) % 24, 3, HourState.Off);
        MarkRange(hours, (8 + shift) % 24, 4, HourState.Off);
        MarkRange(hours, (16 + shift) % 24, 3, HourState.Off);

        // Mark one transition hour as Possible to showcase all visual states
        int possibleHour = (12 + shift) % 24;
        if (hours[possibleHour] == HourState.On)
        {
            hours[possibleHour] = HourState.Possible;
        }

        return new DaySchedule
        {
            Date = date,
            Hours = hours,
            IsPublished = true
        };
    }

    private static void MarkRange(HourState[] hours, int startHour, int length, HourState state)
    {
        for (int i = 0; i < length; i++)
        {
            hours[(startHour + i) % 24] = state;
        }
    }
}
