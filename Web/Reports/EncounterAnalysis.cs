using LoggingWay.Contracts;
using MessagePack;
using Microsoft.Extensions.Caching.Memory;

namespace LoggingWayMaster.Web.Reports;

public readonly record struct Span(double Start, double End)
{
    public double Length => End - Start;
}

public sealed record ReportCast(double T, string Name, string Icon, bool Gcd, bool Heal);
// Time the GCD was lost between two GCDs, Clipped when oGCDs were weaved in between
public sealed record GcdIssue(double T, double Loss, bool Clipped);
public sealed record BuffLane(string Name, string Icon, IReadOnlyList<Span> Windows);
public sealed record AbilityRow(string Name, string Icon, string? Tag, int Casts, int Hits, long Damage, double Share, double? CritRate, double? DhRate)
{
    public long Average => Hits == 0 ? 0 : Damage / Hits;
}
public sealed record ChecklistItem(string Name, string Description, double Value, double Target, string Icon);
public enum Severity { Major, Medium, Minor }
public sealed record Suggestion(Severity Severity, string Icon, string Text, string Why);
public sealed record BuffShare(string Name, string Icon, int Hits, long Damage, double Share);

// Everything the report pages show that comes out of the uploaded events rather than the stored totals
public sealed class EncounterAnalysis
{
    public const double BucketSeconds = 5;

    // Encounters uploaded before the MessagePack format (or in a format this server does not read) only have their totals
    public static readonly EncounterAnalysis Unavailable = new() { Detailed = false };

    public bool Detailed { get; init; } = true;
    public double Duration { get; init; }
    public DateTime? StartedAt { get; init; }
    public long TotalDamage { get; init; }
    public IReadOnlyList<ReportCast> Casts { get; init; } = [];
    public IReadOnlyList<GcdIssue> GcdIssues { get; init; } = [];
    public IReadOnlyList<BuffLane> SelfBuffs { get; init; } = [];
    public IReadOnlyList<BuffLane> PartyBuffs { get; init; } = [];
    public IReadOnlyList<BuffLane> Dots { get; init; } = [];
    // Party buff windows merged together, shaded behind the casts and the DPS chart
    public IReadOnlyList<Span> BuffBands { get; init; } = [];
    public IReadOnlyList<Span> Downtime { get; init; } = [];
    public IReadOnlyList<double> Deaths { get; init; } = [];
    public double[] DpsSeries { get; init; } = [];
    public IReadOnlyList<AbilityRow> Abilities { get; init; } = [];
    public IReadOnlyList<ChecklistItem> Checklist { get; init; } = [];
    public IReadOnlyList<Suggestion> Suggestions { get; init; } = [];
    public IReadOnlyList<BuffShare> BuffShares { get; init; } = [];
    // Share of the player's damage that landed under at least one buff from someone else
    public double UnderPartyBuffs { get; init; }
    public int BaselineHits { get; init; }
}

// Decodes an upload and derives the report. Job agnostic: GCD uptime, damage over time upkeep, deaths and buff windows
// read the same for every job. Payloads never change, so results are cached per encounter
public sealed class EncounterAnalyzer(GameInfo game, IMemoryCache cache)
{
    private const uint Weakness = 43, BrinkOfDeath = 44, Medicated = 49;

    // Damage raising statuses other players put on you, PvE ids. Includes the ones PScore divides out (Encounters/PScore)
    private static readonly HashSet<uint> PartyBuffIds =
    [
        786, // Battle Litany
        141, // Battle Voice
        1297, // Embolden (party)
        1878, // Divination
        1822, // Technical Finish
        1185, // Brotherhood
        2703, // Searing Light
        2599, // Arcane Circle
        2722, 2964, // Radiant Finale
        3685, // Starry Muse
        1825, // Devilment, on the dance partner
        2216, // The Wanderer's Minuet
        2218, // Army's Paeon
    ];

    // Same, but sitting on the enemy
    private static readonly HashSet<uint> PartyDebuffIds =
    [
        1221, // Chain Stratagem
        3849, // Dokumori
    ];

    // Below this a gap between two GCDs is cast time jitter, not lost time
    private const double GcdTolerance = 0.25;
    // Even a triple weave delays the next GCD by less than this, longer gaps were idle whatever got weaved in them
    private const double MaxClip = 1.2;
    // A damage over time effect refreshed with more than this left wasted ticks
    private const double EarlyRefreshMargin = 4;

