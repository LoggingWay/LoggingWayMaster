using Lumina;
using Lumina.Excel.Sheets;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;

namespace LoggingWayMaster.Web;

public enum Role { Tank, Healer, Dps }

public sealed record JobInfo(uint Id, string Abbreviation, string Name, Role Role)
{
    // 062100 + job id is the framed job icon
    public string Icon => GameIcons.Url(62100 + Id);
    public string RoleClass => Role.ToString().ToLowerInvariant();
}

public sealed record DutyInfo(uint Id, string Name, string ShortName, string Banner, string Category, int CategoryOrder);

public sealed record SavageTier(string Name, IReadOnlyList<DutyInfo> Floors);

public sealed record ActionInfo(uint Id, string Name, string Icon, bool IsGcd, bool IsAutoAttack, double RecastSeconds);

public sealed record StatusInfo(uint Id, string Name, string Icon, bool IsPermanent);

// Names and icons for the ids we store, resolved from the game sheets
public sealed partial class GameInfo(GameData gameData)
{
    // Cooldown group shared by every weaponskill and spell
    private const int GcdGroup = 58;
    private const uint AutoAttackCategory = 1;

    private readonly ConcurrentDictionary<uint, JobInfo> _jobs = new();
    private readonly ConcurrentDictionary<uint, DutyInfo> _duties = new();
    private readonly ConcurrentDictionary<uint, ActionInfo> _actions = new();
    private readonly ConcurrentDictionary<uint, StatusInfo> _statuses = new();
    private IReadOnlyList<JobInfo>? _combatJobs;
    private IReadOnlyList<DutyInfo>? _ultimates;
    private SavageTier? _currentTier;

    // What everyone calls them, the initials don't always match
    private static readonly (string Name, string Short)[] UltimateNames =
    [
        ("The Unending Coil of Bahamut", "UCoB"), ("The Weapon's Refrain", "UWU"), ("The Epic of Alexander", "TEA"),
        ("Dragonsong's Reprise", "DSR"), ("The Omega Protocol", "TOP"), ("Futures Rewritten", "FRU"),
    ];

    public JobInfo Job(uint id) => _jobs.GetOrAdd(id, i =>
    {
        if (!gameData.GetExcelSheet<ClassJob>()!.TryGetRow(i, out var row))
            return new JobInfo(i, "???", "Unknown", Role.Dps);
        var role = row.Role switch { 1 => Role.Tank, 4 => Role.Healer, _ => Role.Dps };
        return new JobInfo(i, row.Abbreviation.ExtractText(), TitleCase(row.Name.ExtractText()), role);
    });

    // Every job that can be ranked, tanks then healers then dps in the game's own order
    public IReadOnlyList<JobInfo> CombatJobs => _combatJobs ??= gameData.GetExcelSheet<ClassJob>()!
        .Where(j => j.JobIndex > 0 && !j.IsLimitedJob && j.Role is >= 1 and <= 4)
        .OrderBy(j => j.Role switch { 1 => 0, 4 => 1, _ => 2 })
        .ThenBy(j => j.UIPriority)
        .Select(j => Job(j.RowId))
        .ToList();

    public DutyInfo Duty(uint id) => _duties.GetOrAdd(id, i =>
    {
        if (!gameData.GetExcelSheet<ContentFinderCondition>()!.TryGetRow(i, out var row) || row.Name.IsEmpty)
            return new DutyInfo(i, i == 0 ? "Unknown duty" : $"Duty {i}", i == 0 ? "?" : $"#{i}", GameIcons.Url(0), "Other", 9);
        var name = Capitalize(row.Name.ExtractText());
        var (category, order) = name switch
        {
            _ when name.EndsWith("(Ultimate)") => ("Ultimate", 0),
            _ when name.EndsWith("(Savage)") => ("Savage", 1),
            _ when name.EndsWith("(Extreme)") => ("Extreme", 2),
            _ when name.EndsWith("(Unreal)") => ("Unreal", 3),
            _ => (row.ContentType.ValueNullable?.Name.ExtractText() is { Length: > 0 } type ? type : "Other", 4),
        };
        var floor = SavageFloor().Match(name);
        var shortName = floor.Success ? $"{FloorName(name, floor.Groups[1].Value)}S"
            : category == "Ultimate" ? UltimateShortName(name)
            : name.Replace(" (Extreme)", " EX").Replace(" (Unreal)", " UNR");
        return new DutyInfo(i, name, shortName, GameIcons.Url(row.Image), category, order);
    });

