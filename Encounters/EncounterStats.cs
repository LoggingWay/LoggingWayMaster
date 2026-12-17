using LoggingWayPlugin.Proto;

namespace LoggingWayMaster.Encounters;

public class PlayerTotals(PlayerEnterCombat join)
{
    public PlayerEnterCombat Join { get; } = join;
    public long Damage { get; set; }
    public long Healing { get; set; }
    public long Hits { get; set; }
    public long Crits { get; set; }
    public long DirectHits { get; set; }
}

public static class EncounterStats
{
    // Only players with a PlayerJoin event are tracked, which the plugin currently emits for the local player only.
    // DoT and HoT ticks are skipped: their Source is the affected actor, not whoever applied them.
    public static (double DurationSeconds, List<PlayerTotals> Players) Compute(IReadOnlyList<CombatEvent> events)
    {
        if (events.Count == 0)
            return (0, []);

        var players = new Dictionary<ulong, PlayerTotals>();
        foreach (var e in events)
        {
            switch (e.EventDataCase)
            {
                case CombatEvent.EventDataOneofCase.PlayerJoin:
                    players.TryAdd(e.Source.GameobjectId, new PlayerTotals(e.PlayerJoin));
                    break;
                case CombatEvent.EventDataOneofCase.DamageTaken when players.TryGetValue(e.Source.GameobjectId, out var p):
                    p.Damage += e.DamageTaken.Amount;
                    p.Hits++;
                    if (e.DamageTaken.Crit) p.Crits++;
                    if (e.DamageTaken.DirectHit) p.DirectHits++;
                    break;
                case CombatEvent.EventDataOneofCase.Healed when e.Healed.ActionId != 0 && players.TryGetValue(e.Source.GameobjectId, out var p):
                    p.Healing += e.Healed.Amount;
                    break;
            }
        }

        var start = events.Min(e => e.TimestampEpochMs);
        var end = events.Max(e => e.TimestampEpochMs);
        return ((end - start) / 1000.0, players.Values.ToList());
    }
}