    public async Task<EncounterAnalysis> GetAsync(long encounterId, Func<Task<byte[]>> loadPayload)
    {
        var key = $"web:analysis:{encounterId}";
        if (cache.TryGetValue(key, out EncounterAnalysis? cached))
            return cached!;
        var analysis = Analyze(await loadPayload());
        cache.Set(key, analysis, new MemoryCacheEntryOptions { SlidingExpiration = TimeSpan.FromMinutes(30) });
        return analysis;
    }

    public EncounterAnalysis Analyze(byte[] payload)
    {
        EncounterUpload upload;
        try
        {
            upload = MessagePackSerializer.Deserialize<EncounterUpload>(payload, EncounterUpload.SerializerOptions);
        }
        catch (MessagePackSerializationException)
        {
            return EncounterAnalysis.Unavailable;
        }
        return upload.FormatVersion == EncounterUpload.CurrentFormatVersion ? Analyze(upload) : EncounterAnalysis.Unavailable;
    }

    private EncounterAnalysis Analyze(EncounterUpload upload)
    {
        var duration = upload.Info.DurationMs / 1000.0;
        var player = upload.Player.EntityId;
        var actors = upload.Actors.ToDictionary(a => a.EntityId);
        var mine = upload.Actors.Where(a => a.Flags.HasFlag(ActorFlags.Pet)).Select(a => a.EntityId).Append(player).ToHashSet();
        bool IsEnemy(uint id) => actors.TryGetValue(id, out var a) && a.Flags.HasFlag(ActorFlags.Enemy);
        static double S(uint ms) => ms / 1000.0;

        var downtime = Downtime(upload, duration, mine, IsEnemy);
        var (deaths, dead) = Deaths(upload, duration, player);
        var away = Union(downtime.Concat(dead));
        var uptime = Math.Max(0, duration - away.Sum(s => s.Length));

        // Casts. A hardcast's GCD starts when the cast starts, not when it resolves
        var damageSeqs = new HashSet<uint>();
        var healSeqs = new HashSet<uint>();
        foreach (var e in upload.Events)
        {
            if (e is Damage d && d.Source == player) damageSeqs.Add(d.Seq);
            else if (e is Heal h && h.Source == player) healSeqs.Add(h.Seq);
        }
        var casts = new List<(double Start, double T, ActionInfo? Action, ReportCast Cast, double CastTime)>();
        CastStarted? casting = null;
        foreach (var e in upload.Events)
        {
            switch (e)
            {
                case CastStarted c when c.Source == player:
                    casting = c;
                    break;
                case CastInterrupted c when c.Source == player:
                    casting = null;
                    break;
                case ActionUsed a when a.Source == player && a.Kind == ActionKind.Item:
                    var (itemName, itemIcon) = game.Item(a.ActionId);
                    casts.Add((S(a.T), S(a.T), null, new ReportCast(S(a.T), itemName, itemIcon, false, false), 0));
                    break;
                case ActionUsed a when a.Source == player && a.Kind == ActionKind.Action:
                    var action = game.Action(a.ActionId);
                    if (action.IsAutoAttack)
                        break;
                    var start = S(a.T);
                    var castTime = 0.0;
                    if (casting is not null && casting.ActionId == a.ActionId && a.T >= casting.T && a.T - casting.T <= casting.CastTimeMs + 1500)
                    {
                        start = S(casting.T);
                        castTime = S(casting.CastTimeMs);
                        casting = null;
                    }
                    var heal = healSeqs.Contains(a.Seq) && !damageSeqs.Contains(a.Seq);
                    casts.Add((start, S(a.T), action, new ReportCast(start, action.Name, action.Icon, action.IsGcd, heal), castTime));
                    break;
            }
        }

        // GCD uptime. The player's GCD is read off the casts themselves, which accounts for their speed and permanent haste
        var gcds = casts.Where(c => c.Action?.IsGcd == true).OrderBy(c => c.Start).ToList();
        var samples = new List<double>();
        for (var i = 0; i + 1 < gcds.Count; i++)
        {
            var interval = gcds[i + 1].Start - gcds[i].Start;
            if (Math.Abs(gcds[i].Action!.RecastSeconds - 2.5) < 0.05 && interval is >= 1.4 and <= 3.6 && !Overlaps(away, gcds[i].Start, gcds[i + 1].Start))
                samples.Add(interval);
        }
        samples.Sort();
        var baseGcd = samples.Count >= 5 ? samples[samples.Count / 2] : 2.5;
        var issues = new List<GcdIssue>();
        for (var i = 0; i + 1 < gcds.Count; i++)
        {
            var (a, b) = (gcds[i], gcds[i + 1]);
            if (Overlaps(away, a.Start, b.Start))
                continue;
            var recast = a.Action!.RecastSeconds > 0 ? baseGcd * a.Action.RecastSeconds / 2.5 : baseGcd;
            var expected = Math.Max(recast, a.CastTime);
            var loss = b.Start - a.Start - expected;
            if (loss <= GcdTolerance)
                continue;
            var weaved = casts.Any(c => c.Action?.IsGcd != true && c.T > a.T && c.T < b.Start);
            issues.Add(new GcdIssue(a.Start + expected, loss, weaved && loss <= MaxClip));
        }

        // Damage, per ability and over time
        var abilities = new Dictionary<(bool Tick, uint Id, bool Pet), AbilityTotals>();
        var buckets = new double[Math.Max(1, (int)Math.Ceiling(duration / EncounterAnalysis.BucketSeconds))];
        var playerCasts = upload.Events.OfType<ActionUsed>().Where(a => a.Source == player).GroupBy(a => a.ActionId).ToDictionary(g => g.Key, g => g.Count());
        var shares = new Dictionary<uint, (int Hits, long Damage)>();
        long totalDamage = 0, underBuffs = 0;
        var baselineHits = 0;
        foreach (var e in upload.Events)
        {
            switch (e)
            {
                case Damage d when mine.Contains(d.Source) && !d.Flags.HasFlag(HitFlags.Miss):
                    var totals = Totals(abilities, (false, d.ActionId, d.Source != player));
                    totals.Hits++;
                    totals.Damage += d.Amount;
                    if (d.Flags.HasFlag(HitFlags.Critical)) totals.Crits++;
                    if (d.Flags.HasFlag(HitFlags.DirectHit)) totals.DirectHits++;
                    totals.Seqs.Add(d.Seq);
                    totalDamage += d.Amount;
                    buckets[Math.Min(buckets.Length - 1, (int)(S(d.T) / EncounterAnalysis.BucketSeconds))] += d.Amount;

                    if (d.Source != player || d.SourceStatuses is null)
                        break;
                    if (!d.SourceStatuses.Any(s => s.StatusId is Medicated or Weakness or BrinkOfDeath))
                        baselineHits++;
                    var buffs = d.SourceStatuses.Where(s => s.Source != player && PartyBuffIds.Contains(s.StatusId))
                        .Concat((d.TargetStatuses ?? []).Where(s => s.Source != player && PartyDebuffIds.Contains(s.StatusId)))
                        .Select(s => s.StatusId).ToHashSet();
                    foreach (var id in buffs)
                    {
                        var share = shares.GetValueOrDefault(id);
                        shares[id] = (share.Hits + 1, share.Damage + d.Amount);
                    }
                    if (buffs.Count > 0)
                        underBuffs += d.Amount;
                    break;
                case Tick { Kind: TickKind.DamageOverTime } t when mine.Contains(t.Source):
                    var ticks = Totals(abilities, (true, t.StatusId, false));
                    ticks.Hits++;
                    ticks.Damage += t.Amount;
                    totalDamage += t.Amount;
                    buckets[Math.Min(buckets.Length - 1, (int)(S(t.T) / EncounterAnalysis.BucketSeconds))] += t.Amount;
                    break;
            }
        }

        var abilityRows = abilities.Select(kv =>
        {
            var ((tick, id, pet), totals) = (kv.Key, kv.Value);
            string name, icon;
            if (tick)
                (name, icon) = id == 0 ? ("Damage over time", GameIcons.Url(0)) : (game.Status(id).Name, game.Status(id).Icon);
            else
                (name, icon) = (game.Action(id).Name, game.Action(id).Icon);
            // Pets have no ActionUsed of their own we can count reliably, each distinct action sequence is one use
            var castCount = tick ? 0 : pet ? totals.Seqs.Count : playerCasts.GetValueOrDefault(id);
            return new AbilityRow(name, icon, tick ? "DoT" : pet ? "Pet" : null, castCount, totals.Hits, totals.Damage,
                totalDamage > 0 ? (double)totals.Damage / totalDamage : 0,
                tick ? null : (double)totals.Crits / totals.Hits, tick ? null : (double)totals.DirectHits / totals.Hits);
        }).OrderByDescending(a => a.Damage).ToList();

        // Status windows
        var windows = StatusWindows(upload, duration, out var refreshes);
        var dotIds = upload.Events.OfType<Tick>()
            .Where(t => t.Kind == TickKind.DamageOverTime && t.Source == player && t.StatusId != 0)
            .Select(t => t.StatusId).ToHashSet();

        var selfBuffs = windows
            .Where(w => w.Target == player && w.Source == player && w.Timed && !game.Status(w.StatusId).IsPermanent)
            .GroupBy(w => w.StatusId)
            .Select(g => (Id: g.Key, Windows: Union(g.Select(w => w.Span))))
            .OrderByDescending(g => g.Windows.Sum(s => s.Length)).Take(8)
            .OrderBy(g => g.Windows[0].Start)
            .Select(g => Lane(g.Id, g.Windows)).ToList();
        var partyBuffs = windows
            .Where(w => w.Source != player && (w.Target == player && PartyBuffIds.Contains(w.StatusId) || IsEnemy(w.Target) && PartyDebuffIds.Contains(w.StatusId)))
            .GroupBy(w => w.StatusId)
            .Select(g => (Id: g.Key, Windows: Union(g.Select(w => w.Span))))
            .OrderBy(g => g.Windows[0].Start)
            .Select(g => Lane(g.Id, g.Windows)).ToList();
        var dots = windows
            .Where(w => w.Source == player && w.Target != player && dotIds.Contains(w.StatusId))
            .GroupBy(w => w.StatusId)
            .Select(g => (Id: g.Key, Windows: Union(g.Select(w => w.Span))))
            .OrderBy(g => g.Windows[0].Start)
            .ToList();

        // Checklist and suggestions
        var checklist = new List<ChecklistItem>();
        var suggestions = new List<Suggestion>();
        var mainGcd = gcds.GroupBy(c => c.Action!.Id).MaxBy(g => g.Count())?.First().Action;
        var gcdIcon = mainGcd?.Icon ?? GameIcons.Url(0);
        if (gcds.Count >= 2 && uptime > 0)
        {
            var lost = issues.Sum(i => i.Loss);
            checklist.Add(new("Always be casting", $"GCD rolling while an enemy was targetable and you were alive, {lost:0.0}s lost",
                Math.Clamp(1 - lost / uptime, 0, 1), 0.95, gcdIcon));

            var clips = issues.Where(i => i.Clipped).ToList();
            var clipLoss = clips.Sum(i => i.Loss);
            if (clipLoss >= 0.5)
                suggestions.Add(new(clipLoss > 2 ? Severity.Major : Severity.Medium, gcdIcon,
                    $"You clipped your GCD {clips.Count} {Plural(clips.Count, "time")} by weaving, losing {clipLoss:0.0}s.",
                    "oGCDs used too late push back your next GCD. Weave right after instant GCDs, and single weave (or not at all) after a hardcast."));
            var gaps = issues.Where(i => !i.Clipped).ToList();
            var gapLoss = gaps.Sum(i => i.Loss);
            if (gapLoss >= 1)
                suggestions.Add(new(gapLoss > 5 ? Severity.Major : Severity.Medium, gcdIcon,
                    $"Your GCD sat idle for {gapLoss:0.0}s over {gaps.Count} {Plural(gaps.Count, "gap")} while there was something to hit.",
                    "Keep a GCD rolling at all times. When a mechanic forces you to move, use instant casts or slidecast, and get in position early."));
        }
        foreach (var (id, dotWindows) in dots)
        {
            var status = game.Status(id);
            var up = Math.Clamp(Subtract(dotWindows, away).Sum(s => s.Length) / Math.Max(1, uptime), 0, 1);
            checklist.Add(new($"Keep {status.Name} up", "Uptime on enemies while they were targetable", up, 0.9, status.Icon));
            if (up < 0.9)
                suggestions.Add(new(up < 0.8 ? Severity.Medium : Severity.Minor, status.Icon,
                    $"{status.Name} was only up {Fmt.Pct(up)} of the time.",
                    "Reapply it as soon as it falls off, and right away when enemies come back after downtime."));
            var early = refreshes.Where(r => r.StatusId == id && r.Source == player && r.Remaining > EarlyRefreshMargin).ToList();
            if (early.Count >= 2)
                suggestions.Add(new(Severity.Minor, status.Icon,
                    $"{status.Name} was refreshed early {early.Count} times, with {early.Average(r => r.Remaining):0.0}s left on average.",
                    $"Refreshing early throws away the ticks that were left. Refresh in the last {EarlyRefreshMargin:0} seconds unless movement forces an instant cast."));
        }
        if (deaths.Count > 0)
            suggestions.Add(new(Severity.Major, game.Status(Weakness).Icon,
                $"You died {deaths.Count} {Plural(deaths.Count, "time")} ({string.Join(", ", deaths.Select(Fmt.Time))}).",
                "Nothing costs more damage than being dead, and Weakness lowers everything you do after the raise. Look at what hit you on the timeline."));

        return new EncounterAnalysis
        {
            Duration = duration,
            StartedAt = upload.Info.StartedAtMs > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(upload.Info.StartedAtMs).UtcDateTime : null,
            TotalDamage = totalDamage,
            Casts = casts.Select(c => c.Cast).OrderBy(c => c.T).ToList(),
            GcdIssues = issues,
            SelfBuffs = selfBuffs,
            PartyBuffs = partyBuffs,
            Dots = dots.Select(d => Lane(d.Id, d.Windows)).ToList(),
            BuffBands = Union(partyBuffs.SelectMany(l => l.Windows)),
            Downtime = downtime,
            Deaths = deaths,
            DpsSeries = buckets.Select(b => b / EncounterAnalysis.BucketSeconds).ToArray(),
            Abilities = abilityRows,
            Checklist = checklist,
            Suggestions = suggestions.OrderBy(s => s.Severity).ToList(),
            BuffShares = shares
                .Select(kv => new BuffShare(game.Status(kv.Key).Name, game.Status(kv.Key).Icon, kv.Value.Hits, kv.Value.Damage,
                    totalDamage > 0 ? (double)kv.Value.Damage / totalDamage : 0))
                .OrderByDescending(b => b.Damage).ToList(),
            UnderPartyBuffs = totalDamage > 0 ? (double)underBuffs / totalDamage : 0,
            BaselineHits = baselineHits,
        };
    }

