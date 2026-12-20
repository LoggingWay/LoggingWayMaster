using LoggingWay.Contracts;
using LoggingWayMaster.Data;
using LoggingWayMaster.Encounters;
using LoggingWayMaster.Web.Reports;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace LoggingWayMaster.Web;

// Who a parse belongs to. Id is null for players that are not a registered character
public sealed record CharacterRef(long? Id, string Name, string World, string DataCenter, string? AvatarUrl, string? LodestoneId)
{
    public static CharacterRef From(Character c) => new(c.Id, c.Name, c.HomeWorld, c.DataCenter, c.AvatarUrl, c.LodestoneId);
    public string Initials => string.Concat(Name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(p => p[0]));
}

public sealed record DutySummary(uint CfcId, int Ranked, DateTime LastActivity);
public sealed record LeaderboardRow(long Rank, CharacterRef Character, uint JobId, double PScore, double Percentile, double Dps, double Duration, DateTime At, long EncounterId);
public sealed record RecentParse(CharacterRef Character, uint CfcId, uint JobId, double PScore, double Percentile, double Dps, DateTime At, long EncounterId);
public sealed record ProfileParse(uint CfcId, uint JobId, double PScore, double Percentile, long Rank, long Total, int Kills, DateTime Last, long EncounterId);
public sealed record RecentPull(long EncounterId, uint CfcId, uint JobId, EncounterOutcome Outcome, double Duration, DateTime At, double? PScore, double Percentile);
public sealed record DutyCard(DutySummary Duty, LeaderboardRow? Top);
public sealed record HomeData(IReadOnlyList<DutyCard> Duties, IReadOnlyList<RecentParse> Recent);
public sealed record PullRef(long EncounterId, int Number, EncounterOutcome Outcome, double Duration, DateTime At);

public sealed class EncounterReport
{
    public required long EncounterId { get; init; }
    public required uint CfcId { get; init; }
    public required uint JobId { get; init; }
    public required EncounterOutcome Outcome { get; init; }
    public required DateTime At { get; init; }
    public required double Duration { get; init; }
    public required CharacterRef Character { get; init; }
    public required Guid UploadedBy { get; init; }
    public bool UploaderBanned { get; init; }
    public double? PScore { get; init; }
    public long TotalDamage { get; init; }
    public double Dps { get; init; }
    public double Hps { get; init; }
    public double CritRate { get; init; }
    public double DhRate { get; init; }
    public required IReadOnlyList<PullRef> Session { get; init; }
    public required EncounterAnalysis Analysis { get; init; }

    // Filled in after the rest of the page has painted, they are the slow queries
    public long Rank { get; set; }
    public long Total { get; set; }
    public long GlobalRank { get; set; }
    public long GlobalTotal { get; set; }

    public bool Clear => Outcome == EncounterOutcome.Clear;
    // Same rule as Rankings.RankableStats
    public bool Rankable => Clear && PScore is not null && Character.Id is not null && !UploaderBanned;
    public double Percentile => Rank > 0 ? Fmt.Percentile(Rank, Total) : 0;
}

// The queries behind the pages, built on the same Rankings helpers as the plugin API so both always agree
public sealed class WebData(LoggingwayDbContext db, EncounterAnalyzer analyzer, GameInfo game, IMemoryCache cache)
{
    public const int LeaderboardSize = 100;
    // Pulls further apart than this belong to different sessions
    private static readonly TimeSpan SessionGap = TimeSpan.FromHours(1);

    // Every duty with at least one ranked parse
    public async Task<List<DutySummary>> DutiesAsync(CancellationToken ct)
    {
        var entries = await Rankings.RankableStats(db)
            .GroupBy(s => new { s.Encounter.CfcId, s.CharacterId, s.JobId })
            .Select(g => new { g.Key.CfcId, Last = g.Max(s => s.Encounter.UploadedAt) })
            .ToListAsync(ct);
        return entries.GroupBy(e => e.CfcId)
            .Select(g => new DutySummary((uint)g.Key, g.Count(), g.Max(e => e.Last)))
            .ToList();
    }

