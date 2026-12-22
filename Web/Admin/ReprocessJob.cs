using LoggingWayMaster.Data;
using LoggingWayMaster.Encounters;
using Lumina;
using Microsoft.EntityFrameworkCore;

namespace LoggingWayMaster.Web.Admin;

public sealed record ReprocessStatus(
    int? CfcId, int Total, int Done, int Changed, int Skipped, int Failed,
    DateTime StartedAt, DateTime? FinishedAt, bool Cancelled, string? Error)
{
    public bool Running => FinishedAt is null;
}

// Reruns every stored payload through EncounterProcessing, for when stats or PScore change.
// One run at a time, in the background so a big table does not hold a request open. Progress lives in memory only
public sealed class ReprocessJob(IServiceScopeFactory scopes, GameData gameData, ILogger<ReprocessJob> logger)
{
    private const int BatchSize = 50;

    private readonly Lock _lock = new();
    private CancellationTokenSource? _cts;

    public ReprocessStatus? Status { get; private set; }

    public bool TryStart(int? cfcId, Guid adminId)
    {
        lock (_lock)
        {
            if (Status is { Running: true })
                return false;
            _cts = new CancellationTokenSource();
            Status = new ReprocessStatus(cfcId, 0, 0, 0, 0, 0, DateTime.UtcNow, null, false, null);
            var ct = _cts.Token;
            _ = Task.Run(() => RunAsync(cfcId, adminId, ct));
            return true;
        }
    }

    public void Cancel()
    {
        lock (_lock)
            _cts?.Cancel();
    }

    private async Task RunAsync(int? cfcId, Guid adminId, CancellationToken ct)
    {
        try
        {
            await using (var scope = scopes.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<LoggingwayDbContext>();
                Status = Status! with { Total = await Filter(db.Encounters, cfcId).CountAsync(ct) };
            }

            long lastId = 0;
            while (!ct.IsCancellationRequested)
            {
                // A fresh context per batch keeps the change tracker (and the payloads it holds) small
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<LoggingwayDbContext>();
                var batch = await Filter(db.Encounters, cfcId).Where(e => e.Id > lastId).OrderBy(e => e.Id).Take(BatchSize)
                    .Include(e => e.PlayerStats).ToListAsync(ct);
                if (batch.Count == 0)
                    break;

                int changed = 0, skipped = 0, failed = 0;
                foreach (var encounter in batch)
                {
                    switch (Reprocess(encounter, gameData, logger))
                    {
                        case ReprocessResult.Changed: changed++; break;
                        case ReprocessResult.Unsupported: skipped++; break;
                        case ReprocessResult.Failed: failed++; break;
                    }
                }
                await db.SaveChangesAsync(ct);
                lastId = batch[^1].Id;
                var s = Status!;
                Status = s with { Done = s.Done + batch.Count, Changed = s.Changed + changed, Skipped = s.Skipped + skipped, Failed = s.Failed + failed };
            }
            Status = Status! with { FinishedAt = DateTime.UtcNow, Cancelled = ct.IsCancellationRequested };
        }
        catch (OperationCanceledException)
        {
            Status = Status! with { FinishedAt = DateTime.UtcNow, Cancelled = true };
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Bulk reprocess failed");
            Status = Status! with { FinishedAt = DateTime.UtcNow, Error = ex.Message };
        }

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<LoggingwayDbContext>();
            var s = Status!;
            AdminLog.Add(db, adminId, "reprocess.finished", cfcId?.ToString(),
                $"{s.Done}/{s.Total} done, {s.Changed} changed, {s.Skipped} unsupported, {s.Failed} failed{(s.Cancelled ? ", cancelled" : "")}{(s.Error is null ? "" : ", error: " + s.Error)}");
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not log the end of a bulk reprocess");
        }
    }

    private static IQueryable<Data.Encounter> Filter(IQueryable<Data.Encounter> encounters, int? cfcId) =>
        cfcId is { } cfc ? encounters.Where(e => e.CfcId == cfc) : encounters;

    public enum ReprocessResult { Unchanged, Changed, Unsupported, Failed }

    // The encounter must have its PlayerStats loaded. Only touches the entity, the caller saves
    public static ReprocessResult Reprocess(Data.Encounter encounter, GameData gameData, Microsoft.Extensions.Logging.ILogger logger)
    {
        var stat = encounter.PlayerStats.OrderBy(s => s.Id).FirstOrDefault();
        if (stat is null || EncounterProcessing.TryRead(encounter.Payload) is not { } upload)
            return ReprocessResult.Unsupported;
        try
        {
            var before = (encounter.CfcId, encounter.Outcome, stat.JobId, stat.TotalDamage, stat.TotalHealing, stat.TotalHits, stat.TotalCrits, stat.TotalDirectHits, stat.DurationSeconds, stat.PScore);
            EncounterProcessing.Apply(upload, encounter, stat, gameData);
            var after = (encounter.CfcId, encounter.Outcome, stat.JobId, stat.TotalDamage, stat.TotalHealing, stat.TotalHits, stat.TotalCrits, stat.TotalDirectHits, stat.DurationSeconds, stat.PScore);
            return before == after ? ReprocessResult.Unchanged : ReprocessResult.Changed;
        }
        // A payload the current code chokes on should not stop the rest of the run
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Reprocessing encounter {EncounterId} failed", encounter.Id);
            return ReprocessResult.Failed;
        }
    }
}
