using LoggingWay.Contracts;
using LoggingWayMaster.Data;
using Lumina;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using Lumina.Text.ReadOnly;
using MessagePack;

namespace LoggingWayMaster.Web;

// One image of the plate, placed on the game's 2560x1440 plate canvas
public sealed record PlateLayer(string Url, int X, int Y, int Width, int Height);

public sealed record PlatePlayStyle(string Name, string Icon);

public sealed class PlateView
{
    public const int CanvasWidth = 2560;
    public const int CanvasHeight = 1440;
    // What is shown of the canvas: the base and the decorations reaching out of it. Backings fill the whole canvas, they get cropped
    public const int ViewX = 300, ViewY = 100, ViewWidth = 1960, ViewHeight = 1220;
    // Where the game writes on the plate, measured on an in-game screenshot. The head is the top border's band across
    // the whole base (name, title, world), the info rows go down the side the portrait leaves free
    public const int HeadX = 588, HeadY = 304, HeadWidth = 1384, HeadHeight = 104;
    public const int InfoY = 452, InfoWidth = 800, InfoHeight = 680;

    public required IReadOnlyList<PlateLayer> Below { get; init; }
    public required PlateLayer Portrait { get; init; }
    public required IReadOnlyList<PlateLayer> Above { get; init; }
    // Left edge of the info rows
    public required int InfoX { get; init; }
    // Font colors of the base plate and of the top border, which holds the name: dark text on light ones
    public required bool DarkText { get; init; }
    public required bool HeaderDarkText { get; init; }

    public required string Name { get; init; }
    public string? Title { get; init; }
    public required uint JobId { get; init; }
    public required int Level { get; init; }
    public string? GrandCompany { get; init; }
    public string? GrandCompanyRank { get; init; }
    public string? GrandCompanyRankIcon { get; init; }
    public string? FreeCompany { get; init; }
    public required IReadOnlyList<PlatePlayStyle> PlayStyles { get; init; }
    public required uint ActiveHoursWeekdays { get; init; }
    public required uint ActiveHoursWeekends { get; init; }
}

// Rebuilds an adventure plate from the row ids the plugin sent. Layer order and offsets follow how the game
// stacks them, as worked out by ffxiv-collect (lib/tasks/frames.rake), on the canvas the HR textures are drawn for
public sealed class Plates(GameData gameData)
{
    public const int BaseX = 540, BaseY = 300, BaseWidth = 1480, BaseHeight = 840;
    public const int BannerWidth = 512, BannerHeight = 840;
    // Portrait slot on the right of the base, or on the left when inverted
    public const int PortraitRightX = 1444, PortraitLeftX = 604;

    // CharaCardDecoration.Component
    private const byte Backing = 1, Pattern = 2, PortraitFrame = 3, PlateFrame = 4, Accent = 5;

    // Versioned by upload, so browsers can keep it until the next one
    public static string PortraitUrl(long characterId, DateTime uploadedAt) =>
        $"/web/plate/{characterId}.webp?v={uploadedAt.Ticks}";

    // Same privacy as the character page it sits on. Admins see private ones through the page too
    public static async Task<IResult> GetPortrait(long characterId, WebData data, WebSession session, HttpResponse response, CancellationToken ct)
    {
        var character = await data.CharacterAsync(characterId, ct);
        if (character is null || !Privacy.CanSee(character.User?.Settings.ProfileVisibility ?? Visibility.Public, character.UserId, await session.GetUserAsync()))
            return Results.NotFound();
        var portrait = await data.PlatePortraitAsync(characterId, ct);
        if (portrait is null)
            return Results.NotFound();

        // Private, a profile made private later must not linger in shared caches
        response.Headers.CacheControl = "private, max-age=604800";
        return Results.Bytes(portrait, AdventurePlateUpload.PortraitContentType);
    }

