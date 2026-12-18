using LoggingWay.Contracts;
using LoggingWayMaster.Auth;
using LoggingWayMaster.Data;
using LoggingWayMaster.Encounters;
using Lumina;
using MessagePack;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using System.Security.Cryptography;
using DbEncounter = LoggingWayMaster.Data.Encounter;

namespace LoggingWayMaster.Api;

public static class EncounterEndpoints
{
    // Decompressed size, generous for a long fight with only the local player's events.
    // Also the limit on the compressed body, which is always smaller
    private const int MaxUploadBytes = 32 * 1024 * 1024;

    public static void MapEncounterEndpoints(this IEndpointRouteBuilder api)
    {
        var authed = api.MapGroup("").RequireAuthorization();
        authed.MapPost("encounters", SubmitEncounter)
            .RequireRateLimiting(RateLimits.Uploads)
            .WithMetadata(new RequestSizeLimitAttribute(MaxUploadBytes));

        var reads = authed.MapGroup("").RequireRateLimiting(RateLimits.Api);
        reads.MapGet("me/characters", GetMyCharacters);
        reads.MapGet("me/encounters", GetMyEncounters);
        reads.MapGet("me/rankings", GetMyRankings);
        reads.MapGet("encounters/{encounterId:long}/stats", GetEncounterStats);
        reads.MapGet("jobs/{jobId}", GetJob);
        reads.MapGet("leaderboards/{cfcId:int}", GetLeaderboard);
    }

    private static async Task<IResult> GetMyCharacters(ClaimsPrincipal principal, LoggingwayDbContext db, CancellationToken ct)
    {
        var userId = principal.UserId();
        var characters = await db.Characters.Where(c => c.UserId == userId).OrderBy(c => c.Name).ToListAsync(ct);
        return Results.Json(new GetMyCharactersReply { Characters = characters.Select(ToInfo).ToList() });
    }

    private static CharacterInfo ToInfo(Data.Character c) => new()
    {
        Name = c.Name,
        Homeworld = c.HomeWorld,
        Datacenter = c.DataCenter,
        PersistentKey = c.XivAuthKey,
    };

    // cfc_id 0 (or missing) returns the latest encounters across all duties
    private static async Task<IResult> GetMyEncounters([FromQuery(Name = "cfc_id")] int? cfcId, ClaimsPrincipal principal, LoggingwayDbContext db, CancellationToken ct)
    {
        var userId = principal.UserId();
        var query = db.Encounters.Where(e => e.UploadedBy == userId);
        if (cfcId is > 0)
            query = query.Where(e => e.CfcId == cfcId);

        var encounters = await query
            .OrderByDescending(e => e.UploadedAt)
            .Take(cfcId is > 0 ? 100 : 20)
            .Select(e => new { e.Id, e.CfcId, e.UploadedAt, e.Outcome })
            .ToListAsync(ct);

        return Results.Json(new GetMyEncountersReply
        {
            Encounters = encounters.Select(e => new EncounterSummary
            {
                EncounterId = e.Id,
                CfcId = (uint)e.CfcId,
                UploadedAt = new DateTimeOffset(e.UploadedAt).ToUnixTimeSeconds(),
                Outcome = e.Outcome,
            }).ToList(),
        });
    }

    // Processing is cheap enough to do inline, so the "job" is done by the time we reply and its id is the encounter id.
    // The plugin still goes through jobs/{id}, which keeps the door open for a real queue later.
    // The body arrives brotli compressed, the request decompression middleware has already undone it here
    private static async Task<IResult> SubmitEncounter(HttpRequest request, ClaimsPrincipal principal, LoggingwayDbContext db, GameData gameData, CancellationToken ct)
    {
        var userId = principal.UserId();
        if (request.ContentType != EncounterUpload.ContentType)
            return ApiResults.Error(415, "Encounters must be sent as MessagePack, please update the plugin");

        var payload = await ReadBodyAsync(request.Body, MaxUploadBytes, ct);
        if (payload is null)
            return ApiResults.Error(413, $"Encounter is larger than the {MaxUploadBytes / (1024 * 1024)} MB upload limit");

        // The plugin resends the exact same bytes when it never got our reply, answering with the first upload
        // lets it carry on as if that reply had arrived
        var hash = SHA256.HashData(payload);
        if (await FindDuplicateAsync(db, userId, hash, ct) is { } duplicate)
            return duplicate;

        EncounterUpload upload;
        try
        {
            upload = MessagePackSerializer.Deserialize<EncounterUpload>(payload, EncounterUpload.SerializerOptions, ct);
        }
        catch (MessagePackSerializationException)
        {
            return ApiResults.Error(400, "Body is not a valid encounter upload");
        }
        if (upload.FormatVersion != EncounterUpload.CurrentFormatVersion)
            return ApiResults.Error(400, $"Unsupported encounter format {upload.FormatVersion}, please update the plugin");

        var character = await FindUploaderCharacterAsync(db, userId, upload.Player, gameData, ct);
        if (character is null)
            return ApiResults.Error(422, $"{upload.Player.Name} is not one of your registered characters, enroll your characters before uploading encounters");

        var duration = upload.Info.DurationMs / 1000.0;
        var totals = EncounterStats.Compute(upload);
        var encounter = new DbEncounter
        {
            UploadedBy = userId,
            CfcId = (int)ResolveCfcId(upload.Info, gameData),
            Outcome = upload.Info.Outcome,
            Payload = payload,
            PayloadHash = hash,
        };
        encounter.PlayerStats.Add(new EncounterPlayerStat
        {
            CharacterId = character.Id,
            PlayerName = character.Name,
            JobId = upload.Player.ClassJob,
            TotalDamage = totals.Damage,
            TotalHealing = totals.Healing,
            TotalHits = totals.Hits,
            TotalCrits = totals.Crits,
            TotalDirectHits = totals.DirectHits,
            DurationSeconds = duration,
            PScore = PScore.Compute(upload, duration, gameData),
        });

        db.Encounters.Add(encounter);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Lost the race against a concurrent copy of the same upload, the unique index caught it
            db.ChangeTracker.Clear();
            if (await FindDuplicateAsync(db, userId, hash, ct) is { } raced)
                return raced;
            throw;
        }

