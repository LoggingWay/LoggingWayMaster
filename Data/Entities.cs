using LoggingWay.Contracts;

namespace LoggingWayMaster.Data;

public class User
{
    public Guid Id { get; set; } // XivAuth user id
    public bool Banned { get; set; }
    // Opens the admin panel. Never granted by the app, promote with SQL: UPDATE users SET is_admin = true WHERE id = '...'
    public bool IsAdmin { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public UserSettings Settings { get; set; } = new();

    public List<Character> Characters { get; set; } = [];
}

public enum Visibility
{
    Public = 0,
    // Only the user themselves (and admins, on the pages they can open)
    Private = 1,
}

// What a user picked on /settings. Stored in the users table (settings_* columns), so a new setting is a new
// property here plus a migration, and every column needs a default that matches what users had before it existed
public class UserSettings
{
    // Their character pages
    public Visibility ProfileVisibility { get; set; }
    // The reports of the encounters they uploaded
    public Visibility ParsesVisibility { get; set; }
    // Private parses still rank, so nobody else's percentile moves, but show as Anonymous to everyone else
    public Visibility RankingsVisibility { get; set; }
}

public class Character
{
    public long Id { get; set; }
    public string XivAuthKey { get; set; } = null!;
    // Null once the owner no longer has the character on XivAuth, the row stays so past stats keep their link
    public Guid? UserId { get; set; }
    public string Name { get; set; } = null!;
    public string HomeWorld { get; set; } = null!;
    public string DataCenter { get; set; } = null!;
    public string LodestoneId { get; set; } = null!;
    public string? AvatarUrl { get; set; }
    public string? PortraitUrl { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public User? User { get; set; }
}

public class Session
{
    public long Id { get; set; }
    public Guid UserId { get; set; }
    // Only SHA-256 hashes are stored, the raw tokens are only ever known by the client
    public string AccessTokenHash { get; set; } = null!;
    public DateTime AccessExpiresAt { get; set; }
    public string RefreshTokenHash { get; set; } = null!;
    public DateTime RefreshExpiresAt { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public User User { get; set; } = null!;
}

public class Encounter
{
    public long Id { get; set; }
    public Guid UploadedBy { get; set; }
    public int CfcId { get; set; }
    public DateTime UploadedAt { get; set; } = DateTime.UtcNow;
    // Wipes are kept for their timeline but never ranked
    public EncounterOutcome Outcome { get; set; }
    // EncounterUpload (MessagePack) as sent by the plugin, kept so encounters can be reprocessed later.
    // Rows from before the MessagePack upload hold a protobuf NewEncounterRequest instead
    public byte[] Payload { get; set; } = null!;
    // SHA-256 of Payload, a user uploading the same bytes twice gets the first encounter back.
    // Null on rows from before deduplication
    public byte[]? PayloadHash { get; set; }

    public User Uploader { get; set; } = null!;
    public List<EncounterPlayerStat> PlayerStats { get; set; } = [];
}

public class EncounterPlayerStat
{
    public long Id { get; set; }
    public long EncounterId { get; set; }
    public long? CharacterId { get; set; }
    public string PlayerName { get; set; } = null!;
    public int JobId { get; set; }
    public long TotalDamage { get; set; }
    public long TotalHealing { get; set; }
    public long TotalHits { get; set; }
    public long TotalCrits { get; set; }
    public long TotalDirectHits { get; set; }
    public double DurationSeconds { get; set; }
    // Null when the player could not be baselined (see Encounters/PScore), such parses are not ranked
    public double? PScore { get; set; }

    public Encounter Encounter { get; set; } = null!;
    public Character? Character { get; set; }
}

// A character's adventure plate as last uploaded from the plugin (PUT me/plate), one per character
public class AdventurePlate
{
    public long Id { get; set; }
    public long CharacterId { get; set; }
    // Who uploaded it, the plate goes with their account
    public Guid UserId { get; set; }
    // AdventurePlateUpload (MessagePack) as sent by the plugin, the plate is rebuilt from its sheet row ids
    public byte[] Payload { get; set; } = null!;
    // WebP, animated when the portrait has weapon VFX
    public byte[] Portrait { get; set; } = null!;
    // When the plugin read the plate in game
    public DateTime CapturedAt { get; set; }
    public DateTime UploadedAt { get; set; } = DateTime.UtcNow;

    public Character Character { get; set; } = null!;
    public User User { get; set; } = null!;
}

// What admins did, kept after the admin or the target is deleted so no foreign keys
public class AdminLogEntry
{
    public long Id { get; set; }
    public Guid AdminId { get; set; }
    public string Action { get; set; } = null!;
    public string? Target { get; set; }
    public string? Details { get; set; }
    public DateTime At { get; set; } = DateTime.UtcNow;
}
