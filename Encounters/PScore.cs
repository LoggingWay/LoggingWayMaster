using LoggingWayPlugin.Proto;
using Lumina;

namespace LoggingWayMaster.Encounters;

// Performance score: each hit is turned back into the potency that produced it by dividing out the player's stats and buffs,
// so the score reflects rotation and uptime rather than gear. It is only computed for players that can be baselined,
// meaning at least one hit landed while unmedicated and without weakness. Food is not required for now.
public static class PScore
{
    // Status ids, PvE versions (several of these names have a PvP or older status with another id)
    private const uint Weakness = 43, BrinkOfDeath = 44, Medicated = 49;
    private const uint InnerRelease = 1177, Devilment = 1825, BattleLitany = 786, ChainStratagem = 1221,
        WanderersMinuet = 2216, BattleVoice = 141, ArmysPaeon = 2218, Embolden = 1239, Dokumori = 3849;

    private readonly record struct Buff(double Physical, double Magical)
    {
        public static Buff Percent(int physical, int magical) => new(1.0 + physical / 100.0, 1.0 + magical / 100.0);
    }

    // Damage dealt buffs on the attacker, by status id
    private static readonly Dictionary<uint, Buff> Buffs = new()
    {
        [Embolden] = Buff.Percent(0, 10),
    };

    // Damage taken debuffs on the target, by status id
    private static readonly Dictionary<uint, Buff> Debuffs = new()
    {
        [Dokumori] = Buff.Percent(5, 5),
    };

    // Crit / direct hit rate buffs, by status id. On a guaranteed crit / direct hit the extra rate is turned into damage instead.
    // They count whoever applied them, and Chain Stratagem sits on the target rather than the attacker.
    private static readonly Dictionary<uint, double> CriticalRateBuffs = new()
    {
        [Devilment] = 1.2,
        [BattleLitany] = 1.1,
        [ChainStratagem] = 1.1,
        [WanderersMinuet] = 1.02,
    };
    private static readonly Dictionary<uint, double> DirectHitRateBuffs = new()
    {
        [Devilment] = 1.2,
        [BattleVoice] = 1.2,
        [ArmysPaeon] = 1.03,
    };

    // Main, sub and div stat modifiers, indexed by level - 1
    private readonly record struct LevelModifier(int Main, int Sub, int Div);

    private static readonly LevelModifier[] LevelModifiers =
    [
        new(20, 56, 56), new(21, 57, 57), new(22, 60, 60), new(24, 62, 62), new(26, 65, 65),
        new(27, 68, 68), new(29, 70, 70), new(31, 73, 73), new(33, 76, 76), new(35, 78, 78),
        new(36, 82, 82), new(38, 85, 85), new(41, 89, 89), new(44, 93, 93), new(46, 96, 96),
        new(49, 100, 100), new(52, 104, 104), new(54, 109, 109), new(57, 113, 113), new(60, 116, 116),
        new(63, 122, 122), new(67, 127, 127), new(71, 133, 133), new(74, 138, 138), new(78, 144, 144),
        new(81, 150, 150), new(85, 155, 155), new(89, 162, 162), new(92, 168, 168), new(97, 173, 173),
        new(101, 181, 181), new(106, 188, 188), new(110, 194, 194), new(115, 202, 202), new(119, 209, 209),
        new(124, 215, 215), new(128, 223, 223), new(134, 229, 229), new(139, 236, 236), new(144, 244, 244),
        new(150, 253, 253), new(155, 263, 263), new(161, 272, 272), new(166, 283, 283), new(171, 292, 292),
        new(177, 302, 302), new(183, 311, 311), new(189, 322, 322), new(196, 331, 331), new(202, 341, 341),
        new(204, 342, 366), new(205, 344, 392), new(207, 345, 418), new(209, 346, 444), new(210, 347, 470),
        new(212, 349, 496), new(214, 350, 522), new(215, 351, 548), new(217, 352, 574), new(218, 354, 600),
        new(224, 355, 630), new(228, 356, 660), new(236, 357, 690), new(244, 358, 720), new(252, 359, 750),
        new(260, 360, 780), new(268, 361, 810), new(276, 362, 840), new(284, 363, 870), new(292, 364, 900),
        new(296, 365, 940), new(300, 366, 980), new(305, 367, 1020), new(310, 368, 1060), new(315, 370, 1100),
        new(320, 372, 1140), new(325, 374, 1180), new(330, 376, 1220), new(335, 378, 1260), new(340, 380, 1300),
        new(345, 382, 1360), new(350, 384, 1420), new(355, 386, 1480), new(360, 388, 1540), new(365, 390, 1600),
        new(370, 392, 1660), new(375, 394, 1720), new(380, 396, 1780), new(385, 398, 1840), new(390, 400, 1900),
        new(395, 402, 1988), new(400, 404, 2076), new(405, 406, 2164), new(410, 408, 2252), new(415, 410, 2340),
        new(420, 412, 2428), new(425, 414, 2516), new(430, 416, 2604), new(435, 418, 2692), new(440, 420, 2780),
    ];

