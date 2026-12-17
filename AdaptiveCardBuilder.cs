using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Windows.Widgets;
using SkiaSharp;

namespace VinnytsiaLightWidget;

public static class AdaptiveCardBuilder
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false
    };

    private static readonly string[] PeriodNames =
    [
        "Ніч",
        "Ранок",
        "День",
        "Вечір"
    ];

    private const float Scale = 2f; // 600px wide PNG — sharper downscaling & lighter payload than 3x
    private const int LogicalWidth = 300;
    private const int MaxCacheEntries = 48;

    private static readonly SKTypeface TypefaceRegular =
        SKTypeface.FromFamilyName("Segoe UI", SKFontStyleWeight.Normal, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright)
        ?? SKTypeface.Default;

    private static readonly SKTypeface TypefaceMedium =
        SKTypeface.FromFamilyName("Segoe UI", SKFontStyleWeight.Medium, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright)
        ?? TypefaceRegular;

    private static readonly SKTypeface TypefaceSemiBold =
        SKTypeface.FromFamilyName("Segoe UI", SKFontStyleWeight.SemiBold, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright)
        ?? TypefaceMedium;

    private static readonly ConcurrentDictionary<string, string> PngCache = new();

    public static string BuildCardJson(
        PowerScheduleSnapshot snapshot,
        WidgetUserState userState,
        WidgetSize size,
        DateTimeOffset now)
    {
        return size switch
        {
            WidgetSize.Small => BuildSmallCard(snapshot, now),
            WidgetSize.Large => BuildLargeCard(snapshot, now),
            _ => BuildMediumCard(snapshot, now)
        };
    }

    private static string BuildSmallCard(PowerScheduleSnapshot snapshot, DateTimeOffset now)
    {
        var body = new JsonArray
        {
            BuildHeader(snapshot),
            BuildStatusBannerImage(snapshot, now, showCountdown: false, includeTotalsFallback: false, inlineAlertOnRight: true)
        };

        if (snapshot.Today.IsPublished)
        {
            int activeBlock = Math.Clamp(now.Hour / 6, 0, 3);
            body.Add(BuildDayBlocksImage(snapshot.Today, highlightHour: now.Hour, highlightMinute: now.Minute, singleBlockIndex: activeBlock));
        }
        else
        {
            body.Add(BuildUnpublishedBanner("Графік ГПВ на сьогодні ще очікується."));
        }

        return CreateCardRoot(body).ToJsonString(JsonOptions);
    }

    private static string BuildMediumCard(PowerScheduleSnapshot snapshot, DateTimeOffset now)
    {
        var body = new JsonArray
        {
            BuildHeader(snapshot)
        };

        if (snapshot.AlertMode != AlertMode.None)
        {
            body.Add(BuildCompactAlertBadge(snapshot));
        }

        if (snapshot.Today.IsPublished)
        {
            body.Add(BuildStatusBannerImage(snapshot, now, showCountdown: true, includeTotalsFallback: false, inlineAlertOnRight: false));
            body.Add(BuildDayBlocksImage(snapshot.Today, highlightHour: now.Hour, highlightMinute: now.Minute));
        }
        else
        {
            body.Add(BuildUnpublishedBanner("Графік ГПВ на сьогодні ще не опубліковано."));
        }

        body.Add(BuildFooter(snapshot));
        return CreateCardRoot(body).ToJsonString(JsonOptions);
    }

    private static string BuildLargeCard(PowerScheduleSnapshot snapshot, DateTimeOffset now)
    {
        var body = new JsonArray
        {
            BuildHeader(snapshot)
        };

        if (snapshot.AlertMode != AlertMode.None)
        {
            body.Add(BuildAlertBanner(snapshot));
        }

        if (snapshot.Today.IsPublished)
        {
            body.Add(BuildStatusBannerImage(snapshot, now, showCountdown: true, includeTotalsFallback: true, inlineAlertOnRight: false));
            body.Add(BuildDayBlocksImage(snapshot.Today, highlightHour: now.Hour, highlightMinute: now.Minute));
        }
        else
        {
            body.Add(BuildUnpublishedBanner("Графік ГПВ на сьогодні ще не опубліковано."));
        }

        DateOnly tomorrowDate = snapshot.Tomorrow?.Date ?? snapshot.Today.Date.AddDays(1);
        bool tomorrowPublished = snapshot.Tomorrow is { IsPublished: true };

        if (tomorrowPublished && snapshot.Tomorrow is not null)
        {
            body.Add(BuildDaySectionHeader($"Завтра • {tomorrowDate:dd.MM}", BuildDailyCountersText(snapshot.Tomorrow)));
            body.Add(BuildDayBlocksImage(snapshot.Tomorrow, highlightHour: -1, highlightMinute: 0));
        }
        else
        {
            body.Add(BuildDaySectionHeader($"Завтра • {tomorrowDate:dd.MM}", "очікується"));
            if (snapshot.Today.IsPublished)
            {
                body.Add(BuildRemainingIntervalsImage(snapshot.Today, now.Hour, now.Minute));
            }
            body.Add(BuildLegendImage(HasPossibleHours(snapshot), HasHalfHours(snapshot)));
        }

        body.Add(BuildFooter(snapshot, showTomorrow: false));
        return CreateCardRoot(body).ToJsonString(JsonOptions);
    }

    private static JsonObject BuildHeader(PowerScheduleSnapshot snapshot)
    {
        var choices = new JsonArray();
        foreach (string queue in PowerScheduleSnapshot.AllQueues)
        {
            choices.Add(new JsonObject
            {
                ["title"] = queue,
                ["value"] = queue
            });
        }

        return new JsonObject
        {
            ["type"] = "ColumnSet",
            ["columns"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "Column",
                    ["width"] = "stretch",
                    ["verticalContentAlignment"] = "center",
                    ["items"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["type"] = "TextBlock",
                            ["text"] = "⚡ Світло Вінниця",
                            ["size"] = "small",
                            ["weight"] = "bolder",
                            ["wrap"] = false
                        }
                    }
                },
                new JsonObject
                {
                    ["type"] = "Column",
                    ["width"] = "78px",
                    ["verticalContentAlignment"] = "center",
                    ["spacing"] = "small",
                    ["items"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["type"] = "Input.ChoiceSet",
                            ["id"] = "queueId",
                            ["style"] = "compact",
                            ["spacing"] = "none",
                            ["value"] = snapshot.QueueId,
                            ["choices"] = choices
                        }
                    }
                },
                new JsonObject
                {
                    ["type"] = "Column",
                    ["width"] = "auto",
                    ["verticalContentAlignment"] = "center",
                    ["spacing"] = "small",
                    ["items"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["type"] = "ActionSet",
                            ["spacing"] = "none",
                            ["actions"] = new JsonArray
                            {
                                new JsonObject
                                {
                                    ["type"] = "Action.Execute",
                                    ["title"] = "↻",
                                    ["tooltip"] = "Застосувати чергу та оновити",
                                    ["verb"] = "select_queue",
                                    ["associatedInputs"] = "auto"
                                }
                            }
                        }
                    }
                }
            }
        };
    }

    private static JsonObject BuildStatusBannerImage(
        PowerScheduleSnapshot snapshot,
        DateTimeOffset now,
        bool showCountdown,
        bool includeTotalsFallback,
        bool inlineAlertOnRight)
    {
        HourState current = GetCurrentHalfHourState(snapshot, now);
        string title = current switch
        {
            HourState.On => "Зараз світло є",
            HourState.Off => "Зараз відключення",
            HourState.Possible => "Можливе відключення",
            _ => "Статус невідомий"
        };

        var nextChange = FindNextStateChange(snapshot, now, current);
        string subtitle = BuildSubtitle(snapshot, nextChange, now);
        string dateText = snapshot.Today.Date.ToString("dd.MM", CultureInfo.InvariantCulture);

        string rightShort = string.Empty;
        string rightFull = string.Empty;

        if (showCountdown)
        {
            var countdown = BuildStatusCountdownLabels(current, nextChange, now);
            if (countdown.HasValue)
            {
                rightShort = countdown.Value.Short;
                rightFull = countdown.Value.Full;
            }
            else if (includeTotalsFallback && snapshot.Today.IsPublished)
            {
                rightShort = BuildDailyCountersText(snapshot.Today);
            }
        }
        else if (includeTotalsFallback && snapshot.Today.IsPublished)
        {
            rightShort = BuildDailyCountersText(snapshot.Today);
        }

        AlertMode badgeAlert = inlineAlertOnRight ? snapshot.AlertMode : AlertMode.None;

        string key = $"B6|{(int)current}|{title}|{subtitle}|{dateText}|{rightShort}|{rightFull}|{(int)badgeAlert}";
        string dataUri = GetOrCreatePng(key, () => RenderStatusBannerPng(current, title, subtitle, dateText, rightShort, rightFull, badgeAlert));
        return CreateImageElement(dataUri, spacing: "small");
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

    private static HourState GetCurrentHalfHourState(PowerScheduleSnapshot snapshot, DateTimeOffset now)
    {
        if (!snapshot.Today.IsPublished || DateOnly.FromDateTime(now.DateTime) != snapshot.Today.Date)
            return snapshot.GetCurrentHourState(now);

        HourState[] slots = ExpandToHalfHours(snapshot.Today);
        int currentSlot = Math.Clamp(now.Hour * 2 + (now.Minute >= 30 ? 1 : 0), 0, 47);
        return slots[currentSlot];
    }

    private static (DateTime TransitionTime, HourState NextState)? FindNextStateChange(
        PowerScheduleSnapshot snapshot,
        DateTimeOffset now,
        HourState current)
    {
        if (!snapshot.Today.IsPublished ||
            current is not (HourState.On or HourState.Off or HourState.Possible) ||
            DateOnly.FromDateTime(now.DateTime) != snapshot.Today.Date)
        {
            return null;
        }

        HourState[] todaySlots = ExpandToHalfHours(snapshot.Today);
        int currentSlot = Math.Clamp(now.Hour * 2 + (now.Minute >= 30 ? 1 : 0), 0, 47);

        for (int s = currentSlot + 1; s < 48; s++)
        {
            HourState state = todaySlots[s];
            if (state != current && state != HourState.Unknown)
            {
                return (SlotToDateTime(snapshot.Today.Date, s), state);
            }
        }

        if (snapshot.Tomorrow is { IsPublished: true } tomorrow &&
            tomorrow.Date == snapshot.Today.Date.AddDays(1))
        {
            HourState[] tomorrowSlots = ExpandToHalfHours(tomorrow);
            for (int s = 0; s < 48; s++)
            {
                HourState state = tomorrowSlots[s];
                if (state != current && state != HourState.Unknown)
                {
                    return (SlotToDateTime(tomorrow.Date, s), state);
                }
            }
        }

        return null;
    }

    private static DateTime SlotToDateTime(DateOnly date, int slot) =>
        date.ToDateTime(new TimeOnly(slot / 2, (slot % 2) * 30));

    private static string BuildSubtitle(
        PowerScheduleSnapshot snapshot,
        (DateTime TransitionTime, HourState NextState)? nextChange,
        DateTimeOffset now)
    {
        if (!nextChange.HasValue)
            return snapshot.GetNextChangeSummary(now);

        var (transitionTime, nextState) = nextChange.Value;
        bool isTomorrow = DateOnly.FromDateTime(transitionTime) > snapshot.Today.Date;
        string timeText = transitionTime.ToString("HH:mm", CultureInfo.InvariantCulture);

        string label = nextState switch
        {
            HourState.On => "Світло",
            HourState.Off => "Відключення",
            HourState.Possible => "Можл. відкл.",
            _ => "Зміна"
        };

        return isTomorrow ? $"{label} завтра о {timeText}" : $"{label} о {timeText}";
    }

    private static (string Short, string Full)? BuildStatusCountdownLabels(
        HourState current,
        (DateTime TransitionTime, HourState NextState)? nextChange,
        DateTimeOffset now)
    {
        if (!nextChange.HasValue)
            return null;

        var (transitionTime, nextState) = nextChange.Value;
        TimeSpan remaining = transitionTime - now.DateTime;
        int totalMinutes = (int)Math.Ceiling(remaining.TotalMinutes);
        if (totalMinutes <= 0)
            return null;

        string duration = FormatDuration(totalMinutes);
        return (current, nextState) switch
        {
            (HourState.Off, HourState.On) => ($"До вкл.: {duration}", $"До включення: {duration}"),
            (HourState.On, HourState.Off) => ($"До відкл.: {duration}", $"До відключення: {duration}"),
            (HourState.Possible, HourState.On) => ($"До вкл.: {duration}", $"До включення: {duration}"),
            (HourState.Possible, HourState.Off) => ($"До відкл.: {duration}", $"До відключення: {duration}"),
            _ => ($"До зміни: {duration}", $"До зміни: {duration}")
        };
    }

    private static string FormatDuration(int totalMinutes)
    {
        int hours = totalMinutes / 60;
        int minutes = totalMinutes % 60;

        if (hours == 0)
            return $"{minutes}хв";

        if (minutes == 0)
            return $"{hours}г";

        return $"{hours}г {minutes}хв";
    }

    private static JsonObject BuildDayBlocksImage(
        DaySchedule schedule,
        int highlightHour,
        int highlightMinute,
        int? singleBlockIndex = null)
    {
        int startBlock = singleBlockIndex ?? 0;
        int rowCount = singleBlockIndex.HasValue ? 1 : 4;
        bool isSecondHalf = highlightHour >= 0 && highlightMinute >= 30;
        string hoursKey = string.Concat(schedule.Hours.Select(h => ((int)h).ToString(CultureInfo.InvariantCulture)));
        string key = $"G5|{startBlock}|{rowCount}|{highlightHour}|{(isSecondHalf ? 1 : 0)}|{hoursKey}";

        string dataUri = GetOrCreatePng(key, () => RenderDayBlocksPng(schedule, highlightHour, isSecondHalf, startBlock, rowCount));
        return CreateImageElement(dataUri, spacing: "small");
    }

    private static JsonObject BuildRemainingIntervalsImage(DaySchedule schedule, int startHour, int startMinute)
    {
        int startSlot = Math.Clamp(startHour * 2 + (startMinute >= 30 ? 1 : 0), 0, 47);
        string hoursKey = string.Concat(schedule.Hours.Select(h => ((int)h).ToString(CultureInfo.InvariantCulture)));
        string key = $"R2|{startSlot}|{hoursKey}";

        string dataUri = GetOrCreatePng(key, () => RenderRemainingIntervalsPng(schedule, startSlot));
        return CreateImageElement(dataUri, spacing: "small");
    }

    private static JsonObject BuildLegendImage(bool includePossible, bool includeHalfHour)
    {
        string key = $"L2|{(includePossible ? 1 : 0)}|{(includeHalfHour ? 1 : 0)}";
        string dataUri = GetOrCreatePng(key, () => RenderLegendPng(includePossible, includeHalfHour));
        return CreateImageElement(dataUri, spacing: "small");
    }

    private static string RenderStatusBannerPng(
        HourState current,
        string title,
        string subtitle,
        string dateText,
        string rightBottomShort,
        string rightBottomFull,
        AlertMode badgeAlert)
    {
        const int logicalHeight = 58;
        var info = new SKImageInfo((int)(LogicalWidth * Scale), (int)(logicalHeight * Scale), SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);

        var (fill, border) = current switch
        {
            HourState.On => (new SKColor(0x18, 0x47, 0x39), new SKColor(0x28, 0x6C, 0x57)),
            HourState.Off => (new SKColor(0x51, 0x26, 0x2D), new SKColor(0x74, 0x39, 0x43)),
            HourState.Possible => (new SKColor(0x51, 0x40, 0x1B), new SKColor(0x7A, 0x60, 0x2A)),
            _ => (new SKColor(0x2F, 0x32, 0x38), new SKColor(0x48, 0x4C, 0x54))
        };

        // Pass 1: vector background, border, icon
        canvas.Scale(Scale, Scale);
        var cardRect = SKRect.Create(0.75f, 0.75f, 298.5f, 56.5f);
        using (var fillPaint = CreateFillPaint(fill))
        using (var strokePaint = CreateStrokePaint(border, 1f))
        {
            canvas.DrawRoundRect(cardRect, 9f, 9f, fillPaint);
            canvas.DrawRoundRect(cardRect, 9f, 9f, strokePaint);
        }

        DrawStatusIcon(canvas, current);

        using var titlePaint = CreateTextPaint(TypefaceSemiBold, 14.5f * Scale, SKColors.White, SKTextAlign.Left);
        using var subtitlePaint = CreateTextPaint(TypefaceRegular, 12.6f * Scale, new SKColor(0xE4, 0xE4, 0xE7), SKTextAlign.Left);
        using var datePaint = CreateTextPaint(TypefaceSemiBold, 13.8f * Scale, new SKColor(0xF3, 0xF4, 0xF6), SKTextAlign.Right);
        using var totalsPaint = CreateTextPaint(TypefaceRegular, 11.4f * Scale, new SKColor(0xE4, 0xE4, 0xE7), SKTextAlign.Right);
        using var badgePaint = CreateTextPaint(TypefaceSemiBold, 10.4f * Scale, SKColors.White, SKTextAlign.Center);

        bool hasBadge = badgeAlert != AlertMode.None;
        string badgeText = hasBadge ? badgeAlert switch
        {
            AlertMode.EmergencyGav => "ГАВ",
            AlertMode.SpecialSgav => "СГАВ",
            AlertMode.LocalRepair => "РЕМОНТ",
            _ => string.Empty
        } : string.Empty;

        float badgeX = 0f, badgeW = 0f;
        if (hasBadge)
        {
            float badgeTextW = badgePaint.MeasureText(badgeText) / Scale;
            badgeW = Math.Max(42f, badgeTextW + 14f);
            badgeX = 288f - badgeW;

            var badgeFill = badgeAlert == AlertMode.LocalRepair
                ? new SKColor(0x85, 0x4D, 0x0E)
                : new SKColor(0x99, 0x1B, 0x1B);
            var badgeBorder = badgeAlert == AlertMode.LocalRepair
                ? new SKColor(0xCA, 0x8A, 0x04)
                : new SKColor(0xDC, 0x26, 0x26);

            var badgeRect = SKRect.Create(badgeX, 10f, badgeW, 20f);
            using var bFill = CreateFillPaint(badgeFill);
            using var bStroke = CreateStrokePaint(badgeBorder, 0.9f);
            canvas.DrawRoundRect(badgeRect, 5f, 5f, bFill);
            canvas.DrawRoundRect(badgeRect, 5f, 5f, bStroke);
        }

        // Pass 2: crisp untransformed text at final pixel size
        canvas.ResetMatrix();

        float rightTopReserve;
        float rightBottomReserve;

        if (hasBadge)
        {
            DrawAlignedText(canvas, badgeText, badgePaint, ScaledRect(badgeX, 10f, badgeW, 20f), useCapHeight: true);
            rightTopReserve = badgeW + 8f;
            rightBottomReserve = 0f;
        }
        else
        {
            float dateW = datePaint.MeasureText(dateText) / Scale;
            bool hasRightBottom = !string.IsNullOrEmpty(rightBottomShort);

            if (hasRightBottom)
            {
                float subtitleW = subtitlePaint.MeasureText(subtitle) / Scale;
                float fullW = !string.IsNullOrEmpty(rightBottomFull)
                    ? totalsPaint.MeasureText(rightBottomFull) / Scale
                    : float.MaxValue;

                string rightBottomText;
                float rightBottomW;
                if (!string.IsNullOrEmpty(rightBottomFull) && 12f + subtitleW + 12f + fullW <= 288f)
                {
                    rightBottomText = rightBottomFull;
                    rightBottomW = fullW;
                }
                else
                {
                    rightBottomText = rightBottomShort;
                    rightBottomW = totalsPaint.MeasureText(rightBottomShort) / Scale;
                }

                DrawAlignedText(canvas, dateText, datePaint, ScaledRect(186f, 8f, 102f, 23f), useCapHeight: true);
                DrawAlignedText(canvas, rightBottomText, totalsPaint, ScaledRect(110f, 30.5f, 178f, 19f), useCapHeight: false);
                rightTopReserve = dateW + 8f;
                rightBottomReserve = rightBottomW + 10f;
            }
            else
            {
                DrawAlignedText(canvas, dateText, datePaint, ScaledRect(200f, 17f, 88f, 24f), useCapHeight: true);
                rightTopReserve = dateW + 8f;
                rightBottomReserve = dateW + 8f;
            }
        }

        float titleMaxW = Math.Max(60f, 288f - 28f - rightTopReserve) * Scale;
        float subtitleMaxW = Math.Max(60f, 288f - 12f - rightBottomReserve) * Scale;

        string safeTitle = Ellipsize(title, titlePaint, titleMaxW);
        string safeSubtitle = Ellipsize(subtitle, subtitlePaint, subtitleMaxW);

        DrawAlignedText(canvas, safeTitle, titlePaint, ScaledRect(28f, 8f, titleMaxW / Scale, 23f), useCapHeight: false);
        DrawAlignedText(canvas, safeSubtitle, subtitlePaint, ScaledRect(12f, 30.5f, subtitleMaxW / Scale, 19f), useCapHeight: false);

        return EncodePngDataUri(surface);
    }

    private static string RenderDayBlocksPng(
        DaySchedule schedule,
        int highlightHour,
        bool isSecondHalf,
        int startBlock,
        int rowCount)
    {
        const int rowHeight = 34;
        const int rowGap = 5;
        const float pillStart = 72f;
        const float pillStep = 36.8f;
        const float pillWidth = 33f;
        const float pillHeight = 24f;

        int logicalHeight = rowCount * rowHeight + (rowCount - 1) * rowGap + 2;
        var info = new SKImageInfo((int)(LogicalWidth * Scale), (int)(logicalHeight * Scale), SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);

        // Pass 1: vector rows, icons, hour pills
        canvas.Scale(Scale, Scale);
        for (int i = 0; i < rowCount; i++)
        {
            int block = startBlock + i;
            float ry = 1f + i * (rowHeight + rowGap);
            float cy = ry + rowHeight / 2f;
            bool isCurrentBlock = highlightHour >= 0 && block == highlightHour / 6;

            var rowFill = isCurrentBlock
                ? new SKColor(0x30, 0x34, 0x3C)
                : new SKColor(0x26, 0x28, 0x2C);
            var rowBorder = isCurrentBlock
                ? new SKColor(0xA1, 0xA1, 0xAA)
                : new SKColor(0x35, 0x38, 0x3F);

            var rowRect = SKRect.Create(1f, ry, 298f, rowHeight);
            using (var rFill = CreateFillPaint(rowFill))
            using (var rStroke = CreateStrokePaint(rowBorder, isCurrentBlock ? 1f : 0.75f))
            {
                canvas.DrawRoundRect(rowRect, 7f, 7f, rFill);
                canvas.DrawRoundRect(rowRect, 7f, 7f, rStroke);
            }

            DrawPeriodIcon(canvas, block, cy, rowFill);

            for (int offset = 0; offset < 6; offset++)
            {
                int hour = block * 6 + offset;
                HourState state = hour < schedule.Hours.Length ? schedule.Hours[hour] : HourState.Unknown;
                bool isCurrent = highlightHour >= 0 && hour == highlightHour;

                float px = pillStart + offset * pillStep;
                float py = ry + 5f;
                var pillRect = SKRect.Create(px, py, pillWidth, pillHeight);

                if (state is HourState.FirstHalfOff or HourState.SecondHalfOff)
                {
                    // FirstHalfOff ("second" у JSON) = :00–:30 без світла (ліворуч червона, праворуч зелена)
                    // SecondHalfOff ("first" у JSON) = :00–:30 є світло (ліворуч зелена, праворуч червона)
                    HourState leftState = state == HourState.FirstHalfOff ? HourState.Off : HourState.On;
                    HourState rightState = state == HourState.FirstHalfOff ? HourState.On : HourState.Off;

                    bool activeLeft = isCurrent && !isSecondHalf;
                    bool activeRight = isCurrent && isSecondHalf;

                    var (leftFill, leftBorder) = GetPillColors(leftState, activeLeft);
                    var (rightFill, rightBorder) = GetPillColors(rightState, activeRight);
                    float midX = px + pillWidth / 2f;

                    using (var rr = new SKRoundRect(pillRect, 5f, 5f))
                    {
                        canvas.Save();
                        canvas.ClipRoundRect(rr, SKClipOperation.Intersect, antialias: true);

                        using (var lFill = CreateFillPaint(leftFill))
                        {
                            canvas.DrawRect(SKRect.Create(px, py, pillWidth / 2f + 0.35f, pillHeight), lFill);
                        }

                        using (var rFill = CreateFillPaint(rightFill))
                        {
                            canvas.DrawRect(SKRect.Create(midX, py, pillWidth / 2f + 0.5f, pillHeight), rFill);
                        }

                        using (var divPen = CreateStrokePaint(
                            isCurrent ? new SKColor(0xFF, 0xFF, 0xFF, 0x55) : new SKColor(0x18, 0x18, 0x1B, 0x70),
                            0.75f))
                        {
                            canvas.DrawLine(midX, py, midX, py + pillHeight, divPen);
                        }

                        canvas.Restore();
                    }

                    if (isCurrent)
                    {
                        using var pStroke = CreateStrokePaint(SKColors.White, 1.25f);
                        canvas.DrawRoundRect(pillRect, 5f, 5f, pStroke);
                    }
                    else
                    {
                        canvas.Save();
                        canvas.ClipRect(SKRect.Create(px - 1f, py - 1f, pillWidth / 2f + 1f, pillHeight + 2f), SKClipOperation.Intersect, antialias: false);
                        using (var lStroke = CreateStrokePaint(leftBorder, 0.75f))
                        {
                            canvas.DrawRoundRect(pillRect, 5f, 5f, lStroke);
                        }
                        canvas.Restore();

                        canvas.Save();
                        canvas.ClipRect(SKRect.Create(midX, py - 1f, pillWidth / 2f + 1.5f, pillHeight + 2f), SKClipOperation.Intersect, antialias: false);
                        using (var rStroke = CreateStrokePaint(rightBorder, 0.75f))
                        {
                            canvas.DrawRoundRect(pillRect, 5f, 5f, rStroke);
                        }
                        canvas.Restore();
                    }
                }
                else
                {
                    var (pillFill, pillBorder) = GetPillColors(state, isCurrent);
                    using var pFill = CreateFillPaint(pillFill);
                    using var pStroke = CreateStrokePaint(pillBorder, isCurrent ? 1.25f : 0.75f);
                    canvas.DrawRoundRect(pillRect, 5f, 5f, pFill);
                    canvas.DrawRoundRect(pillRect, 5f, 5f, pStroke);
                }

                if (isCurrent)
                {
                    using var tri = new SKPath();
                    tri.MoveTo(px + 4.2f, cy - 2.9f);
                    tri.LineTo(px + 4.2f, cy + 2.9f);
                    tri.LineTo(px + 7.8f, cy);
                    tri.Close();
                    using var whiteFill = CreateFillPaint(SKColors.White);
                    canvas.DrawPath(tri, whiteFill);
                }
            }
        }

        // Pass 2: crisp untransformed text
        canvas.ResetMatrix();

        using var labelNormalPaint = CreateTextPaint(TypefaceRegular, 12.6f * Scale, new SKColor(0xE4, 0xE4, 0xE7), SKTextAlign.Left);
        using var labelActivePaint = CreateTextPaint(TypefaceSemiBold, 12.6f * Scale, SKColors.White, SKTextAlign.Left);
        using var hourPaint = CreateTextPaint(TypefaceMedium, 12.8f * Scale, new SKColor(0xF3, 0xF4, 0xF6), SKTextAlign.Center);
        using var hourUnknownPaint = CreateTextPaint(TypefaceRegular, 12.8f * Scale, new SKColor(0xA1, 0xA1, 0xAA), SKTextAlign.Center);
        using var hourActivePaint = CreateTextPaint(TypefaceSemiBold, 12.3f * Scale, SKColors.White, SKTextAlign.Center);

        for (int i = 0; i < rowCount; i++)
        {
            int block = startBlock + i;
            float ry = 1f + i * (rowHeight + rowGap);
            bool isCurrentBlock = highlightHour >= 0 && block == highlightHour / 6;

            DrawAlignedText(
                canvas,
                PeriodNames[block],
                isCurrentBlock ? labelActivePaint : labelNormalPaint,
                ScaledRect(25f, ry, 46f, rowHeight),
                useCapHeight: false);

            for (int offset = 0; offset < 6; offset++)
            {
                int hour = block * 6 + offset;
                HourState state = hour < schedule.Hours.Length ? schedule.Hours[hour] : HourState.Unknown;
                bool isCurrent = highlightHour >= 0 && hour == highlightHour;

                float px = pillStart + offset * pillStep;
                float py = ry + 5f;
                string hourText = hour.ToString("00", CultureInfo.InvariantCulture);

                if (isCurrent)
                {
                    DrawAlignedText(canvas, hourText, hourActivePaint, ScaledRect(px + 8.5f, py, 22.5f, pillHeight), useCapHeight: true);
                }
                else
                {
                    var paint = state == HourState.Unknown ? hourUnknownPaint : hourPaint;
                    DrawAlignedText(canvas, hourText, paint, ScaledRect(px, py, pillWidth, pillHeight), useCapHeight: true);
                }
            }
        }

        return EncodePngDataUri(surface);
    }

    private static string RenderRemainingIntervalsPng(DaySchedule schedule, int startSlot)
    {
        const float startX = 12f;
        const float usableW = LogicalWidth - 24f; // 276px inside x=1..299
        const float pillHeight = 23f;
        const float rowGap = 5f;
        const float firstRowY = 25f;

        HourState[] slots = ExpandToHalfHours(schedule);
        var segments = new List<(string Label, HourState State)>();

        int s = Math.Clamp(startSlot, 0, 47);
        while (s < 48)
        {
            HourState state = slots[s];
            int end = s + 1;
            while (end < 48 && slots[end] == state)
            {
                end++;
            }

            string label = (s % 2 == 0 && end % 2 == 0)
                ? $"{s / 2:00}–{end / 2:00}"
                : $"{FormatSlotTime(s)}–{FormatSlotTime(end)}";

            segments.Add((label, state));
            s = end;
        }

        using var labelPaint = CreateTextPaint(TypefaceRegular, 11.2f * Scale, new SKColor(0xB4, 0xB4, 0xBC), SKTextAlign.Left);
        using var pillPaint = CreateTextPaint(TypefaceMedium, 11.8f * Scale, new SKColor(0xF3, 0xF4, 0xF6), SKTextAlign.Center);
        using var pillUnknownPaint = CreateTextPaint(TypefaceRegular, 11.8f * Scale, new SKColor(0xA1, 0xA1, 0xAA), SKTextAlign.Center);

        var pillWidths = new List<float>(segments.Count);
        float totalW = 0f;
        foreach (var seg in segments)
        {
            float textW = pillPaint.MeasureText(seg.Label) / Scale;
            float w = MathF.Max(46f, textW + 14f);
            pillWidths.Add(w);
            totalW += w;
        }

        bool useChevrons = segments.Count > 1 && totalW + (segments.Count - 1) * 14f <= usableW;
        float gap = useChevrons ? 14f : 6f;

        var placed = new List<(float X, float Y, float W, HourState State, string Label)>(segments.Count);
        var chevrons = new List<(float MidX, float MidY)>();

        float cursorX = startX;
        int row = 0;

        for (int i = 0; i < segments.Count; i++)
        {
            float w = pillWidths[i];
            if (i > 0 && cursorX + w > startX + usableW + 0.1f)
            {
                row++;
                cursorX = startX;
            }

            float py = firstRowY + row * (pillHeight + rowGap);
            placed.Add((cursorX, py, w, segments[i].State, segments[i].Label));

            if (useChevrons && i < segments.Count - 1)
            {
                chevrons.Add((cursorX + w + gap / 2f, py + pillHeight / 2f));
            }

            cursorX += w + gap;
        }

        int rowCount = Math.Max(1, row + 1);
        float containerH = (firstRowY - 1f) + rowCount * pillHeight + (rowCount - 1) * rowGap + 8f;
        int logicalHeight = (int)MathF.Ceiling(containerH + 2f);

        var info = new SKImageInfo((int)(LogicalWidth * Scale), (int)(logicalHeight * Scale), SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);

        // Pass 1: container, colored pills, chevrons
        canvas.Scale(Scale, Scale);
        var containerRect = SKRect.Create(1f, 1f, 298f, containerH);
        using (var bgFill = CreateFillPaint(new SKColor(0x26, 0x28, 0x2C)))
        using (var bgStroke = CreateStrokePaint(new SKColor(0x35, 0x38, 0x3F), 0.75f))
        {
            canvas.DrawRoundRect(containerRect, 7f, 7f, bgFill);
            canvas.DrawRoundRect(containerRect, 7f, 7f, bgStroke);
        }

        foreach (var item in placed)
        {
            var (pillFill, pillBorder) = GetPillColors(item.State, isCurrent: false);
            var pillRect = SKRect.Create(item.X, item.Y, item.W, pillHeight);
            using var pFill = CreateFillPaint(pillFill);
            using var pStroke = CreateStrokePaint(pillBorder, 0.75f);
            canvas.DrawRoundRect(pillRect, 5f, 5f, pFill);
            canvas.DrawRoundRect(pillRect, 5f, 5f, pStroke);
        }

        if (chevrons.Count > 0)
        {
            using var chevPen = CreateStrokePaint(new SKColor(0x71, 0x71, 0x7A), 1.25f);
            foreach (var (midX, midY) in chevrons)
            {
                using var path = new SKPath();
                path.MoveTo(midX - 1.8f, midY - 3.0f);
                path.LineTo(midX + 1.5f, midY);
                path.LineTo(midX - 1.8f, midY + 3.0f);
                canvas.DrawPath(path, chevPen);
            }
        }

        // Pass 2: crisp untransformed text
        canvas.ResetMatrix();
        DrawAlignedText(canvas, "Далі сьогодні", labelPaint, ScaledRect(startX, 6.5f, usableW, 15f), useCapHeight: false);

        if (placed.Count == 0)
        {
            DrawAlignedText(canvas, "Немає даних", pillUnknownPaint, ScaledRect(startX, firstRowY, usableW, pillHeight), useCapHeight: false);
        }
        else
        {
            foreach (var item in placed)
            {
                var paint = item.State == HourState.Unknown ? pillUnknownPaint : pillPaint;
                DrawAlignedText(canvas, item.Label, paint, ScaledRect(item.X, item.Y, item.W, pillHeight), useCapHeight: true);
            }
        }

        return EncodePngDataUri(surface);
    }

    private static string FormatSlotTime(int slot) =>
        $"{slot / 2:00}:{(slot % 2) * 30:00}";

    private static string RenderLegendPng(bool includePossible, bool includeHalfHour)
    {
        const int logicalHeight = 20;
        bool compactLabels = includePossible || includeHalfHour;

        var items = new List<(string Label, HourState? State, bool IsActive, bool IsHalf)>
        {
            ("Є світло", HourState.On, false, false),
            (compactLabels ? "ГПВ" : "Відключення", HourState.Off, false, false)
        };

        if (includeHalfHour)
        {
            items.Add(("30 хв", null, false, true));
        }

        if (includePossible)
        {
            items.Add(("Можл.", HourState.Possible, false, false));
        }

        items.Add(("Зараз", null, true, false));

        using var textPaint = CreateTextPaint(TypefaceRegular, 11.2f * Scale, new SKColor(0xC4, 0xC4, 0xCC), SKTextAlign.Left);

        const float swatchGap = 5f;
        var widths = new List<float>(items.Count);
        float sumW = 0f;

        foreach (var item in items)
        {
            float swatchW = item.IsActive ? 14f : item.IsHalf ? 12f : 10f;
            float textW = textPaint.MeasureText(item.Label) / Scale;
            float itemW = swatchW + swatchGap + textW;
            widths.Add(itemW);
            sumW += itemW;
        }

        float itemGap = compactLabels ? 12f : 18f;
        if (items.Count > 1 && sumW + (items.Count - 1) * itemGap > LogicalWidth - 8f)
        {
            itemGap = MathF.Max(6f, (LogicalWidth - 8f - sumW) / (items.Count - 1));
        }

        float totalW = sumW + (items.Count - 1) * itemGap;
        float startX = MathF.Max(2f, (LogicalWidth - totalW) / 2f);
        float cy = logicalHeight / 2f;

        var info = new SKImageInfo((int)(LogicalWidth * Scale), (int)(logicalHeight * Scale), SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);

        // Pass 1: color swatches and active-hour mini pill
        canvas.Scale(Scale, Scale);
        float cursorX = startX;
        var textPositions = new List<(float X, float W, string Label)>(items.Count);

        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            float swatchW = item.IsActive ? 14f : item.IsHalf ? 12f : 10f;

            if (item.IsActive)
            {
                var pillRect = SKRect.Create(cursorX, cy - 5f, swatchW, 10f);
                using var pFill = CreateFillPaint(new SKColor(0x38, 0x3C, 0x45));
                using var pStroke = CreateStrokePaint(SKColors.White, 0.9f);
                canvas.DrawRoundRect(pillRect, 2.5f, 2.5f, pFill);
                canvas.DrawRoundRect(pillRect, 2.5f, 2.5f, pStroke);

                using var tri = new SKPath();
                tri.MoveTo(cursorX + 5.2f, cy - 2.6f);
                tri.LineTo(cursorX + 5.2f, cy + 2.6f);
                tri.LineTo(cursorX + 8.8f, cy);
                tri.Close();
                using var whiteFill = CreateFillPaint(SKColors.White);
                canvas.DrawPath(tri, whiteFill);
            }
            else if (item.IsHalf)
            {
                var chipRect = SKRect.Create(cursorX, cy - 5f, swatchW, 10f);
                float midX = cursorX + swatchW / 2f;

                using (var rr = new SKRoundRect(chipRect, 3f, 3f))
                {
                    canvas.Save();
                    canvas.ClipRoundRect(rr, SKClipOperation.Intersect, antialias: true);
                    using (var lFill = CreateFillPaint(new SKColor(0x6A, 0x32, 0x3C)))
                    {
                        canvas.DrawRect(SKRect.Create(cursorX, cy - 5f, swatchW / 2f + 0.35f, 10f), lFill);
                    }
                    using (var rFill = CreateFillPaint(new SKColor(0x1E, 0x5C, 0x49)))
                    {
                        canvas.DrawRect(SKRect.Create(midX, cy - 5f, swatchW / 2f + 0.5f, 10f), rFill);
                    }
                    canvas.Restore();
                }

                using var cStroke = CreateStrokePaint(new SKColor(0x71, 0x71, 0x7A), 0.8f);
                canvas.DrawRoundRect(chipRect, 3f, 3f, cStroke);
            }
            else
            {
                var (chipFill, chipBorder) = item.State switch
                {
                    HourState.On => (new SKColor(0x1E, 0x5C, 0x49), new SKColor(0x2D, 0x7D, 0x65)),
                    HourState.Off => (new SKColor(0x6A, 0x32, 0x3C), new SKColor(0x8C, 0x43, 0x4F)),
                    HourState.Possible => (new SKColor(0x69, 0x53, 0x22), new SKColor(0x96, 0x76, 0x32)),
                    _ => (new SKColor(0x38, 0x3B, 0x42), new SKColor(0x4B, 0x4F, 0x58))
                };

                var chipRect = SKRect.Create(cursorX, cy - 5f, swatchW, 10f);
                using var cFill = CreateFillPaint(chipFill);
                using var cStroke = CreateStrokePaint(chipBorder, 0.8f);
                canvas.DrawRoundRect(chipRect, 3f, 3f, cFill);
                canvas.DrawRoundRect(chipRect, 3f, 3f, cStroke);
            }

            float textX = cursorX + swatchW + swatchGap;
            float textW = widths[i] - swatchW - swatchGap;
            textPositions.Add((textX, textW + 2f, item.Label));
            cursorX += widths[i] + itemGap;
        }

        // Pass 2: crisp untransformed labels
        canvas.ResetMatrix();
        foreach (var tp in textPositions)
        {
            DrawAlignedText(canvas, tp.Label, textPaint, ScaledRect(tp.X, 0f, tp.W, logicalHeight), useCapHeight: false);
        }

        return EncodePngDataUri(surface);
    }

    private static (SKColor Fill, SKColor Border) GetPillColors(HourState state, bool isCurrent) => state switch
    {
        HourState.On => isCurrent
            ? (new SKColor(0x25, 0x68, 0x54), SKColors.White)
            : (new SKColor(0x1B, 0x4D, 0x3E), new SKColor(0x26, 0x6B, 0x56)),
        HourState.Off => isCurrent
            ? (new SKColor(0x76, 0x38, 0x43), SKColors.White)
            : (new SKColor(0x56, 0x2A, 0x32), new SKColor(0x73, 0x38, 0x42)),
        HourState.Possible => isCurrent
            ? (new SKColor(0x73, 0x5B, 0x28), SKColors.White)
            : (new SKColor(0x56, 0x44, 0x1E), new SKColor(0x7A, 0x60, 0x2A)),
        _ => isCurrent
            ? (new SKColor(0x48, 0x4C, 0x55), SKColors.White)
            : (new SKColor(0x38, 0x3B, 0x42), new SKColor(0x4B, 0x4F, 0x58))
    };

    private static void DrawStatusIcon(SKCanvas canvas, HourState current)
    {
        switch (current)
        {
            case HourState.On:
                {
                    using var path = new SKPath();
                    path.MoveTo(12f, 19.5f);
                    path.LineTo(15.2f, 22.7f);
                    path.LineTo(21.2f, 15.7f);
                    using var pen = CreateStrokePaint(SKColors.White, 2f);
                    canvas.DrawPath(path, pen);
                    break;
                }
            case HourState.Off:
                {
                    using var pen = CreateStrokePaint(SKColors.White, 2f);
                    canvas.DrawLine(13f, 15.8f, 19.6f, 22.4f, pen);
                    canvas.DrawLine(19.6f, 15.8f, 13f, 22.4f, pen);
                    break;
                }
            case HourState.Possible:
                {
                    using var path = new SKPath();
                    path.MoveTo(11.5f, 19.2f);
                    path.CubicTo(13.2f, 15.2f, 14.8f, 15.2f, 16.5f, 19.2f);
                    path.CubicTo(18.2f, 23.2f, 19.8f, 23.2f, 21.5f, 19.2f);
                    using var pen = CreateStrokePaint(SKColors.White, 1.8f);
                    canvas.DrawPath(path, pen);
                    break;
                }
            default:
                {
                    using var dot = CreateFillPaint(new SKColor(0xD1, 0xD5, 0xDB));
                    canvas.DrawCircle(16.2f, 19.2f, 2.7f, dot);
                    break;
                }
        }
    }

    private static void DrawPeriodIcon(SKCanvas canvas, int block, float cy, SKColor rowFill)
    {
        switch (block)
        {
            case 0: // Ніч — crescent moon
                {
                    using var moon = CreateFillPaint(new SKColor(0xE2, 0xC1, 0x6E));
                    using var cut = CreateFillPaint(rowFill);
                    canvas.DrawCircle(16f, cy, 5.3f, moon);
                    canvas.DrawCircle(18.6f, cy - 1.5f, 4.7f, cut);
                    break;
                }
            case 1: // Ранок — sunrise over horizon
                {
                    using var rayPen = CreateStrokePaint(new SKColor(0xFB, 0xBF, 0x24), 1.2f);
                    canvas.DrawLine(16f, cy - 5.2f, 16f, cy - 3.6f, rayPen);
                    canvas.DrawLine(11.2f, cy - 3.2f, 12.3f, cy - 2.1f, rayPen);
                    canvas.DrawLine(20.8f, cy - 3.2f, 19.7f, cy - 2.1f, rayPen);

                    using var sunPath = new SKPath();
                    sunPath.AddArc(SKRect.Create(11.5f, cy - 2.7f, 9f, 9f), 180f, 180f);
                    sunPath.Close();
                    using var sunBrush = CreateFillPaint(new SKColor(0xFB, 0x92, 0x3C));
                    canvas.DrawPath(sunPath, sunBrush);

                    using var horizonBrush = CreateFillPaint(new SKColor(0x60, 0xA5, 0xFA));
                    canvas.DrawRoundRect(SKRect.Create(10f, cy + 2.7f, 12f, 1.6f), 0.8f, 0.8f, horizonBrush);
                    break;
                }
            case 2: // День — sun
                {
                    using var sunColor = CreateFillPaint(new SKColor(0xFB, 0xBF, 0x24));
                    canvas.DrawCircle(16f, cy, 3.2f, sunColor);

                    using var rayPen = CreateStrokePaint(new SKColor(0xFB, 0xBF, 0x24), 1.15f);
                    for (int i = 0; i < 8; i++)
                    {
                        double angle = i * Math.PI / 4.0;
                        float x1 = 16f + (float)(Math.Cos(angle) * 4.6);
                        float y1 = cy + (float)(Math.Sin(angle) * 4.6);
                        float x2 = 16f + (float)(Math.Cos(angle) * 6.0);
                        float y2 = cy + (float)(Math.Sin(angle) * 6.0);
                        canvas.DrawLine(x1, y1, x2, y2, rayPen);
                    }
                    break;
                }
            default: // Вечір — dusk cityscape
                {
                    using var sky = CreateFillPaint(new SKColor(0x43, 0x38, 0xCA));
                    using var moonDot = CreateFillPaint(new SKColor(0xFD, 0xE6, 0x8A));
                    using var bldg1 = CreateFillPaint(new SKColor(0x1E, 0x1B, 0x4B));
                    using var bldg2 = CreateFillPaint(new SKColor(0x31, 0x2E, 0x81));

                    canvas.DrawRoundRect(SKRect.Create(10.5f, cy - 4.8f, 11f, 9.6f), 2.4f, 2.4f, sky);
                    canvas.DrawCircle(14.2f, cy - 1.8f, 1.4f, moonDot);
                    canvas.DrawRect(SKRect.Create(11.8f, cy + 1.2f, 3f, 3.6f), bldg1);
                    canvas.DrawRect(SKRect.Create(15.8f, cy + 0.1f, 4f, 4.7f), bldg2);
                    break;
                }
        }
    }

    private static SKPaint CreateFillPaint(SKColor color) => new()
    {
        Color = color,
        Style = SKPaintStyle.Fill,
        IsAntialias = true
    };

    private static SKPaint CreateStrokePaint(SKColor color, float width) => new()
    {
        Color = color,
        Style = SKPaintStyle.Stroke,
        StrokeWidth = width,
        StrokeCap = SKStrokeCap.Round,
        StrokeJoin = SKStrokeJoin.Round,
        IsAntialias = true
    };

    private static SKPaint CreateTextPaint(SKTypeface typeface, float textSize, SKColor color, SKTextAlign align) => new()
    {
        Typeface = typeface,
        TextSize = textSize,
        Color = color,
        TextAlign = align,
        IsAntialias = true,
        SubpixelText = true,
        LcdRenderText = false,
        HintingLevel = SKPaintHinting.Slight
    };

    private static void DrawAlignedText(SKCanvas canvas, string text, SKPaint paint, SKRect rect, bool useCapHeight)
    {
        if (string.IsNullOrEmpty(text))
            return;

        paint.GetFontMetrics(out SKFontMetrics fm);
        float baselineY = useCapHeight
            ? rect.MidY + (Math.Abs(fm.CapHeight) > 0.1f ? Math.Abs(fm.CapHeight) : Math.Abs(fm.Ascent) * 0.72f) / 2f
            : rect.MidY - (fm.Ascent + fm.Descent) / 2f;

        float x = paint.TextAlign switch
        {
            SKTextAlign.Center => rect.MidX,
            SKTextAlign.Right => rect.Right,
            _ => rect.Left
        };

        canvas.DrawText(text, x, baselineY, paint);
    }

    private static string Ellipsize(string text, SKPaint paint, float maxWidth)
    {
        if (string.IsNullOrEmpty(text) || paint.MeasureText(text) <= maxWidth)
            return text;

        const string ellipsis = "…";
        float ellW = paint.MeasureText(ellipsis);
        if (ellW >= maxWidth)
            return ellipsis;

        int len = text.Length;
        while (len > 0 && paint.MeasureText(text[..len]) + ellW > maxWidth)
            len--;

        return len > 0 ? text[..len].TrimEnd() + ellipsis : ellipsis;
    }

    private static SKRect ScaledRect(float x, float y, float w, float h) =>
        SKRect.Create(x * Scale, y * Scale, w * Scale, h * Scale);

    private static string EncodePngDataUri(SKSurface surface)
    {
        using SKImage image = surface.Snapshot();
        using SKData data = image.Encode(SKEncodedImageFormat.Png, 100);
        return "data:image/png;base64," + Convert.ToBase64String(data.ToArray());
    }

    private static string GetOrCreatePng(string key, Func<string> factory)
    {
        if (PngCache.TryGetValue(key, out string? cached))
            return cached;

        if (PngCache.Count >= MaxCacheEntries)
            PngCache.Clear();

        string created = factory();
        PngCache[key] = created;
        return created;
    }

    private static JsonObject CreateImageElement(string dataUri, string spacing) => new()
    {
        ["type"] = "Image",
        ["url"] = dataUri,
        ["size"] = "stretch",
        ["spacing"] = spacing
    };

    private static JsonObject BuildDaySectionHeader(string title, string rightHint)
    {
        var columns = new JsonArray
        {
            new JsonObject
            {
                ["type"] = "Column",
                ["width"] = "stretch",
                ["items"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "TextBlock",
                        ["text"] = title,
                        ["weight"] = "bolder",
                        ["size"] = "small",
                        ["wrap"] = false
                    }
                }
            }
        };

        if (!string.IsNullOrEmpty(rightHint))
        {
            columns.Add(new JsonObject
            {
                ["type"] = "Column",
                ["width"] = "auto",
                ["items"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "TextBlock",
                        ["text"] = rightHint,
                        ["size"] = "small",
                        ["isSubtle"] = true,
                        ["horizontalAlignment"] = "right",
                        ["wrap"] = false
                    }
                }
            });
        }

        return new JsonObject
        {
            ["type"] = "ColumnSet",
            ["spacing"] = "small",
            ["columns"] = columns
        };
    }

    private static bool HasPossibleHours(PowerScheduleSnapshot snapshot)
    {
        bool todayHas = snapshot.Today.IsPublished && snapshot.Today.Hours.Any(h => h == HourState.Possible);
        bool tomorrowHas = snapshot.Tomorrow is { IsPublished: true } && snapshot.Tomorrow.Hours.Any(h => h == HourState.Possible);
        return todayHas || tomorrowHas;
    }

    private static bool HasHalfHours(PowerScheduleSnapshot snapshot)
    {
        bool todayHas = snapshot.Today.IsPublished &&
            snapshot.Today.Hours.Any(h => h is HourState.FirstHalfOff or HourState.SecondHalfOff);
        bool tomorrowHas = snapshot.Tomorrow is { IsPublished: true } &&
            snapshot.Tomorrow.Hours.Any(h => h is HourState.FirstHalfOff or HourState.SecondHalfOff);
        return todayHas || tomorrowHas;
    }

    private static JsonObject BuildFooter(PowerScheduleSnapshot snapshot, bool showTomorrow = true)
    {
        string sourceText = snapshot.SourceUpdatedText ?? $"дані: {snapshot.FetchedAt:HH:mm}";
        string updated = snapshot.IsFromCache ? $"{sourceText} (кеш)" : sourceText;

        var columns = new JsonArray
        {
            new JsonObject
            {
                ["type"] = "Column",
                ["width"] = "stretch",
                ["items"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "TextBlock",
                        ["text"] = updated,
                        ["size"] = "small",
                        ["isSubtle"] = true,
                        ["wrap"] = false
                    }
                }
            }
        };

        if (showTomorrow)
        {
            string tomorrow = snapshot.Tomorrow is { IsPublished: true }
                ? $"Завтра: {snapshot.Tomorrow.Date:dd.MM}"
                : "Завтра: очікується";

            columns.Add(new JsonObject
            {
                ["type"] = "Column",
                ["width"] = "auto",
                ["items"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "TextBlock",
                        ["text"] = tomorrow,
                        ["size"] = "small",
                        ["isSubtle"] = true,
                        ["horizontalAlignment"] = "right",
                        ["wrap"] = false
                    }
                }
            });
        }

        return new JsonObject
        {
            ["type"] = "ColumnSet",
            ["spacing"] = "small",
            ["columns"] = columns
        };
    }

    private static JsonObject BuildCompactAlertBadge(PowerScheduleSnapshot snapshot)
    {
        string label = snapshot.AlertMode switch
        {
            AlertMode.EmergencyGav => "⚠️ Діє ГАВ",
            AlertMode.SpecialSgav => "🚨 Діє СГАВ",
            AlertMode.LocalRepair => "🔧 Локальний ремонт",
            _ => string.Empty
        };

        string color = snapshot.AlertMode == AlertMode.LocalRepair ? "warning" : "attention";

        return new JsonObject
        {
            ["type"] = "Container",
            ["style"] = "emphasis",
            ["minHeight"] = "28px",
            ["verticalContentAlignment"] = "center",
            ["spacing"] = "small",
            ["items"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "ColumnSet",
                    ["spacing"] = "none",
                    ["columns"] = new JsonArray
                    {
                        SpacerCol("6px"),
                        new JsonObject
                        {
                            ["type"] = "Column",
                            ["width"] = "stretch",
                            ["spacing"] = "none",
                            ["items"] = new JsonArray
                            {
                                new JsonObject
                                {
                                    ["type"] = "TextBlock",
                                    ["text"] = label,
                                    ["color"] = color,
                                    ["weight"] = "bolder",
                                    ["size"] = "small",
                                    ["wrap"] = true
                                }
                            }
                        },
                        SpacerCol("6px")
                    }
                }
            }
        };
    }

    private static JsonObject BuildAlertBanner(PowerScheduleSnapshot snapshot)
    {
        string color = snapshot.AlertMode == AlertMode.LocalRepair ? "warning" : "attention";
        string icon = snapshot.AlertMode switch
        {
            AlertMode.EmergencyGav => "⚠️",
            AlertMode.SpecialSgav => "🚨",
            AlertMode.LocalRepair => "🔧",
            _ => "ℹ️"
        };

        string title = string.IsNullOrWhiteSpace(snapshot.AlertTitle)
            ? "Аварійне обмеження"
            : snapshot.AlertTitle;

        var textItems = new JsonArray
        {
            new JsonObject
            {
                ["type"] = "TextBlock",
                ["text"] = $"{icon} {title}",
                ["color"] = color,
                ["weight"] = "bolder",
                ["size"] = "small",
                ["wrap"] = true
            }
        };

        if (!string.IsNullOrWhiteSpace(snapshot.AlertDetails))
        {
            textItems.Add(new JsonObject
            {
                ["type"] = "TextBlock",
                ["text"] = snapshot.AlertDetails,
                ["size"] = "small",
                ["isSubtle"] = true,
                ["spacing"] = "none",
                ["wrap"] = true
            });
        }

        return new JsonObject
        {
            ["type"] = "Container",
            ["style"] = "emphasis",
            ["minHeight"] = "36px",
            ["verticalContentAlignment"] = "center",
            ["spacing"] = "small",
            ["items"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "ColumnSet",
                    ["spacing"] = "none",
                    ["columns"] = new JsonArray
                    {
                        SpacerCol("6px"),
                        new JsonObject
                        {
                            ["type"] = "Column",
                            ["width"] = "stretch",
                            ["spacing"] = "none",
                            ["items"] = textItems
                        },
                        SpacerCol("6px")
                    }
                }
            }
        };
    }

    private static JsonObject BuildUnpublishedBanner(string text)
    {
        return new JsonObject
        {
            ["type"] = "Container",
            ["style"] = "emphasis",
            ["minHeight"] = "36px",
            ["verticalContentAlignment"] = "center",
            ["spacing"] = "small",
            ["items"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "ColumnSet",
                    ["spacing"] = "none",
                    ["columns"] = new JsonArray
                    {
                        SpacerCol("6px"),
                        new JsonObject
                        {
                            ["type"] = "Column",
                            ["width"] = "stretch",
                            ["spacing"] = "none",
                            ["items"] = new JsonArray
                            {
                                new JsonObject
                                {
                                    ["type"] = "TextBlock",
                                    ["text"] = text,
                                    ["size"] = "small",
                                    ["isSubtle"] = true,
                                    ["wrap"] = true
                                }
                            }
                        },
                        SpacerCol("6px")
                    }
                }
            }
        };
    }

    private static JsonObject SpacerCol(string width) => new()
    {
        ["type"] = "Column",
        ["width"] = width,
        ["spacing"] = "none",
        ["items"] = new JsonArray()
    };

    private static string BuildDailyCountersText(DaySchedule schedule)
    {
        HourState[] slots = ExpandToHalfHours(schedule);
        int onHalf = 0, offHalf = 0, possibleHalf = 0;

        for (int i = 0; i < slots.Length; i++)
        {
            switch (slots[i])
            {
                case HourState.On: onHalf++; break;
                case HourState.Off: offHalf++; break;
                case HourState.Possible: possibleHalf++; break;
            }
        }

        if (onHalf == 0 && offHalf == 0 && possibleHalf == 0)
            return string.Empty;

        var parts = new List<string>
        {
            $"{FormatHalfHours(onHalf)}г є",
            $"{FormatHalfHours(offHalf)}г ні"
        };

        if (possibleHalf > 0)
        {
            parts.Add($"{FormatHalfHours(possibleHalf)}г ?");
        }

        return string.Join(" · ", parts);
    }

    private static string FormatHalfHours(int halfHourCount) =>
        (halfHourCount / 2.0).ToString("0.#", CultureInfo.InvariantCulture);

    private static JsonObject CreateCardRoot(JsonArray body) => new()
    {
        ["$schema"] = "http://adaptivecards.io/schemas/adaptive-card.json",
        ["type"] = "AdaptiveCard",
        ["version"] = "1.5",
        ["body"] = body
    };
}