    private BuffLane Lane(uint statusId, IReadOnlyList<Span> windows) =>
        new(game.Status(statusId).Name, game.Status(statusId).Icon, windows);

    private static string Plural(int count, string word) => count == 1 ? word : word + "s";

    private sealed class AbilityTotals
    {
        public int Hits, Crits, DirectHits;
        public long Damage;
        public HashSet<uint> Seqs { get; } = [];
    }

    private static AbilityTotals Totals(Dictionary<(bool, uint, bool), AbilityTotals> all, (bool, uint, bool) key)
    {
        if (!all.TryGetValue(key, out var totals))
            all[key] = totals = new AbilityTotals();
        return totals;
    }

    // Untargetable stretches. Each enemy the player hit counts as targetable from the first to the last time it shows up
    // in the events, minus the stretches its TargetableChanged events mark. Whatever no enemy covers is downtime
    private static List<Span> Downtime(EncounterUpload upload, double duration, HashSet<uint> mine, Func<uint, bool> isEnemy)
    {
        var hits = upload.Events.OfType<Damage>().Where(d => mine.Contains(d.Source) && isEnemy(d.Target)).ToList();
        if (hits.Count == 0)
            return [];
        var hit = hits.Select(d => d.Target).ToHashSet();
        // Whatever was already around when the player started attacking was there from the pull
        var pull = hits[0].T / 1000.0;

        var seen = new Dictionary<uint, (double First, double Last)>();
        void See(uint id, double t)
        {
            if (!hit.Contains(id)) return;
            seen[id] = seen.TryGetValue(id, out var s) ? (s.First, t) : (t, t);
        }
        var changes = new List<TargetableChanged>();
        foreach (var e in upload.Events)
        {
            var t = e.T / 1000.0;
            switch (e)
            {
                case Damage d: See(d.Source, t); See(d.Target, t); break;
                case Tick k: See(k.Target, t); break;
                case StatusApplied s: See(s.Target, t); break;
                case ResourcesChanged r: See(r.Actor, t); break;
                case ActionUsed a: See(a.Source, t); break;
                case CastStarted c: See(c.Source, t); break;
                case TargetableChanged c: See(c.Actor, t); changes.Add(c); break;
            }
        }

        var targetable = new List<Span>();
        foreach (var (id, (first, last)) in seen)
        {
            var own = changes.Where(c => c.Actor == id).ToList();
            // Only changes are sent, so an enemy whose first change makes it targetable started out untargetable
            var state = own.Count == 0 || !own[0].Targetable;
            var from = first <= pull ? 0 : first;
            foreach (var c in own)
            {
                var t = c.T / 1000.0;
                if (state && !c.Targetable) targetable.Add(new Span(from, t));
                if (!state && c.Targetable) from = t;
                state = c.Targetable;
            }
            if (state) targetable.Add(new Span(from, last));
        }

        // Short holes are throttled resource updates or a boss swapping models, not downtime
        return Subtract([new Span(0, duration)], Union(targetable)).Where(s => s.Length >= 2).ToList();
    }

