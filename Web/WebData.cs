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
// EncounterId is null on parses whose report the visitor may not open (see Privacy)
public sealed record LeaderboardRow(long Rank, CharacterRef Character, uint JobId, double PScore, double Percentile, double Dps, double Duration, DateTime At, long? EncounterId);
public sealed record RecentParse(CharacterRef Character, uint CfcId, uint JobId, double PScore, double Percentile, double Dps, DateTime At, long? EncounterId);
public sealed record ProfileParse(uint CfcId, uint JobId, double PScore, double Percentile, long Rank, long Total, int Kills, DateTime Last, long? EncounterId);
// EncounterId is null when the visitor may not open the report
public sealed record RecentPull(long? EncounterId, uint CfcId, uint JobId, EncounterOutcome Outcome, double Duration, DateTime At, double? PScore, double Percentile);
public sealed record DutyClear(uint CfcId, DateTime First, int Kills);
public sealed record DutyCard(DutyInfo Duty, int Ranked, IReadOnlyList<LeaderboardRow> Top);
public sealed record HomeData(IReadOnlyList<DutyCard> Tier, IReadOnlyList<DutyCard> Ultimates, IReadOnlyList<RecentParse> Recent);
public sealed record PullRef(long EncounterId, int Number, EncounterOutcome Outcome, double Duration, DateTime At);

public sealed class EncounterReport
{
    public required long EncounterId { get; init; }
    public required uint CfcId { get; init; }
    public required uint JobId { get; init; }
    public required EncounterOutcome Outcome { get; init; }
    public required DateTime At { get; init; }
    public required double Duration { get; init; }
    // Anonymous when the character's owner keeps their rankings private from this viewer
    public required CharacterRef Character { get; init; }
    public long? CharacterId { get; init; }
    public required Guid UploadedBy { get; init; }
    public bool UploaderBanned { get; init; }
    // The uploader's ParsesVisibility
    public Visibility Visibility { get; init; }
    // Whether the viewer may open the character's page
    public bool CharacterLinked { get; init; }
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
    public bool Rankable => Clear && PScore is not null && CharacterId is not null && !UploaderBanned;
    public double Percentile => Rank > 0 ? Fmt.Percentile(Rank, Total) : 0;
}

// The queries behind the pages, built on the same Rankings helpers as the plugin API so both always agree
public sealed class WebData(LoggingwayDbContext db, EncounterAnalyzer analyzer, GameInfo game, Plates plates, IMemoryCache cache)
{
    public const int LeaderboardSize = 100;
    private const int HomeTopSize = 3;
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

    // viewerId sees their own entries as they are, everyone else's as their owners' privacy settings allow
    public async Task<(List<LeaderboardRow> Rows, long Total)> LeaderboardAsync(int cfcId, int? jobId, int size, Guid? viewerId, CancellationToken ct)
    {
        var scores = Rankings.BestScores(db, cfcId, jobId);
        var total = await scores.CountAsync(ct);
        var top = await scores.OrderByDescending(b => b.PScore).Take(size).ToListAsync(ct);
        if (top.Count == 0)
            return ([], total);

        var characterIds = top.Select(b => b.CharacterId).Distinct().ToList();
        var characters = await CharactersAsync(characterIds, ct);
        // The parse behind each best score, for its link, DPS, duration and date
        var stats = await Rankings.RankableStats(db)
            .Where(s => s.Encounter.CfcId == cfcId && characterIds.Contains(s.CharacterId!.Value))
            .Select(s => new
            {
                s.EncounterId, CharacterId = s.CharacterId!.Value, s.JobId, PScore = s.PScore!.Value, s.TotalDamage, s.DurationSeconds,
                s.Encounter.UploadedAt, s.Encounter.UploadedBy, s.Encounter.Uploader.Settings.ParsesVisibility,
            })
            .ToListAsync(ct);

        var rows = new List<LeaderboardRow>();
        for (var i = 0; i < top.Count; i++)
        {
            var best = top[i];
            // Ties share a rank, and go to the earliest encounter
            var rank = i > 0 && best.PScore == top[i - 1].PScore ? rows[i - 1].Rank : i + 1;
            var stat = stats.Where(s => s.CharacterId == best.CharacterId && s.JobId == best.JobId && s.PScore == best.PScore).MinBy(s => s.EncounterId)!;
            var (character, encounterId) = Privacy.Listed(characters[best.CharacterId], stat.EncounterId, stat.UploadedBy, stat.ParsesVisibility, viewerId);
            rows.Add(new LeaderboardRow(rank, character, (uint)best.JobId, best.PScore,
                Fmt.Percentile(rank, total), Dps(stat.TotalDamage, stat.DurationSeconds), stat.DurationSeconds, stat.UploadedAt, encounterId));
        }
        return (rows, total);
    }

