using LoggingWay.Contracts;
using LoggingWayMaster.Data;
using Lumina;
using MessagePack;
using DbEncounter = LoggingWayMaster.Data.Encounter;

namespace LoggingWayMaster.Encounters;

// Everything derived from an upload, shared by the upload endpoint and admin reprocessing so both always agree
public static class EncounterProcessing
{
    // Null when the bytes are not a MessagePack upload of the current format (rows from the protobuf era, old plugins)
    public static EncounterUpload? TryRead(byte[] payload)
    {
        try
        {
            var upload = MessagePackSerializer.Deserialize<EncounterUpload>(payload, EncounterUpload.SerializerOptions);
            return upload.FormatVersion == EncounterUpload.CurrentFormatVersion ? upload : null;
        }
        catch (MessagePackSerializationException)
        {
            return null;
        }
    }

    // Fills in the duty, outcome and the uploader's stat. The stat's character is left alone, it is resolved at upload time.
    // Everything is computed before anything is assigned, so a throw leaves the entities untouched
    public static void Apply(EncounterUpload upload, DbEncounter encounter, EncounterPlayerStat stat, GameData gameData)
    {
        var duration = upload.Info.DurationMs / 1000.0;
        var totals = EncounterStats.Compute(upload);
        var pscore = PScore.Compute(upload, duration, gameData);
        var cfcId = (int)ResolveCfcId(upload.Info, gameData);
        encounter.CfcId = cfcId;
        encounter.Outcome = upload.Info.Outcome;
        stat.JobId = upload.Player.ClassJob;
        stat.TotalDamage = totals.Damage;
        stat.TotalHealing = totals.Healing;
        stat.TotalHits = totals.Hits;
        stat.TotalCrits = totals.Crits;
        stat.TotalDirectHits = totals.DirectHits;
        stat.DurationSeconds = duration;
        stat.PScore = pscore;
    }

    // The plugin sometimes sends cfc_id 0 (seen on Doma Castle and Akh Afah HM), but the game links each duty territory to its content finder entry
    private static uint ResolveCfcId(EncounterInfo info, GameData gameData)
    {
        if (info.CfcId != 0)
            return info.CfcId;
        var territories = gameData.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>()!;
        return territories.TryGetRow(info.TerritoryType, out var row) ? row.ContentFinderCondition.RowId : 0;
    }
}