    // Null when the payload no longer reads, the plate is then just not shown
    public PlateView? Build(byte[] payload, string portraitUrl)
    {
        AdventurePlateUpload plate;
        try
        {
            plate = MessagePackSerializer.Deserialize<AdventurePlateUpload>(payload, AdventurePlateUpload.SerializerOptions);
        }
        catch (MessagePackSerializationException)
        {
            return null;
        }

        var design = plate.Design;
        var portraitX = design.InvertPortraitPlacement ? PortraitLeftX : PortraitRightX;
        // One per layer, the body comes from users so a repeated layer must not throw
        var decorations = new Dictionary<byte, uint>();
        foreach (var id in design.Decorations)
            if (Row<CharaCardDecoration>(id) is { Image: > 0 } decoration)
                decorations[decoration.Component] = (uint)decoration.Image;

        var below = new List<PlateLayer>();
        AddLayer(below, decorations.GetValueOrDefault(Backing), 0, 0, PlateView.CanvasWidth, PlateView.CanvasHeight);
        AddLayer(below, Row<CharaCardBase>(design.BasePlate)?.Image, BaseX, BaseY, BaseWidth, BaseHeight);
        AddLayer(below, decorations.GetValueOrDefault(Pattern), BaseX, BaseY, BaseWidth, BaseHeight);

        // BannerBg is already part of the portrait image
        var above = new List<PlateLayer>();
        AddLayer(above, Row<BannerFrame>(design.BannerFrame)?.Image, portraitX, BaseY, BannerWidth, BannerHeight);
        AddLayer(above, Row<BannerDecoration>(design.BannerDecoration)?.Image, portraitX, BaseY, BannerWidth, BannerHeight);
        AddLayer(above, decorations.GetValueOrDefault(PortraitFrame), portraitX - 192, 0, 880, 1440);
        AddLayer(above, decorations.GetValueOrDefault(PlateFrame), 320, 172, 1920, 1040);
        AddLayer(above, Row<CharaCardHeader>(design.TopBorder)?.TopImage, 320, 172, 1920, 256);
        AddLayer(above, Row<CharaCardHeader>(design.BottomBorder)?.BottomImage, 320, 956, 1920, 256);
        AddLayer(above, decorations.GetValueOrDefault(Accent), design.InvertPortraitPlacement ? portraitX - 256 : portraitX + 262, 760, 512, 512);

        var baseDark = Row<CharaCardBase>(design.BasePlate)?.FontColor == 2;
        var profile = plate.Profile;
        var female = plate.Character.Sex == 1;
        var title = profile.Title == 0 ? null : Row<Title>(profile.Title);

        return new PlateView
        {
            Below = below,
            Portrait = new PlateLayer(portraitUrl, portraitX, BaseY, BannerWidth, BannerHeight),
            Above = above,
            InfoX = design.InvertPortraitPlacement ? PortraitLeftX + BannerWidth + 40 : BaseX + 60,
            DarkText = baseDark,
            // 0 on the "None" border, the name then sits on the base
            HeaderDarkText = Row<CharaCardHeader>(design.TopBorder)?.FontColor is { } header and not 0 ? header == 2 : baseDark,
            Name = plate.Character.Name,
            // Always under the name on the plate, wherever it goes in the nameplate
            Title = title is null ? null : Text(female ? title.Value.Feminine : title.Value.Masculine),
            JobId = plate.Character.ClassJob,
            Level = plate.Character.Level,
            GrandCompany = profile.GrandCompany == 0 ? null : Text(Row<GrandCompany>(profile.GrandCompany)?.Name),
            GrandCompanyRank = GrandCompanyRank(profile.GrandCompany, profile.GrandCompanyRank, female),
            GrandCompanyRankIcon = GrandCompanyRankIcon(profile.GrandCompany, profile.GrandCompanyRank),
            FreeCompany = NullIfEmpty(profile.FreeCompany),
            PlayStyles = profile.PlayStyles
                .Select(id => Row<CharaCardPlayStyle>(id))
                .Where(r => r is { Icon: > 0 })
                .Select(r => new PlatePlayStyle(Text(r!.Value.Name) ?? "", GameIcons.Url((uint)r.Value.Icon)))
                .ToList(),
            ActiveHoursWeekdays = profile.ActiveHoursWeekdays,
            ActiveHoursWeekends = profile.ActiveHoursWeekends,
        };
    }

    private static void AddLayer(List<PlateLayer> layers, int? image, int x, int y, int width, int height) =>
        AddLayer(layers, image is > 0 ? (uint)image.Value : 0, x, y, width, height);

    private static void AddLayer(List<PlateLayer> layers, uint image, int x, int y, int width, int height)
    {
        if (image != 0)
            layers.Add(new PlateLayer(GameIcons.Url(image), x, y, width, height));
    }

    // The rank insignia, one set per grand company
    private string? GrandCompanyRankIcon(byte company, byte rank)
    {
        if (rank == 0 || Row<Lumina.Excel.Sheets.GrandCompanyRank>(rank) is not { } row)
            return null;
        var icon = company switch { 1 => row.IconMaelstrom, 2 => row.IconSerpents, 3 => row.IconFlames, _ => 0 };
        return icon > 0 ? GameIcons.Url((uint)icon) : null;
    }

    // Each grand company has its own rank names, split by gender
    private string? GrandCompanyRank(byte company, byte rank, bool female)
    {
        if (company == 0 || rank == 0)
            return null;
        var name = (company, female) switch
        {
            (1, false) => Text(Row<GCRankLimsaMaleText>(rank)?.Singular),
            (1, true) => Text(Row<GCRankLimsaFemaleText>(rank)?.Singular),
            (2, false) => Text(Row<GCRankGridaniaMaleText>(rank)?.Singular),
            (2, true) => Text(Row<GCRankGridaniaFemaleText>(rank)?.Singular),
            (3, false) => Text(Row<GCRankUldahMaleText>(rank)?.Singular),
            (3, true) => Text(Row<GCRankUldahFemaleText>(rank)?.Singular),
            _ => null,
        };
        return name is null ? null : System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(name);
    }

    private T? Row<T>(uint id) where T : struct, IExcelRow<T> =>
        gameData.GetExcelSheet<T>()!.TryGetRow(id, out var row) ? row : null;

    private static string? Text(ReadOnlySeString? s) => s is { } value ? NullIfEmpty(value.ExtractText()) : null;

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