    // The latest ranked parses, best percentile first, as anyone sees them (the home page is cached for everyone)
    public async Task<List<RecentParse>> RecentParsesAsync(TimeSpan window, int count, CancellationToken ct)
    {
        var since = DateTime.UtcNow - window;
        var stats = await Rankings.RankableStats(db)
            .Where(s => s.Encounter.UploadedAt >= since)
            .OrderByDescending(s => s.Encounter.UploadedAt)
            .Take(count * 2)
            .Select(s => new
            {
                s.EncounterId, s.Encounter.CfcId, CharacterId = s.CharacterId!.Value, s.JobId, PScore = s.PScore!.Value, s.TotalDamage, s.DurationSeconds,
                s.Encounter.UploadedAt, s.Encounter.UploadedBy, s.Encounter.Uploader.Settings.ParsesVisibility,
            })
            .ToListAsync(ct);
        var characters = await CharactersAsync(stats.Select(s => s.CharacterId).Distinct().ToList(), ct);

        var parses = new List<RecentParse>();
        foreach (var s in stats)
        {
            var (rank, total) = await Rankings.PlaceAsync(db, s.CharacterId, s.JobId, s.PScore, s.CfcId, s.JobId, ct);
            var (character, encounterId) = Privacy.Listed(characters[s.CharacterId], s.EncounterId, s.UploadedBy, s.ParsesVisibility, null);
            parses.Add(new RecentParse(character, (uint)s.CfcId, (uint)s.JobId, s.PScore, Fmt.Percentile(rank, total),
                Dps(s.TotalDamage, s.DurationSeconds), s.UploadedAt, encounterId));
        }
        return parses.OrderByDescending(p => p.Percentile).ThenByDescending(p => p.At).Take(count).ToList();
    }

    // With its owner, for their privacy settings
    public Task<Character?> CharacterAsync(long id, CancellationToken ct) =>
        db.Characters.AsNoTracking().Include(c => c.User).FirstOrDefaultAsync(c => c.Id == id, ct);

    // The character's adventure plate, as long as it was uploaded by its current owner
    public async Task<PlateView?> PlateAsync(long characterId, CancellationToken ct)
    {
        var plate = await OwnPlate(characterId).Select(p => new { p.Payload, p.UploadedAt }).FirstOrDefaultAsync(ct);
        return plate is null ? null : plates.Build(plate.Payload, Plates.PortraitUrl(characterId, plate.UploadedAt));
    }

    public Task<byte[]?> PlatePortraitAsync(long characterId, CancellationToken ct) =>
        OwnPlate(characterId).Select(p => p.Portrait).FirstOrDefaultAsync(ct);

    private IQueryable<AdventurePlate> OwnPlate(long characterId) =>
        db.AdventurePlates.AsNoTracking().Where(p => p.CharacterId == characterId && p.UserId == p.Character.UserId);

    private Task<Dictionary<long, Character>> CharactersAsync(List<long> ids, CancellationToken ct) =>
        db.Characters.AsNoTracking().Include(c => c.User).Where(c => ids.Contains(c.Id)).ToDictionaryAsync(c => c.Id, ct);

    public Task<int> UploadCountAsync(Guid userId, CancellationToken ct) => db.Encounters.CountAsync(e => e.UploadedBy == userId, ct);

