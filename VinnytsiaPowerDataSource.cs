using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace VinnytsiaLightWidget;

/// <summary>
/// Fetches live Vinnytsiaoblenergo hourly GPV schedules (1.1-6.2, today + tomorrow)
/// and checks official voe.com.ua/news for active GAV/SGAV emergency notices.
/// </summary>
public sealed partial class VinnytsiaPowerDataSource : IPowerDataSource
{
    private const string ScheduleJsonUrl =
        "https://raw.githubusercontent.com/vn-progr/gpv-voe-vinnytsia/main/data/Vinnytsiaoblenerho.json";

    private const string VoeNewsUrl =
        "https://www.voe.com.ua/news";

    private static readonly HttpClient Http = CreateHttpClient();
    private static readonly TimeZoneInfo KyivTimeZone = ResolveKyivTimeZone();

    private static readonly string[] UkrainianGenitiveMonths =
    [
        "", "січня", "лютого", "березня", "квітня", "травня", "червня",
        "липня", "серпня", "вересня", "жовтня", "листопада", "грудня"
    ];

    public async Task<PowerScheduleSnapshot> GetScheduleAsync(
        string queueId,
        CancellationToken cancellationToken = default)
    {
        string normalizedQueue = PowerScheduleSnapshot.AllQueues.Contains(queueId) ? queueId : "1.1";

        Task<string> jsonTask = Http.GetStringAsync(ScheduleJsonUrl, cancellationToken);
        Task<string?> newsTask = TryFetchNewsHtmlAsync(cancellationToken);

        await Task.WhenAll((Task)jsonTask, newsTask).ConfigureAwait(false);

        string json = await jsonTask.ConfigureAwait(false);
        string? newsHtml = await newsTask.ConfigureAwait(false);

        DateTimeOffset nowKyiv = TimeZoneInfo.ConvertTime(DateTimeOffset.Now, KyivTimeZone);
        DateOnly todayDate = DateOnly.FromDateTime(nowKyiv.DateTime);
        DateOnly tomorrowDate = todayDate.AddDays(1);

        (DaySchedule today, DaySchedule? tomorrow, string? sourceUpdatedText) =
            ParseScheduleJson(json, normalizedQueue, todayDate, tomorrowDate);

        (AlertMode alertMode, string? alertTitle, string? alertDetails) =
            ParseVoeEmergencyAlerts(newsHtml, todayDate);

        return new PowerScheduleSnapshot
        {
            QueueId = normalizedQueue,
            Today = today,
            Tomorrow = tomorrow,
            AlertMode = alertMode,
            AlertTitle = alertTitle,
            AlertDetails = alertDetails,
            FetchedAt = DateTimeOffset.Now,
            SourceUpdatedText = sourceUpdatedText,
            SourceName = "Вінницяобленерго (e-svitlo)",
            IsFromCache = false
        };
    }

    internal static (DaySchedule Today, DaySchedule? Tomorrow, string? SourceUpdatedText) ParseScheduleJson(
        string json,
        string queueId,
        DateOnly todayDate,
        DateOnly tomorrowDate)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;

        string? sourceUpdatedText = null;
        if (root.TryGetProperty("fact", out JsonElement factElement))
        {
            if (factElement.TryGetProperty("update", out JsonElement updateProp) &&
                updateProp.ValueKind == JsonValueKind.String)
            {
                sourceUpdatedText = NormalizeUpdateText(updateProp.GetString());
            }

            if (factElement.TryGetProperty("data", out JsonElement dataElement) &&
                dataElement.ValueKind == JsonValueKind.Object)
            {
                string queueKey = $"GPV{queueId}";
                DaySchedule? todaySchedule = null;
                DaySchedule? tomorrowSchedule = null;

                foreach (JsonProperty dayProp in dataElement.EnumerateObject())
                {
                    if (!long.TryParse(dayProp.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out long unixSeconds))
                    {
                        continue;
                    }

                    DateTimeOffset dayKyiv = TimeZoneInfo.ConvertTime(
                        DateTimeOffset.FromUnixTimeSeconds(unixSeconds),
                        KyivTimeZone);
                    DateOnly date = DateOnly.FromDateTime(dayKyiv.DateTime);

                    if (date != todayDate && date != tomorrowDate)
                    {
                        continue;
                    }

                    if (!dayProp.Value.TryGetProperty(queueKey, out JsonElement queueHoursElement) ||
                        queueHoursElement.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    DaySchedule parsed = ParseDayHours(date, queueHoursElement);
                    if (date == todayDate)
                    {
                        todaySchedule = parsed;
                    }
                    else if (date == tomorrowDate)
                    {
                        tomorrowSchedule = parsed;
                    }
                }

                return (
                    todaySchedule ?? new DaySchedule { Date = todayDate, IsPublished = false },
                    tomorrowSchedule ?? new DaySchedule { Date = tomorrowDate, IsPublished = false },
                    sourceUpdatedText
                );
            }
        }

        return (
            new DaySchedule { Date = todayDate, IsPublished = false },
            new DaySchedule { Date = tomorrowDate, IsPublished = false },
            sourceUpdatedText
        );
    }

