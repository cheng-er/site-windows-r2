using CommunityToolkit.WinUI.Notifications;
using SiteWindows.Core.Models;

namespace SiteWindows.App.Services;

public enum ToastActionKind
{
    Open,
    Postpone,
    Complete,
}

public sealed record ToastAction(
    ToastActionKind Kind,
    string ItemId,
    string DelayKind,
    string SourceToken);

/// <summary>W3-F 原生 Windows Toast；激活只转成 App 动作，业务写入仍由 MainViewModel 经 Core 完成。</summary>
public static class WindowsNotificationService
{
    private static readonly object ActivationGate = new();
    private static readonly Queue<ToastAction> PendingActivations = new();
    private static Action<ToastAction>? _activated;
    private static bool _initialized;

    public static event Action<ToastAction>? Activated
    {
        add
        {
            ToastAction[] pending;
            lock (ActivationGate)
            {
                _activated += value;
                pending = PendingActivations.ToArray();
                PendingActivations.Clear();
            }
            foreach (var action in pending) value?.Invoke(action);
        }
        remove
        {
            lock (ActivationGate) _activated -= value;
        }
    }

    public static bool WasCurrentProcessToastActivated() =>
        ToastNotificationManagerCompat.WasCurrentProcessToastActivated();

    public static void ClearHistoryForDemo() => ToastNotificationManagerCompat.History.Clear();

    public static string Serialize(ToastAction action) => string.Join('|',
        "toast",
        action.Kind.ToString(),
        Uri.EscapeDataString(action.ItemId),
        Uri.EscapeDataString(action.DelayKind),
        Uri.EscapeDataString(action.SourceToken));

    public static bool TryDeserialize(string payload, out ToastAction? action)
    {
        action = null;
        var parts = payload.Split('|');
        if (parts.Length != 5 || parts[0] != "toast" ||
            !Enum.TryParse<ToastActionKind>(parts[1], out var kind)) return false;
        action = new ToastAction(
            kind,
            Uri.UnescapeDataString(parts[2]),
            Uri.UnescapeDataString(parts[3]),
            Uri.UnescapeDataString(parts[4]));
        return true;
    }

    public static void Initialize()
    {
        if (_initialized) return;
        _initialized = true;
        ToastNotificationManagerCompat.OnActivated += OnActivated;
    }

    public static void Show(ReminderCandidate candidate)
    {
        var title = candidate.Kind == ReminderKind.Remind
            ? "⏰ 该开始准备"
            : "📌 今天到期";

        new ToastContentBuilder()
            .AddArgument("itemId", candidate.ItemId)
            .AddArgument("source", AppEnvironment.DataSourceToken)
            .AddText(title)
            .AddText(candidate.Summary)
            .AddComboBox(
                "delay",
                "推迟到",
                "hour",
                ("hour", "1 小时后"),
                ("tonight", "今晚 20:00"),
                ("tomorrow", "明早 08:00"))
            .AddButton(new ToastButton()
                .SetContent("打开")
                .AddArgument("action", "open"))
            .AddButton(new ToastButton()
                .SetContent("推迟")
                .AddArgument("action", "postpone"))
            .AddButton(new ToastButton()
                .SetContent("完成")
                .AddArgument("action", "complete"))
            .Show();
    }

    private static void OnActivated(ToastNotificationActivatedEventArgsCompat args)
    {
        var values = ParseArguments(args.Argument);
        if (!values.TryGetValue("itemId", out var itemId) || string.IsNullOrWhiteSpace(itemId)) return;
        values.TryGetValue("action", out var action);
        values.TryGetValue("source", out var sourceToken);
        var delay = args.UserInput.TryGetValue("delay", out var selected)
            ? selected?.ToString() ?? "hour"
            : "hour";

        var kind = action switch
        {
            "postpone" => ToastActionKind.Postpone,
            "complete" => ToastActionKind.Complete,
            _ => ToastActionKind.Open,
        };
        DispatchActivation(new ToastAction(kind, itemId, delay, sourceToken ?? ""));
    }

    private static void DispatchActivation(ToastAction action)
    {
        Action<ToastAction>? handler;
        lock (ActivationGate)
        {
            handler = _activated;
            if (handler is null)
            {
                PendingActivations.Enqueue(action);
                return;
            }
        }
        handler(action);
    }

    private static Dictionary<string, string> ParseArguments(string raw)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in raw.Split(['&', ';'], StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = part.IndexOf('=');
            var key = separator < 0 ? part : part[..separator];
            var value = separator < 0 ? "" : part[(separator + 1)..];
            result[Uri.UnescapeDataString(key)] = Uri.UnescapeDataString(value);
        }
        return result;
    }
}
