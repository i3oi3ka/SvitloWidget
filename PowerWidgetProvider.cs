using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Windows.Widgets.Providers;

namespace VinnytsiaLightWidget;

public sealed class PowerWidgetProvider : IWidgetProvider, IWidgetProvider2, IWidgetProviderErrors, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RenderInterval = TimeSpan.FromMinutes(1);

    private readonly IPowerDataSource _dataSource;
    private readonly string _appDataDir;
    private readonly string _stateFilePath;
    private readonly string _cacheFilePath;
    private readonly string _logFilePath;

    private readonly object _persistenceLock = new();
    private readonly object _logLock = new();
    private readonly ConcurrentDictionary<string, WidgetContext> _widgets = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, bool> _activeWidgets = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PowerScheduleSnapshot> _cache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastFetchAttempt = new(StringComparer.Ordinal);
    private readonly System.Threading.Timer _refreshTimer;

    private PersistedAppState _persistedState;
    private bool _disposed;

    public event Action<PowerScheduleSnapshot, DateTimeOffset>? SnapshotUpdated;

    public PowerWidgetProvider(IPowerDataSource? dataSource = null)
    {
        _dataSource = dataSource ?? new VinnytsiaPowerDataSource();
        _appDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "VinnytsiaLightWidget");
        Directory.CreateDirectory(_appDataDir);

        _stateFilePath = Path.Combine(_appDataDir, "state.json");
        _cacheFilePath = Path.Combine(_appDataDir, "cache.json");
        _logFilePath = Path.Combine(_appDataDir, "widget.log");

        _persistedState = LoadState();
        LoadCache();
        RecoverExistingWidgets();

        _refreshTimer = new System.Threading.Timer(OnRefreshTimerTick, null, RenderInterval, RenderInterval);
        Log("PowerWidgetProvider initialized.");
    }

    public void CreateWidget(WidgetContext widgetContext)
    {
        string widgetId = widgetContext.Id;
        _widgets[widgetId] = widgetContext;
        _activeWidgets[widgetId] = widgetContext.IsActive;

        EnsureWidgetState(widgetId, customState: null);
        Log($"CreateWidget: {widgetId} (size={widgetContext.Size}, active={widgetContext.IsActive})");

        _ = RefreshAndUpdateWidgetAsync(widgetContext, forceFetch: true);
    }

    public void DeleteWidget(string widgetId, string customState)
    {
        _widgets.TryRemove(widgetId, out _);
        _activeWidgets.TryRemove(widgetId, out _);

        lock (_persistenceLock)
        {
            _persistedState.Widgets.Remove(widgetId);
            SaveStateLocked();
        }

        Log($"DeleteWidget: {widgetId}");
    }

    public void OnActionInvoked(WidgetActionInvokedArgs actionInvokedArgs)
    {
        WidgetContext context = actionInvokedArgs.WidgetContext;
        string widgetId = context.Id;
        _widgets[widgetId] = context;

        string verb = actionInvokedArgs.Verb ?? string.Empty;
        Log($"OnActionInvoked: {widgetId}, verb={verb}, data={actionInvokedArgs.Data}");

        switch (verb)
        {
            case "refresh":
                _ = RefreshAndUpdateWidgetAsync(context, forceFetch: true);
                break;

            case "open_queue_picker":
                UpdateWidgetState(widgetId, s => s.IsSelectingQueue = true);
                _ = RefreshAndUpdateWidgetAsync(context, forceFetch: false);
                break;

            case "cancel_queue_picker":
                UpdateWidgetState(widgetId, s => s.IsSelectingQueue = false);
                _ = RefreshAndUpdateWidgetAsync(context, forceFetch: false);
                break;

            case "select_queue":
                string? selectedQueue = TryExtractQueueId(actionInvokedArgs.Data);
                if (!string.IsNullOrWhiteSpace(selectedQueue) && PowerScheduleSnapshot.AllQueues.Contains(selectedQueue))
                {
                    UpdateWidgetState(widgetId, s =>
                    {
                        s.QueueId = selectedQueue;
                        s.IsSelectingQueue = false;
                        _persistedState.DefaultQueueId = selectedQueue;
                    });
                }
                else
                {
                    UpdateWidgetState(widgetId, s => s.IsSelectingQueue = false);
                }

                _ = RefreshAndUpdateWidgetAsync(context, forceFetch: true);
                break;

            default:
                _ = RefreshAndUpdateWidgetAsync(context, forceFetch: false);
                break;
        }
    }

    public void OnWidgetContextChanged(WidgetContextChangedArgs contextChangedArgs)
    {
        WidgetContext context = contextChangedArgs.WidgetContext;
        _widgets[context.Id] = context;
        _activeWidgets[context.Id] = context.IsActive;

        Log($"OnWidgetContextChanged: {context.Id}, size={context.Size}, active={context.IsActive}");
        _ = RefreshAndUpdateWidgetAsync(context, forceFetch: false);
    }

    public void Activate(WidgetContext widgetContext)
    {
        _widgets[widgetContext.Id] = widgetContext;
        _activeWidgets[widgetContext.Id] = true;
        EnsureWidgetState(widgetContext.Id, customState: null);

        Log($"Activate: {widgetContext.Id}");
        _ = RefreshAndUpdateWidgetAsync(widgetContext, forceFetch: true);
    }

    public void Deactivate(string widgetId)
    {
        _activeWidgets[widgetId] = false;
        Log($"Deactivate: {widgetId}");
    }

    public void OnCustomizationRequested(WidgetCustomizationRequestedArgs customizationRequestedArgs)
    {
        WidgetContext context = customizationRequestedArgs.WidgetContext;
        _widgets[context.Id] = context;
        Log($"OnCustomizationRequested: {context.Id}");

        UpdateWidgetState(context.Id, s => s.IsSelectingQueue = true);
        _ = RefreshAndUpdateWidgetAsync(context, forceFetch: false);
    }

    public void OnErrorInfoReported(WidgetErrorInfoReportedArgs errorInfoReportedArgs)
    {
        Log($"WidgetBoard Error ({errorInfoReportedArgs.WidgetContext.Id}): {errorInfoReportedArgs.ErrorJson}");
    }

    private void RecoverExistingWidgets()
    {
        try
        {
            WidgetInfo[] existing = WidgetManager.GetDefault().GetWidgetInfos();
            foreach (WidgetInfo info in existing)
            {
                WidgetContext ctx = info.WidgetContext;
                _widgets[ctx.Id] = ctx;
                _activeWidgets[ctx.Id] = ctx.IsActive;
                EnsureWidgetState(ctx.Id, info.CustomState);
                Log($"Recovered widget: {ctx.Id}, size={ctx.Size}, active={ctx.IsActive}");
            }
        }
        catch (Exception ex)
        {
            Log($"RecoverExistingWidgets skipped/failed: {ex.Message}");
        }
    }

    private void OnRefreshTimerTick(object? state)
    {
        if (_disposed)
        {
            return;
        }

        _ = RefreshAllAsync(forceFetch: false);
    }

    public async Task RefreshAllAsync(bool forceFetch)
    {
        if (_disposed)
        {
            return;
        }

        DateTimeOffset now = DateTimeOffset.Now;
        string primaryQueue = GetDefaultQueueId();

        bool needFetchPrimary = forceFetch ||
                                !_lastFetchAttempt.TryGetValue(primaryQueue, out DateTimeOffset lastPrimary) ||
                                now - lastPrimary >= RefreshInterval;

        PowerScheduleSnapshot primarySnap = await GetSnapshotAsync(primaryQueue, needFetchPrimary).ConfigureAwait(false);
        SnapshotUpdated?.Invoke(primarySnap, DateTimeOffset.Now);

        foreach (KeyValuePair<string, WidgetContext> entry in _widgets)
        {
            if (!_activeWidgets.TryGetValue(entry.Key, out bool isActive) || !isActive)
            {
                continue;
            }

            string queueId = GetUserStateCopy(entry.Key).QueueId;
            bool needFetch = forceFetch ||
                             !_lastFetchAttempt.TryGetValue(queueId, out DateTimeOffset lastAttempt) ||
                             now - lastAttempt >= RefreshInterval;

            _ = RefreshAndUpdateWidgetAsync(entry.Value, forceFetch: needFetch);
        }
    }

    private string GetDefaultQueueId()
    {
        lock (_persistenceLock)
        {
            return string.IsNullOrWhiteSpace(_persistedState.DefaultQueueId)
                ? "1.1"
                : _persistedState.DefaultQueueId;
        }
    }

    private async Task RefreshAndUpdateWidgetAsync(WidgetContext context, bool forceFetch)
    {
        try
        {
            WidgetUserState userState = GetUserStateCopy(context.Id);
            PowerScheduleSnapshot snapshot = await GetSnapshotAsync(userState.QueueId, forceFetch).ConfigureAwait(false);
            SnapshotUpdated?.Invoke(snapshot, DateTimeOffset.Now);

            string cardJson = AdaptiveCardBuilder.BuildCardJson(snapshot, userState, context.Size, DateTimeOffset.Now);

            var options = new WidgetUpdateRequestOptions(context.Id)
            {
                Template = cardJson,
                Data = "{}",
                CustomState = userState.QueueId
            };

            WidgetManager.GetDefault().UpdateWidget(options);

            UpdateWidgetState(context.Id, s => s.LastUpdated = DateTimeOffset.Now);
        }
        catch (Exception ex)
        {
            Log($"RefreshAndUpdateWidgetAsync error ({context.Id}): {ex}");
        }
    }

    private async Task<PowerScheduleSnapshot> GetSnapshotAsync(string queueId, bool forceFetch)
    {
        if (!forceFetch && _cache.TryGetValue(queueId, out PowerScheduleSnapshot? cached))
        {
            return cached;
        }

        _lastFetchAttempt[queueId] = DateTimeOffset.Now;

        try
        {
            PowerScheduleSnapshot fresh = await _dataSource.GetScheduleAsync(queueId).ConfigureAwait(false);
            _cache[queueId] = fresh;
            SaveCache();
            return fresh;
        }
        catch (Exception ex)
        {
            Log($"Fetch failed for queue {queueId}: {ex.Message}");
            if (_cache.TryGetValue(queueId, out PowerScheduleSnapshot? fallback))
            {
                return new PowerScheduleSnapshot
                {
                    QueueId = fallback.QueueId,
                    Today = fallback.Today,
                    Tomorrow = fallback.Tomorrow,
                    AlertMode = fallback.AlertMode,
                    AlertTitle = fallback.AlertTitle,
                    AlertDetails = fallback.AlertDetails,
                    FetchedAt = fallback.FetchedAt,
                    SourceUpdatedText = fallback.SourceUpdatedText,
                    SourceName = fallback.SourceName,
                    IsFromCache = true
                };
            }

            return new PowerScheduleSnapshot
            {
                QueueId = queueId,
                Today = new DaySchedule { Date = DateOnly.FromDateTime(DateTime.Now), IsPublished = false },
                FetchedAt = DateTimeOffset.Now,
                SourceName = "Помилка завантаження",
                IsFromCache = true
            };
        }
    }

    private WidgetUserState EnsureWidgetState(string widgetId, string? customState)
    {
        lock (_persistenceLock)
        {
            if (!_persistedState.Widgets.TryGetValue(widgetId, out WidgetUserState? state))
            {
                string initialQueue = !string.IsNullOrWhiteSpace(customState) &&
                                      PowerScheduleSnapshot.AllQueues.Contains(customState)
                    ? customState
                    : _persistedState.DefaultQueueId;

                state = new WidgetUserState { QueueId = initialQueue };
                _persistedState.Widgets[widgetId] = state;
                SaveStateLocked();
            }

            return state;
        }
    }

    private WidgetUserState GetUserStateCopy(string widgetId)
    {
        lock (_persistenceLock)
        {
            WidgetUserState state = EnsureWidgetState(widgetId, null);
            return new WidgetUserState
            {
                QueueId = state.QueueId,
                IsSelectingQueue = state.IsSelectingQueue,
                LastUpdated = state.LastUpdated
            };
        }
    }

    private void UpdateWidgetState(string widgetId, Action<WidgetUserState> mutator)
    {
        lock (_persistenceLock)
        {
            WidgetUserState state = EnsureWidgetState(widgetId, null);
            mutator(state);
            SaveStateLocked();
        }
    }

    private PersistedAppState LoadState()
    {
        try
        {
            if (File.Exists(_stateFilePath))
            {
                string json = File.ReadAllText(_stateFilePath);
                PersistedAppState? loaded = JsonSerializer.Deserialize<PersistedAppState>(json, JsonOptions);
                if (loaded is not null)
                {
                    return loaded;
                }
            }
        }
        catch (Exception ex)
        {
            Log($"LoadState failed: {ex.Message}");
        }

        return new PersistedAppState();
    }

    private void SaveStateLocked()
    {
        try
        {
            string json = JsonSerializer.Serialize(_persistedState, JsonOptions);
            File.WriteAllText(_stateFilePath, json);
        }
        catch (Exception ex)
        {
            Log($"SaveState failed: {ex.Message}");
        }
    }

    private void LoadCache()
    {
        try
        {
            if (!File.Exists(_cacheFilePath))
            {
                return;
            }

            string json = File.ReadAllText(_cacheFilePath);
            Dictionary<string, PowerScheduleSnapshot>? loaded =
                JsonSerializer.Deserialize<Dictionary<string, PowerScheduleSnapshot>>(json, JsonOptions);

            if (loaded is null)
            {
                return;
            }

            foreach (KeyValuePair<string, PowerScheduleSnapshot> entry in loaded)
            {
                _cache[entry.Key] = entry.Value;
            }
        }
        catch (Exception ex)
        {
            Log($"LoadCache failed: {ex.Message}");
        }
    }

    private void SaveCache()
    {
        lock (_persistenceLock)
        {
            try
            {
                Dictionary<string, PowerScheduleSnapshot> snapshotDict = new(_cache, StringComparer.Ordinal);
                string json = JsonSerializer.Serialize(snapshotDict, JsonOptions);
                File.WriteAllText(_cacheFilePath, json);
            }
            catch (Exception ex)
            {
                Log($"SaveCache failed: {ex.Message}");
            }
        }
    }

    private static string? TryExtractQueueId(string? dataJson)
    {
        if (string.IsNullOrWhiteSpace(dataJson))
        {
            return null;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(dataJson);
            if (doc.RootElement.TryGetProperty("queueId", out JsonElement prop) &&
                prop.ValueKind == JsonValueKind.String)
            {
                return prop.GetString();
            }
        }
        catch
        {
            // Ignore malformed action payload
        }

        return null;
    }

    private void Log(string message)
    {
        lock (_logLock)
        {
            try
            {
                string line = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}{Environment.NewLine}";
                File.AppendAllText(_logFilePath, line);
            }
            catch
            {
                // Logging must never crash provider
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _refreshTimer.Dispose();
        Log("PowerWidgetProvider disposed.");
    }
}