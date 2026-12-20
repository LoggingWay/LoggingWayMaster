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
        var shortName = floor.Success ? $"{floor.Groups[1].Value}S"
            : name.Replace(" (Extreme)", " EX").Replace(" (Unreal)", " UNR").Replace(" (Ultimate)", " UL");
        return new DutyInfo(i, name, shortName, GameIcons.Url(row.Image), category, order);
    });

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
}