    // Each AAC tier numbers its floors M1 to M4 again, players count on from the previous tiers (M9S is Heavyweight M1)
    private static string FloorName(string name, string floor) =>
        name.StartsWith("AAC Cruiserweight") ? $"M{int.Parse(floor[1..]) + 4}"
        : name.StartsWith("AAC Heavyweight") ? $"M{int.Parse(floor[1..]) + 8}"
        : floor;

    // The community names, or the initials ("Dancing Mad (Ultimate)" is DMU)
    private static string UltimateShortName(string name) =>
        UltimateNames.FirstOrDefault(u => name.StartsWith(u.Name, StringComparison.OrdinalIgnoreCase)).Short
        ?? string.Concat(name.Replace(" (Ultimate)", "").Split(' ').Where(w => w.Length > 0 && char.IsUpper(w[0])).Select(w => w[0])) + "U";

    // Every ultimate in release order, one row per name
    public IReadOnlyList<DutyInfo> Ultimates => _ultimates ??= gameData.GetExcelSheet<ContentFinderCondition>()!
        .Where(r => !r.Name.IsEmpty)
        .Select(r => Duty(r.RowId))
        .Where(d => d.Category == "Ultimate")
        .GroupBy(d => d.Name).Select(g => g.MinBy(d => d.Id)!)
        .OrderBy(d => d.Id)
        .ToList();

    // The latest four savage floors, a tier is always released together
    public SavageTier CurrentTier => _currentTier ??= LoadCurrentTier();

    private SavageTier LoadCurrentTier()
    {
        var floors = gameData.GetExcelSheet<ContentFinderCondition>()!
            .Where(r => !r.Name.IsEmpty)
            .Select(r => Duty(r.RowId))
            // Criterion dungeons have savage modes too ("Another Aloalo Island (Savage)")
            .Where(d => d.Category == "Savage" && !d.Name.StartsWith("Another "))
            .OrderByDescending(d => d.Id).Take(4).OrderBy(d => d.Id)
            .ToList();
        // "AAC Heavyweight M1 (Savage)" is the "AAC Heavyweight" tier, older tiers have one name per floor
        var tier = floors.Count > 0 ? TierName().Match(floors[0].Name) : null;
        return new SavageTier(tier is { Success: true } ? tier.Groups[1].Value : "Savage", floors);
    }

    public ActionInfo Action(uint id) => _actions.GetOrAdd(id, i =>
    {
        if (!gameData.GetExcelSheet<Lumina.Excel.Sheets.Action>()!.TryGetRow(i, out var row))
            return new ActionInfo(i, $"Action {i}", GameIcons.Url(0), false, false, 0);
        return new ActionInfo(i, Capitalize(row.Name.ExtractText()), GameIcons.Url(row.Icon),
            row.CooldownGroup == GcdGroup || row.AdditionalCooldownGroup == GcdGroup,
            row.ActionCategory.RowId == AutoAttackCategory,
            row.Recast100ms / 10.0);
    });

    public StatusInfo Status(uint id) => _statuses.GetOrAdd(id, i =>
        gameData.GetExcelSheet<Status>()!.TryGetRow(i, out var row)
            ? new StatusInfo(i, Capitalize(row.Name.ExtractText()), GameIcons.Url(row.Icon), row.IsPermanent)
            : new StatusInfo(i, $"Status {i}", GameIcons.Url(0), false));

    // HQ items come with a million added to their id
    public (string Name, string Icon) Item(uint id) =>
        gameData.GetExcelSheet<Item>()!.TryGetRow(id % 1_000_000, out var row)
            ? (Capitalize(row.Name.ExtractText()), GameIcons.Url(row.Icon))
            : ($"Item {id}", GameIcons.Url(0));

    private static string TitleCase(string s) => CultureInfo.InvariantCulture.TextInfo.ToTitleCase(s);

    // The sheets have a few lowercase names ("attack", "the Unmaking (Extreme)")
    private static string Capitalize(string s) => s.Length > 0 ? char.ToUpperInvariant(s[0]) + s[1..] : s;

    [GeneratedRegex(@"\b(M\d+|P\d+|E\d+|O\d+) \(Savage\)$")]
    private static partial Regex SavageFloor();

    [GeneratedRegex(@"^(.+) [A-Z]\d+ \(Savage\)$")]
    private static partial Regex TierName();
}