    private static DaySchedule ParseDayHours(DateOnly date, JsonElement queueHoursElement)
    {
        HourState[] hours = new HourState[24];
        bool hasAnyKnown = false;

        for (int hourIndex = 0; hourIndex < 24; hourIndex++)
        {
            string slotKey = (hourIndex + 1).ToString(CultureInfo.InvariantCulture);
            if (!queueHoursElement.TryGetProperty(slotKey, out JsonElement valueProp) ||
                valueProp.ValueKind != JsonValueKind.String)
            {
                hours[hourIndex] = HourState.Unknown;
                continue;
            }

            HourState state = valueProp.GetString()?.Trim().ToLowerInvariant() switch
            {
                "yes" => HourState.On,
                "no" => HourState.Off,
                "first" => HourState.SecondHalfOff, // :00–:30 є, :30–:00 без світла
                "second" => HourState.FirstHalfOff, // :00–:30 без світла, :30–:00 є
                "maybe" => HourState.Possible,
                _ => HourState.Unknown
            };

            if (state != HourState.Unknown)
            {
                hasAnyKnown = true;
            }

            hours[hourIndex] = state;
        }

        return new DaySchedule
        {
            Date = date,
            Hours = hours,
            IsPublished = hasAnyKnown
        };
    }

    internal static (AlertMode Mode, string? Title, string? Details) ParseVoeEmergencyAlerts(
        string? newsHtml,
        DateOnly todayDate)
    {
        if (string.IsNullOrWhiteSpace(newsHtml))
        {
            return (AlertMode.None, null, null);
        }

        string todayUkComma = $"{todayDate.Day} {UkrainianGenitiveMonths[todayDate.Month]}, {todayDate.Year}";
        string todayUkNoComma = $"{todayDate.Day} {UkrainianGenitiveMonths[todayDate.Month]} {todayDate.Year}";
        string todayDotFull = todayDate.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
        string todayDotShort = todayDate.ToString("dd.MM.yy", CultureInfo.InvariantCulture);

        MatchCollection matches = NewsItemRegex().Matches(newsHtml);

        // Items on voe.com.ua/news are ordered newest-first.
        foreach (Match match in matches)
        {
            string dateText = MultiWhitespaceRegex()
                .Replace(WebUtility.HtmlDecode(match.Groups[1].Value), " ")
                .Trim();

            // Check strictly the publication date header so older posts mentioning today's date don't trigger.
            bool isToday =
                string.Equals(dateText, todayUkComma, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(dateText, todayUkNoComma, StringComparison.OrdinalIgnoreCase) ||
                dateText.StartsWith(todayDotFull, StringComparison.Ordinal) ||
                dateText.StartsWith(todayDotShort, StringComparison.Ordinal);

            if (!isToday)
            {
                continue;
            }

            string title = MultiWhitespaceRegex()
                .Replace(WebUtility.HtmlDecode(match.Groups[2].Value), " ")
                .Trim();
            string rawSnippet = HtmlTagRegex().Replace(match.Groups[3].Value, " ");
            string snippet = MultiWhitespaceRegex()
                .Replace(WebUtility.HtmlDecode(rawSnippet), " ")
                .Trim();

            string combined = $"{title}. {snippet}";
            if (!SgavRegex().IsMatch(combined) && !GavRegex().IsMatch(combined))
            {
                continue;
            }

            bool sgavActive = false;
            bool gavActive = false;
            bool sgavCancelled = false;
            bool gavCancelled = false;
            bool returnedToGpv = false;

            foreach (string rawClause in ClauseSplitRegex().Split(combined))
            {
                string clause = rawClause.Trim();
                if (clause.Length == 0)
                {
                    continue;
                }

                bool cReturnToGpv = ReturnToGpvRegex().IsMatch(clause);
                if (cReturnToGpv)
                {
                    returnedToGpv = true;
                }

                bool cSgav = SgavRegex().IsMatch(clause);
                bool cGav = GavRegex().IsMatch(clause);
                if (!cSgav && !cGav)
                {
                    continue;
                }

                bool cCancel = CancelWordRegex().IsMatch(clause);
                bool cActivate = ActivateWordRegex().IsMatch(clause);
                bool cGpv = GpvRegex().IsMatch(clause);

                if (cSgav)
                {
                    bool cancelledHere = SgavCancelRegex().IsMatch(clause) ||
                                         (cCancel && !cActivate && (!cGpv || cReturnToGpv));
                    if (cancelledHere)
                    {
                        sgavCancelled = true;
                    }
                    else
                    {
                        sgavActive = true;
                    }
                }

                if (cGav)
                {
                    bool cancelledHere = GavCancelRegex().IsMatch(clause) ||
                                         (cCancel && !cActivate && (!cGpv || cReturnToGpv));
                    if (cancelledHere)
                    {
                        gavCancelled = true;
                    }
                    else
                    {
                        gavActive = true;
                    }
                }
            }

            bool effectiveSgav = sgavActive && !sgavCancelled;
            bool effectiveGav = gavActive && !gavCancelled;

            if (effectiveSgav)
            {
                return (AlertMode.SpecialSgav, $"{title} (СГАВ)", TrimDetails(snippet));
            }

            if (effectiveGav)
            {
                return (AlertMode.EmergencyGav, $"{title} (ГАВ)", TrimDetails(snippet));
            }

            if (sgavCancelled || gavCancelled || returnedToGpv)
            {
                // A newer notice today cancelled GAV/SGAV (don't fall through to older notices).
                return (AlertMode.None, null, null);
            }
        }

        return (AlertMode.None, null, null);
    }

    private static string TrimDetails(string snippet) =>
        snippet.Length > 140
            ? string.Concat(snippet.AsSpan(0, 137), "...")
            : snippet;

    private static async Task<string?> TryFetchNewsHtmlAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await Http.GetStringAsync(VoeNewsUrl, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            return null;
        }
    }