    public async Task<(List<LeaderboardRow> Rows, long Total)> LeaderboardAsync(int cfcId, int? jobId, int size, CancellationToken ct)
    {
        var scores = Rankings.BestScores(db, cfcId, jobId);
        var total = await scores.CountAsync(ct);
        var top = await scores.OrderByDescending(b => b.PScore).Take(size).ToListAsync(ct);
        if (top.Count == 0)
            return ([], total);

        var characterIds = top.Select(b => b.CharacterId).Distinct().ToList();
        var characters = await db.Characters.AsNoTracking().Where(c => characterIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, ct);
        // The parse behind each best score, for its link, DPS, duration and date
        var stats = await Rankings.RankableStats(db)
            .Where(s => s.Encounter.CfcId == cfcId && characterIds.Contains(s.CharacterId!.Value))
            .Select(s => new { s.EncounterId, CharacterId = s.CharacterId!.Value, s.JobId, PScore = s.PScore!.Value, s.TotalDamage, s.DurationSeconds, s.Encounter.UploadedAt })
            .ToListAsync(ct);

        var rows = new List<LeaderboardRow>();
        for (var i = 0; i < top.Count; i++)
        {
            var best = top[i];
            // Ties share a rank, and go to the earliest encounter
            var rank = i > 0 && best.PScore == top[i - 1].PScore ? rows[i - 1].Rank : i + 1;
            var stat = stats.Where(s => s.CharacterId == best.CharacterId && s.JobId == best.JobId && s.PScore == best.PScore).MinBy(s => s.EncounterId)!;
            rows.Add(new LeaderboardRow(rank, CharacterRef.From(characters[best.CharacterId]), (uint)best.JobId, best.PScore,
                Fmt.Percentile(rank, total), Dps(stat.TotalDamage, stat.DurationSeconds), stat.DurationSeconds, stat.UploadedAt, stat.EncounterId));
        }
        return (rows, total);
    }

    // The latest ranked parses, best percentile first
    public async Task<List<RecentParse>> RecentParsesAsync(TimeSpan window, int count, CancellationToken ct)
    {
        var since = DateTime.UtcNow - window;
        var stats = await Rankings.RankableStats(db)
            .Where(s => s.Encounter.UploadedAt >= since)
            .OrderByDescending(s => s.Encounter.UploadedAt)
            .Take(count * 2)
            .Select(s => new { s.EncounterId, s.Encounter.CfcId, CharacterId = s.CharacterId!.Value, s.Character, s.JobId, PScore = s.PScore!.Value, s.TotalDamage, s.DurationSeconds, s.Encounter.UploadedAt })
            .ToListAsync(ct);

        var parses = new List<RecentParse>();
        foreach (var s in stats)
        {
            var (rank, total) = await Rankings.PlaceAsync(db, s.CharacterId, s.JobId, s.PScore, s.CfcId, s.JobId, ct);
            parses.Add(new RecentParse(CharacterRef.From(s.Character!), (uint)s.CfcId, (uint)s.JobId, s.PScore, Fmt.Percentile(rank, total),
                Dps(s.TotalDamage, s.DurationSeconds), s.UploadedAt, s.EncounterId));
        }
        return parses.OrderByDescending(p => p.Percentile).ThenByDescending(p => p.At).Take(count).ToList();
    }