    private static (List<double> Deaths, List<Span> Dead) Deaths(EncounterUpload upload, double duration, uint player)
    {
        var deaths = new List<double>();
        var dead = new List<Span>();
        double? since = null;
        foreach (var e in upload.Events)
        {
            if (e is Death d && d.Target == player && since is null)
            {
                since = d.T / 1000.0;
                deaths.Add(since.Value);
            }
            else if (e is Revived r && r.Target == player && since is { } s)
            {
                dead.Add(new Span(s, r.T / 1000.0));
                since = null;
            }
        }
        if (since is { } still)
            dead.Add(new Span(still, duration));
        return (deaths, dead);
    }

    private sealed record StatusWindow(uint Target, uint Source, uint StatusId, Span Span, bool Timed);
    private readonly record struct Refresh(uint StatusId, uint Source, double Remaining);

    // Applied to removed (or expired), refreshes extend the window. Removals often come without a source,
    // so they close the matching window from whoever applied it
    private static List<StatusWindow> StatusWindows(EncounterUpload upload, double duration, out List<Refresh> refreshes)
    {
        var open = new Dictionary<(uint Target, uint Status, uint Source), (double Start, double End, bool Timed)>();
        var done = new List<StatusWindow>();
        refreshes = [];
        void Close((uint Target, uint Status, uint Source) key, double at)
        {
            var w = open[key];
            open.Remove(key);
            var end = Math.Min(at, w.End);
            if (end > w.Start)
                done.Add(new StatusWindow(key.Target, key.Source, key.Status, new Span(w.Start, end), w.Timed));
        }

        foreach (var e in upload.Events)
        {
            var t = e.T / 1000.0;
            if (e is StatusApplied a)
            {
                var key = (a.Target, a.StatusId, a.Source);
                var end = a.DurationMs > 0 ? t + a.DurationMs / 1000.0 : duration;
                if (open.TryGetValue(key, out var w) && w.End > t)
                {
                    if (a.DurationMs > 0 && w.Timed)
                        refreshes.Add(new Refresh(a.StatusId, a.Source, w.End - t));
                    open[key] = (w.Start, Math.Max(w.End, end), w.Timed);
                    continue;
                }
                if (open.ContainsKey(key))
                    Close(key, t);
                open[key] = (t, end, a.DurationMs > 0);
            }
            else if (e is StatusRemoved r)
            {
                foreach (var key in open.Keys.Where(k => k.Target == r.Target && k.Status == r.StatusId && (r.Source == 0 || k.Source == r.Source)).ToList())
                    Close(key, t);
            }
        }
        foreach (var key in open.Keys.ToList())
            Close(key, duration);
        return done;
    }

    public static List<Span> Union(IEnumerable<Span> spans)
    {
        var result = new List<Span>();
        foreach (var s in spans.Where(s => s.End > s.Start).OrderBy(s => s.Start))
        {
            if (result.Count > 0 && s.Start <= result[^1].End)
                result[^1] = result[^1] with { End = Math.Max(result[^1].End, s.End) };
            else
                result.Add(s);
        }
        return result;
    }

    // from minus what, both sorted and non overlapping
    public static List<Span> Subtract(IReadOnlyList<Span> from, IReadOnlyList<Span> what)
    {
        var result = new List<Span>();
        foreach (var f in from)
        {
            var start = f.Start;
            foreach (var w in what)
            {
                if (w.End <= start || w.Start >= f.End) continue;
                if (w.Start > start) result.Add(new Span(start, w.Start));
                start = Math.Max(start, w.End);
            }
            if (start < f.End) result.Add(new Span(start, f.End));
        }
        return result;
    }

    private static bool Overlaps(IReadOnlyList<Span> spans, double start, double end) =>
        spans.Any(s => s.Start < end && s.End > start);
}