    // Best ranked parse per duty and job, the entries the leaderboards show for this character
    public async Task<List<ProfileParse>> BestParsesAsync(long characterId, WebUser? viewer, CancellationToken ct)
    {
        var stats = await Rankings.RankableStats(db)
            .Where(s => s.CharacterId == characterId)
            .Select(s => new { s.EncounterId, s.Encounter.CfcId, s.JobId, PScore = s.PScore!.Value, s.Encounter.UploadedAt, s.Encounter.UploadedBy, s.Encounter.Uploader.Settings.ParsesVisibility })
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
                kills.FirstOrDefault(k => k.CfcId == best.CfcId && k.JobId == best.JobId)?.Count ?? 1, g.Max(s => s.UploadedAt),
                Privacy.CanSee(best.ParsesVisibility, best.UploadedBy, viewer) ? best.EncounterId : null));
        }
        return parses;
    }

    public async Task<uint?> MainJobAsync(long characterId, CancellationToken ct)
    {
        var job = await db.EncounterPlayerStats.Where(s => s.CharacterId == characterId)
            .GroupBy(s => s.JobId).OrderByDescending(g => g.Count()).Select(g => (int?)g.Key).FirstOrDefaultAsync(ct);
        return job is { } j ? (uint)j : null;
    }

    // Every duty the character cleared, ranked or not
    public async Task<List<DutyClear>> ClearsAsync(long characterId, CancellationToken ct)
    {
        var clears = await db.EncounterPlayerStats
            .Where(s => s.CharacterId == characterId && s.Encounter.Outcome == EncounterOutcome.Clear && !s.Encounter.Uploader.Banned)
            .GroupBy(s => s.Encounter.CfcId)
            .Select(g => new { CfcId = g.Key, First = g.Min(s => s.Encounter.UploadedAt), Kills = g.Count() })
            .ToListAsync(ct);
        return clears.Select(c => new DutyClear((uint)c.CfcId, c.First, c.Kills)).ToList();
    }

    // Pulls per day since a date, by upload date
    public async Task<Dictionary<DateOnly, int>> ActivityAsync(long characterId, DateTime since, bool clearsOnly, CancellationToken ct)
    {
        var dates = await Pulls(characterId, clearsOnly)
            .Where(s => s.Encounter.UploadedAt >= since)
            .Select(s => s.Encounter.UploadedAt)
            .ToListAsync(ct);
        return dates.GroupBy(DateOnly.FromDateTime).ToDictionary(g => g.Key, g => g.Count());
    }

    // Wipes are for the owner only, see the profile page
    private IQueryable<EncounterPlayerStat> Pulls(long characterId, bool clearsOnly) =>
        db.EncounterPlayerStats.Where(s => s.CharacterId == characterId && (!clearsOnly || s.Encounter.Outcome == EncounterOutcome.Clear));

    public async Task<List<RecentPull>> RecentPullsAsync(long characterId, int count, bool clearsOnly, WebUser? viewer, CancellationToken ct)
    {
        var stats = await Pulls(characterId, clearsOnly)
            .OrderByDescending(s => s.Encounter.UploadedAt)
            .Take(count)
            .Select(s => new
            {
                s.EncounterId, s.Encounter.CfcId, s.JobId, s.Encounter.Outcome, s.DurationSeconds, s.Encounter.UploadedAt, s.PScore, Banned = s.Encounter.Uploader.Banned,
                s.Encounter.UploadedBy, s.Encounter.Uploader.Settings.ParsesVisibility,
            })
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
            pulls.Add(new RecentPull(Privacy.CanSee(s.ParsesVisibility, s.UploadedBy, viewer) ? s.EncounterId : null, (uint)s.CfcId, (uint)s.JobId, s.Outcome, s.DurationSeconds, s.UploadedAt,
                s.Outcome == EncounterOutcome.Clear ? s.PScore : null, percentile));
        }
        return pulls;
    }

    // Same for every visitor and a few dozen rank queries, a minute old is fine
    public async Task<HomeData> HomeAsync(CancellationToken ct)
    {
        if (cache.TryGetValue("web:home", out HomeData? cached))
            return cached!;

        var duties = await DutiesAsync(ct);
        // An ultimate can have several duty ids, the board is the one people rank on
        async Task<DutyCard> Card(DutyInfo duty)
        {
            var board = duties.Where(d => game.Duty(d.CfcId).Name == duty.Name).MaxBy(d => d.Ranked);
            var top = board is null ? [] : (await LeaderboardAsync((int)board.CfcId, null, HomeTopSize, null, ct)).Rows;
            return new DutyCard(board is null ? duty : game.Duty(board.CfcId), board?.Ranked ?? 0, top);
        }

        var tier = new List<DutyCard>();
        foreach (var floor in game.CurrentTier.Floors)
            tier.Add(await Card(floor));
        var ultimates = new List<DutyCard>();
        foreach (var ultimate in game.Ultimates.Reverse())
            ultimates.Add(await Card(ultimate));
        var home = new HomeData(tier, ultimates, await RecentParsesAsync(TimeSpan.FromDays(7), 8, ct));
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
    // Null as well when the uploader keeps their reports private from this viewer, checked before any analysis runs
    public async Task<EncounterReport?> ReportAsync(long encounterId, WebUser? viewer, CancellationToken ct)
    {
        var stat = await db.EncounterPlayerStats.AsNoTracking()
            .Where(s => s.EncounterId == encounterId)
            .OrderBy(s => s.Id)
            .Select(s => new
            {
                s.Encounter.CfcId, s.Encounter.Outcome, s.Encounter.UploadedAt, s.Encounter.UploadedBy, UploaderBanned = s.Encounter.Uploader.Banned,
                s.Encounter.Uploader.Settings.ParsesVisibility,
                CharacterOwner = s.Character!.UserId, CharacterVisibility = (Visibility?)s.Character.User!.Settings.ProfileVisibility,
                CharacterRankings = (Visibility?)s.Character.User!.Settings.RankingsVisibility,
                s.Character, s.PlayerName, s.JobId, s.TotalDamage, s.TotalHealing, s.TotalHits, s.TotalCrits, s.TotalDirectHits, s.DurationSeconds, s.PScore,
            })
            .FirstOrDefaultAsync(ct);
        if (stat is null || !Privacy.CanSee(stat.ParsesVisibility, stat.UploadedBy, viewer))
            return null;

        var analysis = await analyzer.GetAsync(encounterId,
            () => db.Encounters.Where(e => e.Id == encounterId).Select(e => e.Payload).FirstAsync(ct));
        var duration = stat.DurationSeconds;
        // Same rule as the leaderboards, the score and ranks stay but they cannot be traced back to the name
        var anonymous = stat.Character is not null && !Privacy.CanSee(stat.CharacterRankings ?? Visibility.Public, stat.CharacterOwner, viewer);
        return new EncounterReport
        {
            EncounterId = encounterId,
            CfcId = (uint)stat.CfcId,
            JobId = (uint)stat.JobId,
            Outcome = stat.Outcome,
            At = analysis.StartedAt ?? stat.UploadedAt,
            Duration = duration,
            Character = anonymous ? Privacy.Anonymous
                : stat.Character is { } c ? CharacterRef.From(c) : new CharacterRef(null, stat.PlayerName, "", "", null, null),
            CharacterId = stat.Character?.Id,
            UploadedBy = stat.UploadedBy,
            UploaderBanned = stat.UploaderBanned,
            Visibility = stat.ParsesVisibility,
            CharacterLinked = stat.Character is not null && !anonymous && Privacy.CanSee(stat.CharacterVisibility ?? Visibility.Public, stat.CharacterOwner, viewer),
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
        var (characterId, jobId, score, cfcId) = (report.CharacterId!.Value, (int)report.JobId, report.PScore!.Value, (int)report.CfcId);
        (report.Rank, report.Total) = await Rankings.PlaceAsync(db, characterId, jobId, score, cfcId, jobId, ct);
        (report.GlobalRank, report.GlobalTotal) = await Rankings.PlaceAsync(db, characterId, jobId, score, cfcId, null, ct);
    }

    private static double Dps(long amount, double seconds) => seconds > 0 ? amount / seconds : 0;
}