    public Task<Character?> CharacterAsync(long id, CancellationToken ct) =>
        db.Characters.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct);

    // Best ranked parse per duty and job, the entries the leaderboards show for this character
    public async Task<List<ProfileParse>> BestParsesAsync(long characterId, CancellationToken ct)
    {
        var stats = await Rankings.RankableStats(db)
            .Where(s => s.CharacterId == characterId)
            .Select(s => new { s.EncounterId, s.Encounter.CfcId, s.JobId, PScore = s.PScore!.Value, s.Encounter.UploadedAt })
            .ToListAsync(ct);
        var kills = await db.EncounterPlayerStats
            .Where(s => s.CharacterId == characterId && s.Encounter.Outcome == EncounterOutcome.Clear)
            .GroupBy(s => new { s.Encounter.CfcId, s.JobId })
            .Select(g => new { g.Key.CfcId, g.Key.JobId, Count = g.Count() })
            .ToListAsync(ct);

        var parses = new List<ProfileParse>();
        foreach (var g in stats.GroupBy(s => (s.CfcId, s.JobId)))
        {
            var best = g.OrderBy(s => s.EncounterId).MaxBy(s => s.PScore)!;
            var (rank, total) = await Rankings.PlaceAsync(db, characterId, best.JobId, best.PScore, best.CfcId, best.JobId, ct);
            parses.Add(new ProfileParse((uint)best.CfcId, (uint)best.JobId, best.PScore, Fmt.Percentile(rank, total), rank, total,
                kills.FirstOrDefault(k => k.CfcId == best.CfcId && k.JobId == best.JobId)?.Count ?? 1, g.Max(s => s.UploadedAt), best.EncounterId));
        }
        return parses;
    }

    public async Task<uint?> MainJobAsync(long characterId, CancellationToken ct)
    {
        var job = await db.EncounterPlayerStats.Where(s => s.CharacterId == characterId)
            .GroupBy(s => s.JobId).OrderByDescending(g => g.Count()).Select(g => (int?)g.Key).FirstOrDefaultAsync(ct);
        return job is { } j ? (uint)j : null;
    }

    public async Task<List<RecentPull>> RecentPullsAsync(long characterId, int count, CancellationToken ct)
    {
        var stats = await db.EncounterPlayerStats
            .Where(s => s.CharacterId == characterId)
            .OrderByDescending(s => s.Encounter.UploadedAt)
            .Take(count)
            .Select(s => new { s.EncounterId, s.Encounter.CfcId, s.JobId, s.Encounter.Outcome, s.DurationSeconds, s.Encounter.UploadedAt, s.PScore, Banned = s.Encounter.Uploader.Banned })
            .ToListAsync(ct);

        var pulls = new List<RecentPull>();
        foreach (var s in stats)
        {
            var percentile = 0.0;
            if (s is { Outcome: EncounterOutcome.Clear, PScore: { } score, Banned: false })
            {
                var (rank, total) = await Rankings.PlaceAsync(db, characterId, s.JobId, score, s.CfcId, s.JobId, ct);
                percentile = Fmt.Percentile(rank, total);
            }
            pulls.Add(new RecentPull(s.EncounterId, (uint)s.CfcId, (uint)s.JobId, s.Outcome, s.DurationSeconds, s.UploadedAt,
                s.Outcome == EncounterOutcome.Clear ? s.PScore : null, percentile));
        }
        return pulls;
    }

    // Same for every visitor and a few dozen rank queries, a minute old is fine
    public async Task<HomeData> HomeAsync(CancellationToken ct)
    {
        if (cache.TryGetValue("web:home", out HomeData? cached))
            return cached!;

        var duties = (await DutiesAsync(ct))
            .OrderBy(d => game.Duty(d.CfcId).CategoryOrder).ThenByDescending(d => d.LastActivity)
            .Take(12).ToList();
        var cards = new List<DutyCard>();
        foreach (var duty in duties)
            cards.Add(new DutyCard(duty, (await LeaderboardAsync((int)duty.CfcId, null, 1, ct)).Rows.FirstOrDefault()));
        var home = new HomeData(cards, await RecentParsesAsync(TimeSpan.FromDays(7), 8, ct));
        cache.Set("web:home", home, TimeSpan.FromMinutes(1));
        return home;
    }

    // The uploader's latest session, for the home page
    public async Task<(uint CfcId, List<PullRef> Pulls)?> LatestSessionAsync(Guid userId, CancellationToken ct)
    {
        var latest = await db.Encounters.Where(e => e.UploadedBy == userId).OrderByDescending(e => e.UploadedAt)
            .Select(e => new { e.Id, e.CfcId, e.UploadedAt }).FirstOrDefaultAsync(ct);
        return latest is null ? null : ((uint)latest.CfcId, await SessionAsync(userId, latest.CfcId, latest.Id, latest.UploadedAt, ct));
    }

    // Pulls of the same duty by the same uploader around this one, numbered from the first of the session
    public async Task<List<PullRef>> SessionAsync(Guid uploadedBy, int cfcId, long encounterId, DateTime at, CancellationToken ct)
    {
        var from = at.AddHours(-12);
        var to = at.AddHours(12);
        var nearby = await db.Encounters
            .Where(e => e.UploadedBy == uploadedBy && e.CfcId == cfcId && e.UploadedAt >= from && e.UploadedAt <= to)
            .OrderBy(e => e.UploadedAt)
            .Select(e => new { e.Id, e.Outcome, e.UploadedAt, Duration = e.PlayerStats.OrderBy(s => s.Id).Select(s => s.DurationSeconds).FirstOrDefault() })
            .ToListAsync(ct);

        var sessions = new List<List<PullRef>> { new() };
        for (var i = 0; i < nearby.Count; i++)
        {
            var e = nearby[i];
            if (i > 0 && e.UploadedAt - nearby[i - 1].UploadedAt - TimeSpan.FromSeconds(e.Duration) > SessionGap)
                sessions.Add([]);
            sessions[^1].Add(new PullRef(e.Id, sessions[^1].Count + 1, e.Outcome, e.Duration, e.UploadedAt));
        }
        return sessions.FirstOrDefault(s => s.Any(p => p.EncounterId == encounterId)) ?? [];
    }

    // The first stat of an encounter is its uploader's, the only player the plugin sends
    public async Task<EncounterReport?> ReportAsync(long encounterId, CancellationToken ct)
    {
        var stat = await db.EncounterPlayerStats.AsNoTracking()
            .Where(s => s.EncounterId == encounterId)
            .OrderBy(s => s.Id)
            .Select(s => new
            {
                s.Encounter.CfcId, s.Encounter.Outcome, s.Encounter.UploadedAt, s.Encounter.UploadedBy, UploaderBanned = s.Encounter.Uploader.Banned,
                s.Character, s.PlayerName, s.JobId, s.TotalDamage, s.TotalHealing, s.TotalHits, s.TotalCrits, s.TotalDirectHits, s.DurationSeconds, s.PScore,
            })
            .FirstOrDefaultAsync(ct);
        if (stat is null)
            return null;

        var analysis = await analyzer.GetAsync(encounterId,
            () => db.Encounters.Where(e => e.Id == encounterId).Select(e => e.Payload).FirstAsync(ct));
        var duration = stat.DurationSeconds;
        return new EncounterReport
        {
            EncounterId = encounterId,
            CfcId = (uint)stat.CfcId,
            JobId = (uint)stat.JobId,
            Outcome = stat.Outcome,
            At = analysis.StartedAt ?? stat.UploadedAt,
            Duration = duration,
            Character = stat.Character is { } c ? CharacterRef.From(c) : new CharacterRef(null, stat.PlayerName, "", "", null, null),
            UploadedBy = stat.UploadedBy,
            UploaderBanned = stat.UploaderBanned,
            PScore = stat.PScore,
            TotalDamage = stat.TotalDamage,
            Dps = Dps(stat.TotalDamage, duration),
            Hps = Dps(stat.TotalHealing, duration),
            CritRate = stat.TotalHits > 0 ? (double)stat.TotalCrits / stat.TotalHits : 0,
            DhRate = stat.TotalHits > 0 ? (double)stat.TotalDirectHits / stat.TotalHits : 0,
            Session = await SessionAsync(stat.UploadedBy, stat.CfcId, encounterId, stat.UploadedAt, ct),
            Analysis = analysis,
        };
    }

    // Rank is among the same job, global rank among every job on the duty
    public async Task LoadRanksAsync(EncounterReport report, CancellationToken ct)
    {
        if (!report.Rankable)
            return;
        var (characterId, jobId, score, cfcId) = (report.Character.Id!.Value, (int)report.JobId, report.PScore!.Value, (int)report.CfcId);
        (report.Rank, report.Total) = await Rankings.PlaceAsync(db, characterId, jobId, score, cfcId, jobId, ct);
        (report.GlobalRank, report.GlobalTotal) = await Rankings.PlaceAsync(db, characterId, jobId, score, cfcId, null, ct);
    }

    private static double Dps(long amount, double seconds) => seconds > 0 ? amount / seconds : 0;
}