    private static string? NormalizeUpdateText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        if (DateTime.TryParseExact(
                raw.Trim(),
                "dd.MM.yyyy HH:mm",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out DateTime parsed))
        {
            return parsed.ToString("dd.MM HH:mm", CultureInfo.InvariantCulture);
        }

        return raw.Trim();
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("VinnytsiaLightWidget/1.0 (+Windows11Widget)");
        return client;
    }

    private static TimeZoneInfo ResolveKyivTimeZone()
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById("FLE Standard Time");
        }
        catch
        {
            return TimeZoneInfo.Local;
        }
    }

    [GeneratedRegex(
        "<div class=\"date-format\">([^<]+)</div>\\s*<div class=\"content-teaser__title\"><a href=\"[^\"]+\"[^>]*>([^<]+)</a></div>\\s*</div>\\s*<div class=\"content-teaser__bottom\">(.*?)</div>\\s*</div>\\s*</div>",
        RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex NewsItemRegex();

    [GeneratedRegex("<[^>]+>", RegexOptions.Singleline)]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex("\\s+")]
    private static partial Regex MultiWhitespaceRegex();

    [GeneratedRegex("(?:\\.(?!\\d)|[,;!?\\r\\n])+")]
    private static partial Regex ClauseSplitRegex();

    [GeneratedRegex(
        "(?:\\bСГАВ\\b|спеціальн\\w*\\s+графік\\w*\\s+аварійних)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SgavRegex();

    [GeneratedRegex(
        "(?:\\bГАВ\\b|графік\\w*\\s+аварійних\\s+відключень|екстрених\\s+відключень)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GavRegex();

    [GeneratedRegex(
        "(?:\\bГПВ\\b|погодинн\\w*\\s+відключень)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GpvRegex();

    [GeneratedRegex(
        "(?:скасован\\w*|відмінен\\w*|припинен\\w*)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CancelWordRegex();

    [GeneratedRegex(
        "(?:введен\\w*|застосован\\w*|запроваджен\\w*|діє|діють|продовжу\\w*)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ActivateWordRegex();

    [GeneratedRegex(
        "(?:відновлено\\s+дію\\s+ГПВ|повер\\w*\\s+до\\s+ГПВ|перех\\w*\\s+на\\s+ГПВ)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReturnToGpvRegex();

    [GeneratedRegex(
        "(?:(?:скасован\\w*|відмінен\\w*|припинен\\w*)(?:\\s+(?:дію|застосування))?\\s+(?:\\bСГАВ\\b|спеціальн\\w*\\s+графік\\w*\\s+аварійних)|(?:\\bСГАВ\\b|спеціальн\\w*\\s+графік\\w*\\s+аварійних)(?:\\s+(?:дію|в|у|на|області|місті|вінниччині|вінницькій)){0,4}\\s+(?:скасован\\w*|відмінен\\w*|припинен\\w*))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SgavCancelRegex();

    [GeneratedRegex(
        "(?:(?:скасован\\w*|відмінен\\w*|припинен\\w*)(?:\\s+(?:дію|застосування))?\\s+(?:\\bГАВ\\b|графік\\w*\\s+аварійних\\s+відключень|екстрених\\s+відключень)|(?:\\bГАВ\\b|графік\\w*\\s+аварійних\\s+відключень|екстрених\\s+відключень)(?:\\s+(?:дію|в|у|на|області|місті|вінниччині|вінницькій)){0,4}\\s+(?:скасован\\w*|відмінен\\w*|припинен\\w*))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GavCancelRegex();
}