    // Action names that always crit / direct hit, their potency is scaled up accordingly. Taken from the PvE actions whose
    // description says "damage dealt is increased when under an effect that raises critical hit rate / direct hit rate".
    // Actions only guaranteed under a condition (Opo-opo form, Reassemble, Life Surge...) are not listed, Inner Release is handled apart.
    private static readonly HashSet<string> GuaranteedCriticalHit =
    [
        "Midare Setsugekka", "Kaeshi: Setsugekka", "Tendo Setsugekka", "Tendo Kaeshi Setsugekka", "Ogi Namikiri", "Kaeshi: Namikiri",
        "Chaotic Cyclone", "Inner Chaos", "Primal Rend", "Primal Ruination", "Starfall Dance", "Full Metal Field",
    ];
    private static readonly HashSet<string> GuaranteedDirectHit =
    [
        "Chaotic Cyclone", "Inner Chaos", "Primal Rend", "Primal Ruination", "Starfall Dance", "Full Metal Field",
    ];

    // Known potencies per action name, the estimate snaps to the closest one
    private static readonly Dictionary<string, int[]> Thresholds = new()
    {
        ["Riposte"] = [130],
        ["Zwerchhau"] = [100, 150],
        ["Redoublement"] = [100, 230],
        ["Jolt"] = [170],
        ["Verthunder"] = [360],
        ["Veraero"] = [360],
        ["Corps-a-corps"] = [130],
        ["Scatter"] = [120, 170],
        ["Verthunder II"] = [140],
        ["Veraero II"] = [140],
        ["Verfire"] = [380],
        ["Verstone"] = [380],
        ["Displacement"] = [180],
        ["Engagement"] = [180],
        ["Fleche"] = [480],
        ["Moulinet"] = [60],
        ["Contre Sixte"] = [420],
        ["Jolt II"] = [280],
        ["Impact"] = [210, 260],
        ["Reprise"] = [100],
        ["Verthunder III"] = [440],
        ["Veraero III"] = [440],
        ["Jolt III"] = [360],
        ["Vice of Thorns"] = [950, 427],
        ["Prefulgence"] = [1200, 540],
        ["Enchanted Riposte"] = [340],
        ["Enchanted Zwerchhau"] = [380, 190],
        ["Enchanted Redoublement"] = [560, 190],
        ["Enchanted Moulinet"] = [130],
        ["Enchanted Moulinet Deux"] = [140],
        ["Enchanted Moulinet Trois"] = [150],
        ["Verflare"] = [650, 292],
        ["Verholy"] = [650, 292],
        ["Enchanted Reprise"] = [420],
        ["Scorch"] = [750, 337],
        ["Resolution"] = [850, 382],
        ["Grand Impact"] = [600, 270],
    };

    private static readonly HashSet<uint> Casters = [6, 7, 24, 25, 26, 27, 28, 33, 35, 36, 40, 42];
    private static readonly HashSet<uint> PhysicalRanged = [5, 23, 31, 38];
    private static readonly HashSet<uint> Tanks = [1, 3, 19, 21, 32, 37];

