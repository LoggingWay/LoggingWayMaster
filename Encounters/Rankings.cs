using LoggingWay.Contracts;
using LoggingWayMaster.Data;
using Microsoft.EntityFrameworkCore;

namespace LoggingWayMaster.Encounters;

// Member init rather than a constructor so EF can keep composing queries on top of it
public sealed class BestScore
{
    public long CharacterId { get; init; }
    public int JobId { get; init; }
    public double PScore { get; init; }
}

// Rankings are computed on read from the best pscore of each character and job on a duty.
// Only clears that got a pscore and belong to a registered character of a non banned user count.
public static class Rankings
{
    public static IQueryable<EncounterPlayerStat> RankableStats(LoggingwayDbContext db) =>
        db.EncounterPlayerStats.Where(s =>
            s.Encounter.Outcome == EncounterOutcome.Clear
            && s.CharacterId != null && s.PScore != null && !s.Encounter.Uploader.Banned);

    public static IQueryable<BestScore> BestScores(LoggingwayDbContext db, int cfcId, int? jobId = null)
    {
        var stats = RankableStats(db).Where(s => s.Encounter.CfcId == cfcId);
        if (jobId is not null)
            stats = stats.Where(s => s.JobId == jobId);

        return stats
            .GroupBy(s => new { s.CharacterId, s.JobId })
            .Select(g => new BestScore { CharacterId = g.Key.CharacterId!.Value, JobId = g.Key.JobId, PScore = g.Max(s => s.PScore!.Value) });
    }

    // Where a parse places against everyone else's best (its own character and job excluded), ties share a rank.
    // (0, 0) when the parse is not rankable. stat.Encounter must be loaded
    public static async Task<(long Rank, long Total)> PlaceAsync(LoggingwayDbContext db, EncounterPlayerStat stat, int cfcId, int? jobId, CancellationToken ct)
    {
        if (stat.PScore is not { } score || stat.CharacterId is not { } characterId || stat.Encounter.Outcome != EncounterOutcome.Clear)
            return (0, 0);
        return await PlaceAsync(db, characterId, stat.JobId, score, cfcId, jobId, ct);
    }

    // Same as above for a score already known to be rankable
    public static async Task<(long Rank, long Total)> PlaceAsync(LoggingwayDbContext db, long characterId, int characterJobId, double score, int cfcId, int? jobId, CancellationToken ct)
    {
        var others = BestScores(db, cfcId, jobId).Where(b => b.CharacterId != characterId || b.JobId != characterJobId);
        var better = await others.CountAsync(b => b.PScore > score, ct);
        var total = await others.CountAsync(ct);
        return (better + 1, total + 1);
    }
}
