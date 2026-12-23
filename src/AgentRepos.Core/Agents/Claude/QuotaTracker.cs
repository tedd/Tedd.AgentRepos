using System.Text.Json;
using AgentRepos.Core.Model;

namespace AgentRepos.Core.Agents.Claude;

/// <summary>
/// Quota from two sources: the app's file has a used percentage without a reset time, and a refused request in a transcript has the reset time.
/// The weekly windows end at the same hour of the week, so the next reset can be projected.
/// A model can have its own weekly limit. It says nothing about the other models, so it is a window of its own.
/// </summary>
sealed class QuotaTracker
{
    const string Key = "quota", WrittenKey = "quota.written", ModelPrefix = "seven_day_";
    const long Week = 7 * 24 * 3600;
    readonly Lock _lock = new();
    QuotaState _s;

    public QuotaTracker(IAgentIndex index) => _s = ClaudeJson.Parse(index.GetState(Key), ClaudeJson.Default.QuotaState) ?? new();

    /// <summary>Stores a batch. Refused requests are stored with the lines they came from; the lock keeps the newest value when two threads commit.</summary>
    public void Commit(IAgentIndex index, ImportBatch batch, List<(string Type, long Reset, long At)> rejected)
    {
        if (rejected.Count == 0) { index.Commit(batch); return; }
        lock (_lock)
        {
            var s = _s;
            foreach (var (type, reset, at) in rejected)
                if (type is "seven_day" or "seven_day_overage_included") s = s with { WeeklyReset = Math.Max(s.WeeklyReset, reset), WeeklyAt = Math.Max(s.WeeklyAt, at) };
                else if (type.StartsWith(ModelPrefix, StringComparison.Ordinal) && type[ModelPrefix.Length..] is { Length: > 0 } model)
                    s = s with { Models = s.Models.SetItem(model, s.Models.TryGetValue(model, out var m) ? new(Math.Max(m.Reset, reset), Math.Max(m.At, at)) : new(reset, at)) };
                else if (type == "five_hour") s = s with { FiveHourReset = Math.Max(s.FiveHourReset, reset), FiveHourAt = Math.Max(s.FiveHourAt, at) };
            if (s != _s) batch.State[Key] = JsonSerializer.Serialize(s, ClaudeJson.Default.QuotaState);
            index.Commit(batch);
            _s = s;
        }
    }

    internal static long NextWeeklyReset(long last, long now) => last > now ? last : last + ((now - last) / Week + 1) * Week;

    /// <summary>Writes the readings when one of them changed, also when only a reset time has passed.</summary>
    public void Finish(IAgentIndex index, string? usageFile, DateTimeOffset now)
    {
        long sec = now.ToUnixTimeSeconds();
        var b = new ImportBatch();
        var (percent, sampleAt) = usageFile is null ? (null, 0L) : LastSample(usageFile);
        if (sampleAt > 0 || _s.WeeklyReset > 0)
        {
            // A newer figure under 100 % wins: the limit was raised or reset since the refused request.
            bool reached = _s.WeeklyReset > sec && !(sampleAt > _s.WeeklyAt && percent < 100);
            long next = _s.WeeklyReset == 0 ? 0 : NextWeeklyReset(_s.WeeklyReset, sec);
            // A sample from before the last reset says nothing about this week.
            bool old = sampleAt > 0 && next > 0 && sampleAt / 1000 < next - Week;
            b.Quota.Add(new("weekly", "Weekly", old ? null : percent, next == 0 ? null : DateTimeOffset.FromUnixTimeSeconds(next), next > _s.WeeklyReset, reached,
                DateTimeOffset.FromUnixTimeMilliseconds(Math.Max(sampleAt, _s.WeeklyAt)),
                reached ? "Claude refused a request because a weekly limit was reached." : old ? "No figure since the last reset." : "Figure of the Claude app. Another limit can apply first."));
        }
        foreach (var (model, limit) in _s.Models.OrderBy(m => m.Key, StringComparer.Ordinal))
        {
            var name = char.ToUpperInvariant(model[0]) + model[1..].Replace('_', ' ');
            bool reached = limit.Reset > sec;
            b.Quota.Add(new("weekly_" + model, "Weekly, " + name, null, DateTimeOffset.FromUnixTimeSeconds(limit.Reset), false, reached, DateTimeOffset.FromUnixTimeMilliseconds(limit.At),
                reached ? $"Claude refused a request because the weekly limit of {name} was reached. Other models can still work." : "Known only when Claude refuses a request."));
        }
        if (_s.FiveHourReset > 0)
        {
            bool reached = _s.FiveHourReset > sec;
            b.Quota.Add(new("five_hour", "5 hours", null, DateTimeOffset.FromUnixTimeSeconds(_s.FiveHourReset), false, reached, DateTimeOffset.FromUnixTimeMilliseconds(_s.FiveHourAt),
                reached ? "Claude refused a request because the 5-hour limit was reached." : "Known only when Claude refuses a request."));
        }
        var written = string.Join('\n', b.Quota);
        if (b.Quota.Count == 0 || written == index.GetState(WrittenKey)) return;
        b.State[WrittenKey] = written;
        index.Commit(b);
    }

    /// <summary>The newest sample. "sd" is the percentage that is used, most likely of the seven-day window.</summary>
    static (double? Percent, long At) LastSample(string path)
    {
        var bytes = SmallFile.Read(path, 2);
        if (bytes.Length == 0) return (null, 0);
        try
        {
            using var d = JsonDocument.Parse(bytes);
            double? percent = null; long at = 0;
            if (d.RootElement.ValueKind == JsonValueKind.Object && d.RootElement.TryGetProperty("samples", out var samples) && samples.ValueKind == JsonValueKind.Array)
                foreach (var s in samples.EnumerateArray())
                    if (s.ValueKind == JsonValueKind.Object && s.TryGetProperty("t", out var t) && t.ValueKind == JsonValueKind.Number && t.TryGetInt64(out var ms) && ms >= at
                        && s.TryGetProperty("u", out var u) && u.ValueKind == JsonValueKind.Object && u.TryGetProperty("sd", out var sd) && sd.ValueKind == JsonValueKind.Number && sd.GetDouble() is >= 0 and <= 100 and var p)
                    { at = ms; percent = p; }
            return (percent, at);
        }
        catch (JsonException) { return (null, 0); }
    }
}
