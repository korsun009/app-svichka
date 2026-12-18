using System.Text.Json;

namespace CodexAccountSwitcher.Core;

// The order belongs to a single local Codex home. Names are stable profile IDs, not user labels.
internal sealed record AutomationOptions(bool Enabled, int? FiveHour, int? Weekly, int? Monthly,
    string[] Order, bool ReturnOnReset, bool GreetOnReset)
{
    internal static string Key(string home) => "limits.automation.v1:" + Path.GetFullPath(home).ToUpperInvariant();
    internal static AutomationOptions? Read(SqliteAppDatabase db, string home) =>
        db.GetSetting(Key(home)) is { } raw ? JsonSerializer.Deserialize<AutomationOptions>(raw) : null;

    internal bool IsValid(IReadOnlySet<string> profiles) =>
        Order is not null && Order.Length <= profiles.Count && Order.All(profiles.Contains) &&
        Order.Distinct().Count() == Order.Length && FiveHour is null or >= 0 and <= 99 &&
        Weekly is null or >= 0 and <= 99 && Monthly is null or >= 0 and <= 99 &&
        (!Enabled || Order.Length >= 2 && (FiveHour ?? Weekly ?? Monthly) is not null);

    internal static bool IsIdle(ChatSessionSnapshot? snapshot) =>
        snapshot is { HasUncertainActivity: false } && snapshot.Chats.All(chat =>
            chat.Status is "idle" or "notLoaded" && chat.TurnStatus != "inProgress" && chat.ActiveFlags.Length == 0);
}

internal sealed record AutomationDecision(string? SwitchTo, string? Greet);

// Only quota observations and one-shot claims are persisted. No chat data or credentials.
internal sealed class AutomationState
{
    internal static string Key(string home) => "limits.observations.v1:" + Path.GetFullPath(home).ToUpperInvariant();
    internal static AutomationState Read(SqliteAppDatabase db, string home)
    {
        if (db.GetSetting(Key(home)) is not { } raw) return new();
        var value = JsonSerializer.Deserialize<AutomationState>(raw);
        return value is { Windows: not null } ? value : throw new JsonException();
    }

    internal void Save(SqliteAppDatabase db, string home)
    {
        var key = Key(home);
        var data = JsonSerializer.Serialize(this);
        if (db.GetSetting(key) != data) db.SetSetting(key, data);
    }

    public Dictionary<string, WindowHistory> Windows { get; set; } = new();
    public string? LastSource { get; set; }
    public string? LastTarget { get; set; }
    public DateTimeOffset? LastSwitch { get; set; }

    internal string? GreetingStatus(string fingerprint)
    {
        var week = Windows.GetValueOrDefault(fingerprint + ":weekly");
        var month = Windows.GetValueOrDefault(fingerprint + ":monthly");
        return week?.ClaimedAt > month?.ClaimedAt ? week.Outcome : month?.Outcome ?? week?.Outcome;
    }

    internal void GreetingFailed(string fingerprint)
    {
        foreach (var period in new[] { "weekly", "monthly" })
            if (Windows.GetValueOrDefault(fingerprint + ":" + period) is { Outcome: "checking" } window)
                window.Outcome = "failed";
    }

    internal void ClaimSwitch(string source, string target, DateTimeOffset at)
    {
        LastSource = source;
        LastTarget = target;
        LastSwitch = at;
        foreach (var window in Windows.Values) window.ReturnPending = false;
    }

