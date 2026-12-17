using Google.Protobuf;
using LoggingWayMaster.Auth;
using LoggingWayMaster.Data;
using LoggingWayMaster.Encounters;
using LoggingWayPlugin.Proto;
using Lumina;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using DbEncounter = LoggingWayMaster.Data.Encounter;

namespace LoggingWayMaster.Api;

public static class EncounterEndpoints
{
    public static void MapEncounterEndpoints(this IEndpointRouteBuilder api)
    {
        var authed = api.MapGroup("").RequireAuthorization();
        authed.MapGet("me/characters", GetMyCharacters);
        authed.MapGet("me/encounters", GetMyEncounters);
        authed.MapPost("encounters", SubmitEncounter);
        authed.MapGet("encounters/{encounterId:long}/stats", GetEncounterStats);
        authed.MapGet("jobs/{jobId}", GetJob);
        authed.MapGet("leaderboards/{cfcId:int}", GetLeaderboard);
    }

    private static async Task<IResult> GetMyCharacters(ClaimsPrincipal principal, LoggingwayDbContext db, CancellationToken ct)
    {
        var userId = principal.UserId();
        var characters = await db.Characters.Where(c => c.UserId == userId).OrderBy(c => c.Name).ToListAsync(ct);
        var reply = new GetMyCharactersReply();
        reply.Characters.AddRange(characters.Select(ToProto));
        return ApiResults.Proto(reply);
    }

    private static LoggingWayPlugin.Proto.Character ToProto(Data.Character c) => new()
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
            .Select(e => new { e.Id, e.CfcId, e.UploadedAt })
            .ToListAsync(ct);

        var reply = new GetMyEncountersReply();
        reply.Encounters.AddRange(encounters.Select(e => new LoggingWayPlugin.Proto.Encounter
        {
            EncounterId = e.Id,
            CfcId = (uint)e.CfcId,
            UploadedAt = new DateTimeOffset(e.UploadedAt).ToUnixTimeSeconds(),
        }));
        return ApiResults.Proto(reply);
    }

    // Processing is cheap enough to do inline, so the "job" is done by the time we reply and its id is the encounter id.
    // The plugin still goes through jobs/{id}, which keeps the door open for a real queue later.
    private static async Task<IResult> SubmitEncounter(HttpRequest request, ClaimsPrincipal principal, LoggingwayDbContext db, GameData gameData, CancellationToken ct)
    {
        var userId = principal.UserId();

        using var buffer = new MemoryStream();
        await request.Body.CopyToAsync(buffer, ct);
        var payload = buffer.ToArray();

        NewEncounterRequest submission;
        try
        {
            submission = NewEncounterRequest.Parser.ParseFrom(payload);
        }
        catch (InvalidProtocolBufferException)
        {
            return ApiResults.Error(400, "Body is not a valid NewEncounterRequest protobuf");
        }

        var characters = await db.Characters.Where(c => c.UserId == userId).ToListAsync(ct);
        if (characters.Count == 0)
            return ApiResults.Error(422, "No characters registered, enroll your characters before uploading encounters");

        var (duration, players) = EncounterStats.Compute(submission.Events);
        var pscores = PScore.Compute(submission.Events, duration, gameData);
        var encounter = new DbEncounter
        {
            UploadedBy = userId,
            CfcId = (int)ResolveCfcId(submission, gameData),
            Payload = payload,
        };
        foreach (var player in players)
        {
            // Name only: PlayerJoin carries a homeworld id while XivAuth gives us world names
            var character = characters.FirstOrDefault(c => c.Name == player.Join.Name);
            if (character is null)
                continue;
            encounter.PlayerStats.Add(new EncounterPlayerStat
            {
                CharacterId = character.Id,
                PlayerName = character.Name,
                JobId = (int)player.Join.JobId,
                TotalDamage = player.Damage,
                TotalHealing = player.Healing,
                TotalHits = player.Hits,
                TotalCrits = player.Crits,
                TotalDirectHits = player.DirectHits,
                DurationSeconds = duration,
                PScore = pscores.TryGetValue(player.Join.GameobjectId, out var pscore) ? pscore : null,
            });
        }
        if (encounter.PlayerStats.Count == 0)
            return ApiResults.Error(422, "None of your registered characters took part in this encounter");

        db.Encounters.Add(encounter);
        await db.SaveChangesAsync(ct);

        return ApiResults.Proto(new NewEncounterReply
        {
            Jobid = encounter.Id.ToString(),
            QueuedAt = new DateTimeOffset(encounter.UploadedAt).ToUnixTimeSeconds(),
        });
    }

    // The plugin sometimes sends cfc_id 0 (seen on Doma Castle and Akh Afah HM), but the start/end events always carry
    // the territory, and the game links each duty territory to its content finder entry
    private static uint ResolveCfcId(NewEncounterRequest submission, GameData gameData)
    {
        if (submission.CfcId != 0)
            return submission.CfcId;

        var territories = gameData.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>();
        foreach (var e in submission.Events)
        {
            var (cfcId, territory) = e.EventDataCase switch
            {
                CombatEvent.EventDataOneofCase.EncounterStart => (e.EncounterStart.CfcId, e.EncounterStart.Territorytype),
                CombatEvent.EventDataOneofCase.EncounterEnd => (e.EncounterEnd.CfcId, e.EncounterEnd.Territorytype),
                _ => (0u, 0u),
            };
            if (cfcId != 0)
                return cfcId;
            if (territory != 0 && territories.TryGetRow(territory, out var row) && row.ContentFinderCondition.RowId != 0)
                return row.ContentFinderCondition.RowId;
        }
        return 0;
    }

    private static async Task<IResult> GetJob(string jobId, ClaimsPrincipal principal, LoggingwayDbContext db, CancellationToken ct)
    {
        var userId = principal.UserId();
        var stat = long.TryParse(jobId, out var encounterId) ? await FindStatAsync(db, encounterId, userId, ct) : null;
        if (stat is null)
            return ApiResults.Error(404, "Job not found");

        // Rank 0 means unranked
        var (rank, total) = await Rankings.PlaceAsync(db, stat, stat.Encounter.CfcId, stat.JobId, ct);
        return ApiResults.Proto(new PollJobResultReply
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
        return ApiResults.Proto(new GetEncountersStatsReply
        {
            Playerstats = new EncounterPlayerBreakdown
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
            reply.Entry.Add(new LeaderBoardEntry
            {
                Char = ToProto(characters[top[i].CharacterId]),
                // Ties share a rank
                Rank = i > 0 && top[i].PScore == top[i - 1].PScore ? reply.Entry[i - 1].Rank : i + 1,
                Psccore = (float)top[i].PScore,
                Jobid = (uint)top[i].JobId,
            });
        }
        return ApiResults.Proto(reply);
    }
}
