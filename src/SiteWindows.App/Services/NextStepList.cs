using System.Text.Json;

namespace SiteWindows.App.Services;

/// <summary>next_steps 分条清单的一条（CR-009：{"text":"...","done":0|1,"done_at":"ISO8601或空串"}，顺序即显示顺序）。</summary>
public sealed record NextStepEntry(string Text, bool Done, string DoneAt);

/// <summary>
/// next_steps JSON 的解析/序列化与新口径判定（CR-009）。
/// 电脑私有字段，不进同步协议；解析容错：空串/非法 JSON 一律按空清单处理。
/// </summary>
public static class NextStepList
{
    public static IReadOnlyList<NextStepEntry> Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<NextStepEntry>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return Array.Empty<NextStepEntry>();
            var list = new List<NextStepEntry>();
            foreach (var el in doc.RootElement.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                var text = el.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String
                    ? t.GetString() ?? ""
                    : "";
                if (string.IsNullOrWhiteSpace(text)) continue;
                var done = el.TryGetProperty("done", out var d) && d.ValueKind == JsonValueKind.Number
                           && d.TryGetInt32(out var di) && di == 1;
                var doneAt = el.TryGetProperty("done_at", out var da) && da.ValueKind == JsonValueKind.String
                    ? da.GetString() ?? ""
                    : "";
                list.Add(new NextStepEntry(text, done, doneAt));
            }
            return list;
        }
        catch (JsonException)
        {
            return Array.Empty<NextStepEntry>();
        }
    }

    /// <summary>由一组文本生成全新清单 JSON（全部 done=0、done_at=""）。空文本行已剔除。</summary>
    public static string Serialize(IEnumerable<string> texts)
    {
        var items = texts.Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => new Dictionary<string, object>
            {
                ["text"] = t.Trim(),
                ["done"] = 0,
                ["done_at"] = "",
            })
            .ToList();
        return JsonSerializer.Serialize(items);
    }

    /// <summary>由一组分条生成清单 JSON，保留勾选态（done/done_at）；空白文本行剔除，顺序即清单顺序。</summary>
    public static string SerializeEntries(IEnumerable<NextStepEntry> entries)
    {
        var items = entries.Where(e => !string.IsNullOrWhiteSpace(e.Text))
            .Select(e => new Dictionary<string, object>
            {
                ["text"] = e.Text.Trim(),
                ["done"] = e.Done ? 1 : 0,
                ["done_at"] = e.DoneAt,
            })
            .ToList();
        return JsonSerializer.Serialize(items);
    }

    public static bool HasSteps(string? json) => Parse(json).Count > 0;

    public static int IncompleteCount(string? json) => Parse(json).Count(s => !s.Done);

    /// <summary>勾选进度（已完成数, 总数），无分条时 (0,0)。</summary>
    public static (int Done, int Total) Progress(string? json)
    {
        var steps = Parse(json);
        return (steps.Count(s => s.Done), steps.Count);
    }

    /// <summary>新口径（01 定稿 CR-009）：next_action 与 next_steps 任一非空即「有下一步」。</summary>
    public static bool HasAnyNext(string? nextAction, string? nextSteps) =>
        !string.IsNullOrWhiteSpace(nextAction) || HasSteps(nextSteps);

    /// <summary>待补全「缺下一步」判定：仅未闭环生效，next_action 与 next_steps 均空。</summary>
    public static bool MissingNext(string? nextAction, string? nextSteps, bool isClosed) =>
        !isClosed && !HasAnyNext(nextAction, nextSteps);
}
