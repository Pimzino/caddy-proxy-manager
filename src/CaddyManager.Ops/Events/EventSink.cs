using CaddyManager.Core;
using CaddyManager.Core.Models;
using Microsoft.Extensions.Logging;

namespace CaddyManager.Ops.Events;

/// <summary>Read-only view of which alert keys are currently "active" (raised and not yet recovered).</summary>
internal interface IAlertState
{
    bool IsActive(string key);
    IReadOnlyList<string> ActiveKeys(string prefix);
}

/// <summary>
/// Central event pipeline: persist → Windows Event Log → notifications (SMTP/webhook) for enabled alert rules.
/// A problem that lasts is recorded again at most every <see cref="RecordInterval"/> and sent again at most once per
/// repeat time of its alert rule. Recovery notices are sent once when a previously active key recovers.
/// Raise() never throws and never blocks on network I/O.
/// </summary>
internal sealed class EventSink(
    IStore store,
    INotifier notifier,
    IEventLogWriter eventLog,
    TimeProvider time,
    ILogger<EventSink> logger) : IEventSink, IAlertState
{
    public const string NotificationCategory = "notification";

    /// <summary>Repeats of an open problem are recorded at most this often (or as often as its rule sends, if that is more).</summary>
    internal static readonly TimeSpan RecordInterval = TimeSpan.FromMinutes(30);

    private sealed class KeyState
    {
        public DateTime LastRaisedAt;
        public EventSeverity LastSeverity;
        public bool Active;
        public string? AlertRule;
        /// <summary>Last notification since the problem opened; null = none, or its delivery failed.</summary>
        public DateTime? NotifiedAt;
        public EventSeverity NotifiedSeverity;
    }

    private readonly object _lock = new();
    private Dictionary<string, KeyState>? _keys;
    private readonly HashSet<string> _unknownRulesLogged = new(StringComparer.OrdinalIgnoreCase);
    private int _pending;

    /// <summary>Number of notification/event-log dispatches still in flight (for diagnostics/tests).</summary>
    public int PendingDispatches => Volatile.Read(ref _pending);

    public void Raise(EventSeverity severity, string category, string message, string? details = null, string? key = null, string? alertRule = null)
    {
        try
        {
            RaiseCore(severity, category, message, details, key, alertRule);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not record event {Category}: {Message}", category, message);
        }
    }

    private void RaiseCore(EventSeverity severity, string category, string message, string? details, string? key, string? alertRule)
    {
        var settings = LoadSettings();
        var now = time.GetUtcNow().UtcDateTime;
        var shouldNotify = false;
        // Never notify about notification failures.
        var canNotify = category != NotificationCategory && (notifier is not Notifier || Notifier.HasEnabledChannel(settings));

        if (!string.IsNullOrEmpty(key))
        {
            lock (_lock)
            {
                var keys = EnsureKeys();
                keys.TryGetValue(key, out var st);
                if (severity == EventSeverity.Recovered)
                {
                    if (st is null || !st.Active)
                    {
                        logger.LogDebug("Ignoring recovery for {Key}: no active alert", key);
                        return;
                    }
                    alertRule ??= st.AlertRule;
                    st.Active = false;
                    st.LastSeverity = EventSeverity.Recovered;
                    st.LastRaisedAt = now;
                    st.NotifiedAt = null;
                    shouldNotify = canNotify && settings.SendRecoveryNotices && IsRuleEnabled(settings, alertRule);
                }
                else
                {
                    var repeat = RepeatInterval(settings, alertRule);
                    var record = repeat < RecordInterval ? repeat : RecordInterval;
                    if (st is not null && st.LastSeverity != EventSeverity.Recovered && now - st.LastRaisedAt < record &&
                        Rank(severity) <= Rank(st.LastSeverity))
                    {
                        logger.LogDebug("Suppressed event {Key} (recorded less than {Minutes} min ago): {Message}", key, record.TotalMinutes, message);
                        return;
                    }
                    st ??= keys[key] = new KeyState();
                    st.LastRaisedAt = now;
                    st.LastSeverity = severity;
                    st.Active = severity is EventSeverity.Warning or EventSeverity.Error;
                    st.AlertRule = alertRule ?? st.AlertRule;
                    // 1% early is on time: checks run at intervals of their own, and a "daily" reminder must not slip to the next one.
                    if (canNotify && IsRuleEnabled(settings, alertRule) &&
                        (st.NotifiedAt is not { } last || now - last >= repeat * 0.99 || Rank(severity) > Rank(st.NotifiedSeverity)))
                    {
                        shouldNotify = true;
                        st.NotifiedAt = now;
                        st.NotifiedSeverity = severity;
                    }
                }
            }
        }
        else if (severity != EventSeverity.Recovered)
        {
            shouldNotify = canNotify && IsRuleEnabled(settings, alertRule);
        }

        var entry = new EventEntry
        {
            Severity = severity,
            Category = category,
            Message = message,
            Details = details,
            Key = key,
            CreatedAt = now,
            UpdatedAt = now,
        };
        store.Col<EventEntry>().Insert(entry);

        var level = severity switch
        {
            EventSeverity.Error => LogLevel.Error,
            EventSeverity.Warning => LogLevel.Warning,
            _ => LogLevel.Information,
        };
        logger.Log(level, "Event [{Severity}] {Category}: {Message}{Key}", severity, category, message, key is null ? "" : $" (key {key})");

        var writeEventLog = settings.WriteWindowsEventLog && OperatingSystem.IsWindows();
        if (!shouldNotify && !writeEventLog) return;

        Interlocked.Increment(ref _pending);
        _ = Task.Run(async () =>
        {
            try
            {
                if (writeEventLog) eventLog.Write(entry);
                if (shouldNotify) await NotifyAsync(entry);
            }
            finally
            {
                Interlocked.Decrement(ref _pending);
            }
        });
    }

    private async Task NotifyAsync(EventEntry entry)
    {
        List<string> errors;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            errors = notifier is Notifier rich
                ? await rich.SendEventAsync(entry, cts.Token)
                : await notifier.SendAsync(NotificationFormatter.Subject(entry, Environment.MachineName),
                    NotificationFormatter.PlainText(entry, Environment.MachineName, null), cts.Token);
        }
        catch (Exception ex)
        {
            errors = [ex.Message];
        }

        var s = LoadSettings();
        var channels = (s.SmtpEnabled ? 1 : 0) + (s.WebhookEnabled && !string.IsNullOrWhiteSpace(s.WebhookUrl) ? 1 : 0);
        if (errors.Count == 0 || errors.Count < channels)
        {
            try
            {
                entry.Notified = errors.Count == 0;
                entry.PartlyNotified = !entry.Notified;
                store.Col<EventEntry>().Update(entry);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not mark event {Id} as notified", entry.Id);
            }
            if (errors.Count == 0) return;
        }
        else if (entry.Key is not null)
            // Nobody was told: do not wait a whole repeat time, send again when the problem is next recorded.
            lock (_lock)
                if (EnsureKeys().TryGetValue(entry.Key, out var st) && st.NotifiedAt == entry.CreatedAt) st.NotifiedAt = null;

        logger.LogWarning("Notification for event {Id} failed: {Errors}", entry.Id, string.Join("; ", errors));
        // Recorded without an alert rule so it can never trigger another notification.
        Raise(EventSeverity.Warning, NotificationCategory, "Notification delivery failed",
            $"Event: {entry.Message}\n" + string.Join("\n", errors), key: "notification-failure");
    }

    public bool IsActive(string key)
    {
        lock (_lock)
            return EnsureKeys().TryGetValue(key, out var st) && st.Active;
    }

    public IReadOnlyList<string> ActiveKeys(string prefix)
    {
        lock (_lock)
            return EnsureKeys().Where(kv => kv.Value.Active && kv.Key.StartsWith(prefix, StringComparison.Ordinal))
                .Select(kv => kv.Key).ToList();
    }

    /// <summary>Latest time an event with this key was recorded (null if never / since retention).</summary>
    public DateTime? LastRaisedAt(string key)
    {
        lock (_lock)
            return EnsureKeys().TryGetValue(key, out var st) ? st.LastRaisedAt : null;
    }

    /// <summary>Rebuild alert state from persisted events so recovery notices survive manager restarts.</summary>
    private Dictionary<string, KeyState> EnsureKeys()
    {
        if (_keys is not null) return _keys;
        var keys = new Dictionary<string, KeyState>(StringComparer.Ordinal);
        try
        {
            foreach (var e in store.Col<EventEntry>().Find(e => e.Key != null).OrderBy(e => e.CreatedAt))
            {
                if (e.Key is null) continue;
                if (!keys.TryGetValue(e.Key, out var st)) keys[e.Key] = st = new KeyState();
                st.LastRaisedAt = e.CreatedAt;
                st.LastSeverity = e.Severity;
                st.Active = e.Severity is EventSeverity.Warning or EventSeverity.Error;
                if (e.Severity == EventSeverity.Recovered) st.NotifiedAt = null;
                else if (e.Notified || e.PartlyNotified) (st.NotifiedAt, st.NotifiedSeverity) = (e.CreatedAt, e.Severity);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not load previous alert state; starting with no active alerts");
        }
        return _keys = keys;
    }

    private NotificationSettings LoadSettings()
    {
        try { return store.GetSettings<NotificationSettings>(); }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not read notification settings; using defaults");
            return new NotificationSettings();
        }
    }

    private static int Rank(EventSeverity s) => s switch
    {
        EventSeverity.Error => 3,
        EventSeverity.Warning => 2,
        EventSeverity.Info => 1,
        _ => 0,
    };

    /// <summary>
    /// How often a lasting problem is sent again. Only these rules have a problem the monitor keeps finding; the events of
    /// the others are sent once, or each stand for a new attempt that failed.
    /// </summary>
    internal static TimeSpan RepeatInterval(NotificationSettings s, string? alertRule) => alertRule?.ToLowerInvariant() switch
    {
        "caddydown" => TimeSpan.FromMinutes(Math.Max(0, s.RepeatCaddyDownMinutes)),
        "upstreamunhealthy" => TimeSpan.FromMinutes(Math.Max(0, s.RepeatUpstreamUnhealthyMinutes)),
        "certificateexpiry" => TimeSpan.FromMinutes(Math.Max(0, s.RepeatCertificateExpiryMinutes)),
        _ => RecordInterval,
    };

    /// <summary>
    /// Maps an alertRule name to its NotificationSettings toggle. null/unknown = no notification.
    /// "backupFailure" (scheduled backup failed) shares the "configuration failure" toggle: both mean the
    /// server's configuration may not be recoverable/applied and need an administrator.
    /// </summary>
    internal bool IsRuleEnabled(NotificationSettings s, string? alertRule)
    {
        if (string.IsNullOrEmpty(alertRule)) return false;
        bool? enabled = alertRule.ToLowerInvariant() switch
        {
            "caddydown" => s.AlertCaddyDown,
            "configfailure" => s.AlertConfigFailure,
            "backupfailure" => s.AlertConfigFailure,
            "upstreamunhealthy" => s.AlertUpstreamUnhealthy,
            "certificateexpiry" => s.AlertCertificateExpiry,
            "updateavailable" => s.AlertUpdateAvailable,
            "readinessfailure" => s.AlertReadinessFailure,
            "serveroffline" => s.AlertServerOffline,
            _ => null,
        };
        if (enabled is null)
        {
            lock (_unknownRulesLogged)
                if (_unknownRulesLogged.Add(alertRule))
                    logger.LogWarning("Unknown alert rule '{Rule}' — events using it are recorded but not notified", alertRule);
            return false;
        }
        return enabled.Value;
    }
}
