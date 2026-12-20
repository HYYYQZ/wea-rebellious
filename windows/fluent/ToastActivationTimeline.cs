using System;
using System.Collections.Generic;
using System.Linq;

namespace Wea.App;

// One bounded, in-memory diagnostic only. A late callback cannot switch events.
internal sealed class ToastActivationTimeline
{
    private Guid current;
    private readonly List<(DateTimeOffset Time, string Stage)> entries = new();
    internal void Begin(Guid eventId, DateTimeOffset at)
    {
        current = eventId;
        entries.Clear();
        Add(eventId, at, "准备 Show");
    }
    internal bool Add(Guid eventId, DateTimeOffset at, string stage)
    {
        if (eventId != current || current == Guid.Empty) return false;
        entries.Add((at, stage));
        if (entries.Count > 10) entries.RemoveAt(0);
        return true;
    }
    internal string Render() => "eventId=" + current.ToString("D") + "\n" +
        string.Join("\n", entries.OrderBy(e => e.Time).Select(e => e.Time.ToLocalTime().ToString("HH:mm:ss.fff") + " " + e.Stage));
    internal static string ClassifyMissing(bool present, long clickedTicks, long tokenDeadline, DateTimeOffset clickedUtc, DateTimeOffset messageDeadline)
    {
        if (clickedTicks > tokenDeadline || clickedUtc >= messageDeadline) return "点击时已过期";
        return present ? "待校验" : "记录不存在或已消费";
    }
}