        return NewEncounter(encounter.Id, encounter.UploadedAt);
    }

    private static IResult NewEncounter(long encounterId, DateTime uploadedAt) => Results.Json(new NewEncounterReply
    {
        JobId = encounterId.ToString(),
        QueuedAt = new DateTimeOffset(uploadedAt).ToUnixTimeSeconds(),
    });

    private static async Task<IResult?> FindDuplicateAsync(LoggingwayDbContext db, Guid userId, byte[] hash, CancellationToken ct)
    {
        var existing = await db.Encounters
            .Where(e => e.UploadedBy == userId && e.PayloadHash == hash)
            .Select(e => new { e.Id, e.UploadedAt })
            .FirstOrDefaultAsync(ct);
        return existing is null ? null : NewEncounter(existing.Id, existing.UploadedAt);
    }

    // Null once the body goes over limit. The decompressed bytes are counted here rather than trusting
    // the size limit to survive the decompression middleware
    private static async Task<byte[]?> ReadBodyAsync(Stream body, int limit, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        try
        {
            int read;
            while ((read = await body.ReadAsync(chunk, ct)) > 0)
            {
                if (buffer.Length + read > limit)
                    return null;
                buffer.Write(chunk, 0, read);
            }
        }
        // Kestrel enforcing the endpoint's RequestSizeLimit on the wire
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return null;
        }
        return buffer.ToArray();
    }

    // XivAuth gives us world names, the plugin a World row id
    private static async Task<Data.Character?> FindUploaderCharacterAsync(LoggingwayDbContext db, Guid userId, LocalPlayer player, GameData gameData, CancellationToken ct)
    {
        var world = gameData.GetExcelSheet<Lumina.Excel.Sheets.World>()!.TryGetRow(player.HomeWorld, out var row) ? row.Name.ExtractText() : null;
        var characters = await db.Characters.Where(c => c.UserId == userId && c.Name == player.Name).ToListAsync(ct);
        return characters.FirstOrDefault(c => string.Equals(c.HomeWorld, world, StringComparison.OrdinalIgnoreCase));
    }

    // The plugin sometimes sends cfc_id 0 (seen on Doma Castle and Akh Afah HM), but the game links each duty territory to its content finder entry
    private static uint ResolveCfcId(EncounterInfo info, GameData gameData)
    {
        if (info.CfcId != 0)
            return info.CfcId;
        var territories = gameData.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>()!;
        return territories.TryGetRow(info.TerritoryType, out var row) ? row.ContentFinderCondition.RowId : 0;
    }

    private static async Task<IResult> GetJob(string jobId, ClaimsPrincipal principal, LoggingwayDbContext db, CancellationToken ct)
    {
        var userId = principal.UserId();
        var stat = long.TryParse(jobId, out var encounterId) ? await FindStatAsync(db, encounterId, userId, ct) : null;
        if (stat is null)
            return ApiResults.Error(404, "Job not found");

        // Rank 0 means unranked
        var (rank, total) = await Rankings.PlaceAsync(db, stat, stat.Encounter.CfcId, stat.JobId, ct);
        return Results.Json(new PollJobResultReply
        {
            Ready = true,
            EncounterId = encounterId,
            Rank = rank,
            TotalRanked = total,
            Pscore = (float)(stat.PScore ?? 0),
        });
    }

    // The plugin shows a single player per encounter, which is the first of the uploader's characters
    private static Task<EncounterPlayerStat?> FindStatAsync(LoggingwayDbContext db, long encounterId, Guid userId, CancellationToken ct) =>
        db.EncounterPlayerStats
            .Include(s => s.Encounter)
            .Where(s => s.EncounterId == encounterId && s.Encounter.UploadedBy == userId)
            .OrderBy(s => s.Id)
            .FirstOrDefaultAsync(ct);

    private static async Task<IResult> GetEncounterStats(long encounterId, ClaimsPrincipal principal, LoggingwayDbContext db, CancellationToken ct)
    {
        var userId = principal.UserId();
        var stat = await FindStatAsync(db, encounterId, userId, ct);
        if (stat is null)
            return ApiResults.Error(404, "Encounter not found");

        // Rank is among the same job, global rank among every job on the duty
        var (rank, total) = await Rankings.PlaceAsync(db, stat, stat.Encounter.CfcId, stat.JobId, ct);
        var (globalRank, globalTotal) = await Rankings.PlaceAsync(db, stat, stat.Encounter.CfcId, null, ct);
        var duration = stat.DurationSeconds;
        return Results.Json(new GetEncountersStatsReply
        {
            PlayerStats = new EncounterPlayerBreakdown
            {
                Name = stat.PlayerName,
                JobId = (uint)stat.JobId,
                TotalDamage = stat.TotalDamage,
                TotalHealing = stat.TotalHealing,
                TotalHits = stat.TotalHits,
                TotalCrits = stat.TotalCrits,
                TotalDirectHits = stat.TotalDirectHits,
                Duration = (float)duration,
                Dps = duration > 0 ? (float)(stat.TotalDamage / duration) : 0,
                Hps = duration > 0 ? (float)(stat.TotalHealing / duration) : 0,
                CritRate = stat.TotalHits > 0 ? (float)stat.TotalCrits / stat.TotalHits : 0,
                DhRate = stat.TotalHits > 0 ? (float)stat.TotalDirectHits / stat.TotalHits : 0,
                Pscore = (float)(stat.PScore ?? 0),
                Rank = rank,
                TotalRanked = total,
                GlobalRank = globalRank,
                GlobalTotalRank = globalTotal,
            },
        });
    }

    // Best parse of each of the user's characters per duty and job, the same entries the leaderboards rank
    private static async Task<IResult> GetMyRankings(ClaimsPrincipal principal, LoggingwayDbContext db, CancellationToken ct)
    {
        var userId = principal.UserId();
        // A user has few enough parses to pick each best in memory, which also tells which encounter it came from
        var stats = await Rankings.RankableStats(db)
            .Where(s => s.Character!.UserId == userId)
            .Select(s => new { s.EncounterId, s.Encounter.CfcId, CharacterId = s.CharacterId!.Value, s.JobId, PScore = s.PScore!.Value })
            .ToListAsync(ct);
        var characters = await db.Characters.Where(c => c.UserId == userId).ToDictionaryAsync(c => c.Id, ct);

        var bests = stats
            .GroupBy(s => (s.CfcId, s.CharacterId, s.JobId))
            // Ties go to the earliest encounter
            .Select(g => g.OrderBy(s => s.EncounterId).MaxBy(s => s.PScore)!)
            .OrderBy(b => b.CfcId).ThenByDescending(b => b.PScore);

        var reply = new GetMyRankingsReply();
        foreach (var best in bests)
        {
            var (rank, total) = await Rankings.PlaceAsync(db, best.CharacterId, best.JobId, best.PScore, best.CfcId, best.JobId, ct);
            var (globalRank, globalTotal) = await Rankings.PlaceAsync(db, best.CharacterId, best.JobId, best.PScore, best.CfcId, null, ct);
            reply.Rankings.Add(new MyRanking
            {
                Character = ToInfo(characters[best.CharacterId]),
                CfcId = (uint)best.CfcId,
                JobId = (uint)best.JobId,
                EncounterId = best.EncounterId,
                Pscore = (float)best.PScore,
                Rank = rank,
                TotalRanked = total,
                GlobalRank = globalRank,
                GlobalTotalRank = globalTotal,
            });
        }
        return Results.Json(reply);
    }

    private const int LeaderboardSize = 100;

    // job_id 0 (or missing) ranks every job together
    private static async Task<IResult> GetLeaderboard(int cfcId, [FromQuery(Name = "job_id")] int? jobId, LoggingwayDbContext db, CancellationToken ct)
    {
        var scores = Rankings.BestScores(db, cfcId, jobId is > 0 ? jobId : null);
        var total = await scores.CountAsync(ct);
        var top = await scores.OrderByDescending(b => b.PScore).Take(LeaderboardSize).ToListAsync(ct);
        var characterIds = top.Select(b => b.CharacterId).Distinct().ToList();
        var characters = await db.Characters.Where(c => characterIds.Contains(c.Id)).ToDictionaryAsync(c => c.Id, ct);

        var reply = new GetLeaderBoardReply { TotalRanked = total };
        for (var i = 0; i < top.Count; i++)
        {
            reply.Entries.Add(new LeaderBoardEntry
            {
                Character = ToInfo(characters[top[i].CharacterId]),
                // Ties share a rank
                Rank = i > 0 && top[i].PScore == top[i - 1].PScore ? reply.Entries[i - 1].Rank : i + 1,
                Pscore = (float)top[i].PScore,
                JobId = (uint)top[i].JobId,
            });
        }
        return Results.Json(reply);
    }
}