    // Score of every player that could be baselined, by game object id
    public static Dictionary<ulong, double> Compute(IReadOnlyList<CombatEvent> events, double durationSeconds, GameData gameData)
    {
        var classJobs = gameData.GetExcelSheet<Lumina.Excel.Sheets.ClassJob>();
        var players = new Dictionary<ulong, PlayerEnterCombat>();
        var jobModifiers = new Dictionary<ulong, int>();
        var baselines = new Dictionary<ulong, double>();
        foreach (var e in events)
        {
            switch (e.EventDataCase)
            {
                case CombatEvent.EventDataOneofCase.PlayerJoin when e.PlayerJoin.Level is > 0 and <= 100
                    && classJobs.TryGetRow(e.PlayerJoin.JobId, out var classJob) && PrimaryStatModifier(classJob) is > 0 and var jobModifier:
                    if (players.TryAdd(e.Source.GameobjectId, e.PlayerJoin))
                        jobModifiers[e.Source.GameobjectId] = jobModifier;
                    break;
                case CombatEvent.EventDataOneofCase.DamageTaken when HasSnapshots(e) && players.TryGetValue(e.Source.GameobjectId, out var player):
                    var statuses = e.SourceSnapshot.StatusEffects.Select(s => s.Id).ToHashSet();
                    if (!statuses.Contains(Medicated) && !statuses.Contains(Weakness) && !statuses.Contains(BrinkOfDeath))
                        baselines[e.Source.GameobjectId] = CharacterMultiplier(player, jobModifiers[e.Source.GameobjectId], e.LocalSnapshot);
                    break;
            }
        }

        var actions = gameData.GetExcelSheet<Lumina.Excel.Sheets.Action>();
        var potencies = baselines.Keys.ToDictionary(id => id, _ => 0.0);
        foreach (var e in events)
        {
            if (e.EventDataCase != CombatEvent.EventDataOneofCase.DamageTaken || !HasSnapshots(e) || !baselines.TryGetValue(e.Source.GameobjectId, out var baseline))
                continue;
            if (!actions.TryGetRow(e.DamageTaken.ActionId, out var action))
                continue;

            var player = players[e.Source.GameobjectId];
            var hit = e.DamageTaken;
            var stats = e.LocalSnapshot;
            var mod = LevelModifiers[player.Level - 1];
            var characterMultiplier = CharacterMultiplier(player, jobModifiers[e.Source.GameobjectId], stats);
            var determination = 1.0 + Math.Floor(140d * (stats.Determination - mod.Main) / mod.Div) / 1000d;
            var critical = Math.Floor(200d * (stats.CriticalHit - mod.Sub) / mod.Div + 1400) / 1000d;

            // Damage buffs on the attacker and damage taken debuffs on the target. Whatever the player applied themselves is
            // part of their performance (internal), what came from others is divided out (external)
            var sourceStatuses = e.SourceSnapshot.StatusEffects;
            var targetStatuses = e.TargetSnapshot?.StatusEffects ?? [];
            double internalPhysical = 1.0, internalMagical = 1.0, externalPhysical = 1.0, externalMagical = 1.0;
            void ApplyModifiers(IEnumerable<StatusEffectSnapshot> statuses, Dictionary<uint, Buff> modifiers)
            {
                foreach (var status in statuses)
                {
                    if (!modifiers.TryGetValue(status.Id, out var buff))
                        continue;
                    if (status.SourceId == player.GameobjectId)
                    {
                        internalPhysical *= buff.Physical;
                        internalMagical *= buff.Magical;
                    }
                    else
                    {
                        externalPhysical *= buff.Physical;
                        externalMagical *= buff.Magical;
                    }
                }
            }
            ApplyModifiers(sourceStatuses, Buffs);
            ApplyModifiers(targetStatuses, Debuffs);

            var name = action.Name.ExtractText();
            var innerRelease = name is "Fell Cleave" or "Decimate" && sourceStatuses.Any(s => s.Id == InnerRelease);

            // Crit and direct hit rate buffs turn into flat damage on guaranteed crits / direct hits
            var rateStatuses = sourceStatuses.Concat(targetStatuses).Select(s => s.Id).ToHashSet();
            var localBuffs = 1.0;
            if (innerRelease || GuaranteedCriticalHit.Contains(name))
            {
                foreach (var id in rateStatuses)
                    localBuffs *= CriticalRateBuffs.GetValueOrDefault(id, 1.0);
            }
            if (innerRelease || GuaranteedDirectHit.Contains(name))
            {
                foreach (var id in rateStatuses)
                {
                    // Kept from the original: Devilment only counts once on actions that are also guaranteed crits
                    if (id == Devilment && GuaranteedCriticalHit.Contains(name))
                        continue;
                    localBuffs *= DirectHitRateBuffs.GetValueOrDefault(id, 1.0);
                }
            }

            var magic = hit.DamageType == DamageType.Magic;
            var typedBuffs = magic ? externalMagical * internalMagical : externalPhysical * internalPhysical;
            var multiplier = localBuffs * typedBuffs * characterMultiplier * determination * (hit.DirectHit ? 1.25 : 1.0) * (hit.Crit ? critical : 1.0);
            double potency = (uint)Math.Round(hit.Amount / multiplier);
            var rawPotency = potency;
            if (Thresholds.TryGetValue(name, out var known))
                potency = known.MinBy(x => Math.Abs(x - potency));

            if (name == "Flare")
            {
                if (hit.MainTarget && potency is 235 or 260)
                    potency = 240;
                else if (!hit.MainTarget && potency == 240)
                    potency = rawPotency < 240 ? 235 : 268;
            }

            if (innerRelease) potency *= 2.0;
            if (GuaranteedCriticalHit.Contains(name)) potency *= 1.6;
            if (GuaranteedDirectHit.Contains(name)) potency *= 1.25;

            potencies[e.Source.GameobjectId] += Math.Round(1000.0 * potency * (magic ? internalMagical : internalPhysical) * characterMultiplier / baseline) / 1000d;
        }

        return potencies.ToDictionary(p => p.Key, p => durationSeconds > 0 ? 2.5 * p.Value / durationSeconds : 0);
    }

