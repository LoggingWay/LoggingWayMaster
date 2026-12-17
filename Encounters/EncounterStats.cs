using LoggingWay.Contracts;

namespace LoggingWayMaster.Encounters;

public sealed class PlayerTotals
{
    public long Damage { get; set; }
    public long Healing { get; set; }
    public long Hits { get; set; }
    public long Crits { get; set; }
    public long DirectHits { get; set; }
}

public static class EncounterStats
{
    // Damage and healing include the player's pets and their damage/heal over time ticks.
    // Hit, crit and direct hit counts are the player's own direct hits only, as the rates depend on the player's stats
    public static PlayerTotals Compute(EncounterUpload upload)
    {
        var player = upload.Player.EntityId;
        var mine = upload.Actors.Where(a => a.Flags.HasFlag(ActorFlags.Pet)).Select(a => a.EntityId).Append(player).ToHashSet();
        var totals = new PlayerTotals();
        foreach (var e in upload.Events)
        {
            switch (e)
            {
                case Damage d when mine.Contains(d.Source) && !d.Flags.HasFlag(HitFlags.Miss):
                    totals.Damage += d.Amount;
                    if (d.Source != player)
                        break;
                    totals.Hits++;
                    if (d.Flags.HasFlag(HitFlags.Critical)) totals.Crits++;
                    if (d.Flags.HasFlag(HitFlags.DirectHit)) totals.DirectHits++;
                    break;
                case Heal h when mine.Contains(h.Source):
                    totals.Healing += h.Amount;
                    break;
                case Tick { Kind: TickKind.DamageOverTime } t when mine.Contains(t.Source):
                    totals.Damage += t.Amount;
                    break;
                case Tick { Kind: TickKind.HealOverTime } t when mine.Contains(t.Source):
                    totals.Healing += t.Amount;
                    break;
            }
        }
        return totals;
    }
}