    internal AutomationDecision Observe(AutomationOptions options, string? active,
        IReadOnlyDictionary<string, CodexUsageResult> cache, DateTimeOffset now)
    {
        var usable = cache.Where(x => x.Value.IsFresh(now) && x.Value.AccountFingerprint is not null)
            .ToDictionary(x => x.Key, x => x.Value);
        var returns = new HashSet<string>();
        string? greet = null;
        // Two profile names can represent a single OAuth account. Never start the same window twice.
        foreach (var group in usable.GroupBy(x => x.Value.AccountFingerprint!))
        {
            var (name, sample) = group.MaxBy(x => x.Value.FetchedAt);
            var windows = new List<WindowHistory>();
            foreach (var (period, reading, threshold) in Periods(sample, options))
            {
                var key = group.Key + ":" + period;
                if (!Windows.TryGetValue(key, out var history)) Windows[key] = history = new();
                history.Update(reading, sample.FetchedAt!.Value, options.GreetOnReset && period != "fiveHour",
                    options.Enabled && options.ReturnOnReset && threshold is not null);
                if (history.ReturnPending) returns.Add(group.Key);
                windows.Add(history);
            }
            if (greet is null && options.GreetOnReset && !sample.HasUnrecognizedWindows &&
                windows.All(window => window.Last is null || window.Last.PercentLeft > 0) &&
                windows.Any(window => window.Ready) &&
                !windows.Any(window => window.Last is not null && window.ClaimedAt is not null))
            {
                greet = name;
                foreach (var window in windows.Where(window => window.Ready))
                {
                    window.ClaimedAt = now;
                    window.Outcome = "checking";
                }
            }
        }

        string? Target()
        {
            if (!options.Enabled || active is null || !usable.TryGetValue(active, out var current)) return null;
            var index = Array.IndexOf(options.Order, active);
            if (index < 0 || current.FetchedAt <= LastSwitch || now - LastSwitch < TimeSpan.FromMinutes(1)) return null;

            bool Available(string name)
            {
                if (!usable.TryGetValue(name, out var candidate) || candidate.AccountFingerprint == current.AccountFingerprint ||
                    candidate.HasUnrecognizedWindows || candidate.FetchedAt <= LastSwitch) return false;
                var windows = Periods(candidate, options).Where(x => x.Window is not null).ToArray();
                return windows.Length != 0 && windows.All(x =>
                    x.Window!.PercentLeft > (x.Threshold ?? 0) && (x.Window.ResetAt is null || x.Window.ResetAt > now));
            }

            // Do not wrap merely because an earlier profile happens to be available.
            var earlier = options.Order.Take(index);
            if (options.ReturnOnReset && earlier.Any(name => Available(name) &&
                returns.Contains(usable[name].AccountFingerprint!))) return earlier.First(Available);
            if (!Periods(current, options).Any(x => x.Window?.PercentLeft <= x.Threshold &&
                (x.Window?.ResetAt is null || x.Window.ResetAt > now)))
            {
                if (LastSource == active && Periods(current, options).Any(x => x.Window?.PercentLeft > x.Threshold))
                    LastSource = LastTarget = null;
                return null;
            }
            var next = options.Order.Skip(index + 1).FirstOrDefault(Available);
            return LastSource == active && LastTarget == next ? null : next;
        }
        return new(Target(), greet);
    }

    private static (string Period, CodexUsageWindow? Window, int? Threshold)[] Periods(CodexUsageResult sample,
        AutomationOptions options) =>
        [("fiveHour", sample.FiveHour, options.FiveHour), ("weekly", sample.Weekly, options.Weekly),
            ("monthly", sample.Monthly, options.Monthly)];

    internal sealed class WindowHistory
    {
        public DateTimeOffset? LastAt { get; set; }
        public CodexUsageWindow? Last { get; set; }
        public bool ReturnPending { get; set; }
        public DateTimeOffset? SlidingSince { get; set; }
        public DateTimeOffset? InitialDeadline { get; set; }
        public DateTimeOffset? ClaimedAt { get; set; }
        public string? Outcome { get; set; }
        public DateTimeOffset? StableSince { get; set; }

        [System.Text.Json.Serialization.JsonIgnore]
        public bool Ready => SlidingSince is not null && ClaimedAt is null &&
            LastAt - SlidingSince >= TimeSpan.FromMinutes(15) &&
            Last?.ResetAt - InitialDeadline >= TimeSpan.FromMinutes(14);

        internal void Update(CodexUsageWindow? current, DateTimeOffset at, bool greet, bool allowReturn)
        {
            if (at <= LastAt) return;
            var full = current?.PercentLeft == 100 && current.ResetAt > at;
            var reset = full && Last?.PercentLeft is >= 0 and < 100 && Last.ResetAt is { } before &&
                current!.ResetAt > before && LastAt < before && (before <= at || at - LastAt <= TimeSpan.FromMinutes(30));
            if (reset)
            {
                ReturnPending = allowReturn;
                ClaimedAt = null;
                StableSince = null;
                Outcome = null;
                SlidingSince = greet ? at : null;
                InitialDeadline = current!.ResetAt;
            }
            else if (ClaimedAt is not null && Outcome == "checking" && at > ClaimedAt)
            {
                // A tiny greeting may round to 0% usage. A fixed expiry on subsequent reads is evidence too.
                if (current?.ResetAt is { } expiry && expiry == Last?.ResetAt && expiry > at)
                    StableSince ??= at;
                else StableSince = null;
                if (current?.PercentLeft < 100 || at - StableSince >= TimeSpan.FromMinutes(1)) Outcome = "confirmed";
                else if (at - ClaimedAt >= TimeSpan.FromMinutes(3)) Outcome = "unconfirmed";
            }
            else if (SlidingSince is { } start && (!greet || !full || at - LastAt > TimeSpan.FromSeconds(90) ||
                current!.ResetAt < Last?.ResetAt ||
                ((current.ResetAt!.Value - InitialDeadline!.Value) - (at - start)).Duration() > TimeSpan.FromSeconds(60)))
            {
                SlidingSince = null;
            }
            if (!allowReturn || current?.PercentLeft is null or <= 0) ReturnPending = false;
            LastAt = at;
            Last = current;
        }
    }
}