    private static bool HasSnapshots(CombatEvent e) => e.SourceSnapshot is not null && e.LocalSnapshot is not null;

    // Job attribute modifier of the job's main stat, the one attack power is derived from. 0 when the job has none
    private static int PrimaryStatModifier(Lumina.Excel.Sheets.ClassJob classJob) => classJob.PrimaryStat switch
    {
        1 => classJob.ModifierStrength,
        2 => classJob.ModifierDexterity,
        4 => classJob.ModifierIntelligence,
        5 => classJob.ModifierMind,
        _ => 0,
    };

    // Job traits, tenacity, attack power and weapon damage, following the AkhMorning damage formula
    // (https://www.akhmorning.com/allagan-studies/how-to-be-a-math-wizard/shadowbringers/damage-and-healing/)
    private static double CharacterMultiplier(PlayerEnterCombat player, int jobModifier, LocalPlayerSnapshot stats)
    {
        var mod = LevelModifiers[player.Level - 1];
        var level = (int)player.Level;
        var tank = Tanks.Contains(player.JobId);
        var levelAttack = tank ? (level - 90) * 3.4 + 156 : (level - 90) * 4.2 + 195;
        var attack = Math.Floor(100 + levelAttack * (stats.AttackPower - mod.Main) / mod.Main) / 100;
        var traits = Casters.Contains(player.JobId) ? 1.3 : PhysicalRanged.Contains(player.JobId) ? 1.2 : 1.0;
        var tenacity = tank ? (1000 + Math.Floor(112d * (stats.Tenacity - mod.Sub) / mod.Div)) / 1000d : 1.0;
        // f(WD) is a percentage that also carries the job's base attribute, not the raw weapon damage
        var weaponDamage = (Math.Floor(mod.Main * jobModifier / 1000d) + player.WeaponDamage) / 100;
        return traits * tenacity * Math.Floor(100 * attack * weaponDamage) / 100;
    }
}
