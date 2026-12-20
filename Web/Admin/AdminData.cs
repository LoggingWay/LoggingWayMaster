using LoggingWay.Contracts;
using LoggingWayMaster.Data;
using LoggingWayMaster.Encounters;
using Microsoft.EntityFrameworkCore;

namespace LoggingWayMaster.Web.Admin;

public sealed record AdminTotals(
    int Users, int BannedUsers, int Admins, int Characters, int UnlinkedCharacters,
    int Encounters, int Clears, int Wipes, int RankedParses, int Uploads24h, int ActiveSessions, long PayloadBytes);
public sealed record AdminDayCount(DateOnly Day, int Clears, int Wipes);
public sealed record AdminDutyCount(uint CfcId, int Encounters, int Clears, DateTime Last);
public sealed record AdminDashboard(AdminTotals Totals, IReadOnlyList<AdminDayCount> Days, IReadOnlyList<AdminDutyCount> Duties,
    IReadOnlyList<AdminUserRow> TopUploaders, IReadOnlyList<AdminLogRow> Log);

// Users have no name of their own, they go by their characters
public sealed record AdminUserRow(Guid Id, DateTime CreatedAt, bool Banned, bool IsAdmin, IReadOnlyList<CharacterRef> Characters, int Encounters, DateTime? LastUpload)
{
    public string Label => Characters.Count > 0 ? Characters[0].Name : Id.ToString()[..8];
}
public sealed record AdminSessionRow(long Id, DateTime CreatedAt, DateTime AccessExpiresAt, DateTime RefreshExpiresAt);
public sealed record AdminEncounterRow(long Id, DateTime UploadedAt, uint CfcId, EncounterOutcome Outcome, Guid UploadedBy, string UploaderLabel, bool UploaderBanned,
    CharacterRef? Character, uint JobId, double Duration, double? PScore, long PayloadBytes, bool Deduplicated);
public sealed record AdminLogRow(long Id, DateTime At, Guid AdminId, string AdminLabel, string Action, string? Target, string? Details);
public sealed record AdminUserDetail(AdminUserRow User, IReadOnlyList<AdminSessionRow> Sessions, IReadOnlyList<AdminEncounterRow> Encounters, IReadOnlyList<AdminLogRow> Log);
public sealed record AdminPage<T>(IReadOnlyList<T> Rows, int Total, int Page, int PageSize)
{
    public int Pages => Math.Max(1, (Total + PageSize - 1) / PageSize);
}

public sealed record EncounterFilter(int? CfcId, EncounterOutcome? Outcome, Guid? UserId, long? CharacterId);

// The queries behind the admin pages. Unlike WebData nothing here is cached, admins want to see their changes right away
public sealed class AdminData(LoggingwayDbContext db)
{
    public const int PageSize = 50;

    public async Task<AdminDashboard> DashboardAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var dayAgo = now.AddDays(-1);
        var totals = new AdminTotals(
            await db.Users.CountAsync(ct),
            await db.Users.CountAsync(u => u.Banned, ct),
            await db.Users.CountAsync(u => u.IsAdmin, ct),
            await db.Characters.CountAsync(ct),
            await db.Characters.CountAsync(c => c.UserId == null, ct),
            await db.Encounters.CountAsync(ct),
            await db.Encounters.CountAsync(e => e.Outcome == EncounterOutcome.Clear, ct),
            await db.Encounters.CountAsync(e => e.Outcome == EncounterOutcome.Wipe, ct),
            await Rankings.RankableStats(db).CountAsync(ct),
            await db.Encounters.CountAsync(e => e.UploadedAt >= dayAgo, ct),
            await db.Sessions.CountAsync(s => s.RefreshExpiresAt > now, ct),
            await db.Encounters.SumAsync(e => (long)e.Payload.Length, ct));

        // Grouped in memory, date truncation does not translate the same on SQLite and Postgres
        var since = DateOnly.FromDateTime(now).AddDays(-13);
        var sinceUtc = since.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var recent = await db.Encounters.Where(e => e.UploadedAt >= sinceUtc).Select(e => new { e.UploadedAt, e.Outcome }).ToListAsync(ct);
        var days = Enumerable.Range(0, 14).Select(i => since.AddDays(i)).Select(day =>
        {
            var on = recent.Where(e => DateOnly.FromDateTime(e.UploadedAt) == day).ToList();
            return new AdminDayCount(day, on.Count(e => e.Outcome == EncounterOutcome.Clear), on.Count(e => e.Outcome != EncounterOutcome.Clear));
        }).ToList();

        var duties = await db.Encounters
            .GroupBy(e => e.CfcId)
            .Select(g => new { CfcId = g.Key, Count = g.Count(), Clears = g.Count(e => e.Outcome == EncounterOutcome.Clear), Last = g.Max(e => e.UploadedAt) })
            .OrderByDescending(d => d.Count).Take(10)
            .ToListAsync(ct);

        var uploaderIds = await db.Encounters
            .GroupBy(e => e.UploadedBy)
            .Select(g => new { Id = g.Key, Count = g.Count() })
            .OrderByDescending(u => u.Count).Take(8)
            .Select(u => u.Id)
            .ToListAsync(ct);
        var uploaders = await UserRowsAsync(db.Users.Where(u => uploaderIds.Contains(u.Id)), ct);

        return new AdminDashboard(totals, days,
            duties.Select(d => new AdminDutyCount((uint)d.CfcId, d.Count, d.Clears, d.Last)).ToList(),
            uploaders.OrderByDescending(u => u.Encounters).ToList(),
            (await LogAsync(null, 1, 10, ct)).Rows);
    }

    // q matches a user id or any of their character names
    public async Task<AdminPage<AdminUserRow>> UsersAsync(string? q, string? filter, int page, CancellationToken ct)
    {
        var users = db.Users.AsQueryable();
        if (!string.IsNullOrWhiteSpace(q))
        {
            var term = q.Trim();
            if (Guid.TryParse(term, out var id))
            {
                users = users.Where(u => u.Id == id);
            }
            else
            {
                var lower = term.ToLowerInvariant();
                users = users.Where(u => u.Characters.Any(c => c.Name.ToLower().Contains(lower) || c.LodestoneId == term));
            }
        }
        users = filter switch
        {
            "banned" => users.Where(u => u.Banned),
            "admins" => users.Where(u => u.IsAdmin),
            "uploaders" => users.Where(u => db.Encounters.Any(e => e.UploadedBy == u.Id)),
            _ => users,
        };

        var total = await users.CountAsync(ct);
        page = Math.Clamp(page, 1, Math.Max(1, (total + PageSize - 1) / PageSize));
        var rows = await UserRowsAsync(users.OrderByDescending(u => u.CreatedAt).Skip((page - 1) * PageSize).Take(PageSize), ct);
        return new AdminPage<AdminUserRow>(rows.OrderByDescending(u => u.CreatedAt).ToList(), total, page, PageSize);
    }

    public async Task<AdminUserDetail?> UserAsync(Guid id, CancellationToken ct)
    {
        var row = (await UserRowsAsync(db.Users.Where(u => u.Id == id), ct)).FirstOrDefault();
        if (row is null)
            return null;
        var sessions = await db.Sessions.Where(s => s.UserId == id).OrderByDescending(s => s.CreatedAt)
            .Select(s => new AdminSessionRow(s.Id, s.CreatedAt, s.AccessExpiresAt, s.RefreshExpiresAt))
            .ToListAsync(ct);
        var encounters = await EncountersAsync(new EncounterFilter(null, null, id, null), 1, ct);
        var target = id.ToString();
        var log = await LogAsync(target, 1, 20, ct);
        return new AdminUserDetail(row, sessions, encounters.Rows, log.Rows);
    }

    public async Task<AdminPage<AdminEncounterRow>> EncountersAsync(EncounterFilter filter, int page, CancellationToken ct)
    {
        var encounters = db.Encounters.AsQueryable();
        if (filter.CfcId is { } cfc)
            encounters = encounters.Where(e => e.CfcId == cfc);
        if (filter.Outcome is { } outcome)
            encounters = encounters.Where(e => e.Outcome == outcome);
        if (filter.UserId is { } user)
            encounters = encounters.Where(e => e.UploadedBy == user);
        if (filter.CharacterId is { } character)
            encounters = encounters.Where(e => e.PlayerStats.Any(s => s.CharacterId == character));

        var total = await encounters.CountAsync(ct);
        page = Math.Clamp(page, 1, Math.Max(1, (total + PageSize - 1) / PageSize));
        // The first stat is the uploader's, the only player the plugin sends
        var rows = await encounters
            .OrderByDescending(e => e.UploadedAt).ThenByDescending(e => e.Id)
            .Skip((page - 1) * PageSize).Take(PageSize)
            .Select(e => new
            {
                e.Id, e.UploadedAt, e.CfcId, e.Outcome, e.UploadedBy, UploaderBanned = e.Uploader.Banned,
                PayloadBytes = (long)e.Payload.Length, Deduplicated = e.PayloadHash != null,
                Stat = e.PlayerStats.OrderBy(s => s.Id).Select(s => new { s.Character, s.PlayerName, s.JobId, s.DurationSeconds, s.PScore }).FirstOrDefault(),
            })
            .ToListAsync(ct);

        var labels = await UserLabelsAsync(rows.Select(r => r.UploadedBy), ct);
        return new AdminPage<AdminEncounterRow>(rows.Select(r => new AdminEncounterRow(
            r.Id, r.UploadedAt, (uint)r.CfcId, r.Outcome, r.UploadedBy, labels.GetValueOrDefault(r.UploadedBy, r.UploadedBy.ToString()[..8]), r.UploaderBanned,
            r.Stat?.Character is { } c ? CharacterRef.From(c) : r.Stat is { } s ? new CharacterRef(null, s.PlayerName, "", "", null, null) : null,
            (uint)(r.Stat?.JobId ?? 0), r.Stat?.DurationSeconds ?? 0, r.Stat?.PScore, r.PayloadBytes, r.Deduplicated)).ToList(), total, page, PageSize);
    }

    public async Task<AdminPage<AdminLogRow>> LogAsync(string? target, int page, int pageSize, CancellationToken ct)
    {
        var log = db.AdminLog.AsQueryable();
        if (target is not null)
            log = log.Where(l => l.Target == target);
        var total = await log.CountAsync(ct);
        var rows = await log.OrderByDescending(l => l.At).ThenByDescending(l => l.Id).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        var labels = await UserLabelsAsync(rows.Select(r => r.AdminId), ct);
        return new AdminPage<AdminLogRow>(rows.Select(l => new AdminLogRow(l.Id, l.At, l.AdminId,
            labels.GetValueOrDefault(l.AdminId, l.AdminId.ToString()[..8]), l.Action, l.Target, l.Details)).ToList(), total, page, pageSize);
    }

    private async Task<List<AdminUserRow>> UserRowsAsync(IQueryable<User> users, CancellationToken ct)
    {
        var list = await users.AsNoTracking().Include(u => u.Characters).ToListAsync(ct);
        var ids = list.Select(u => u.Id).ToList();
        var uploads = await db.Encounters.Where(e => ids.Contains(e.UploadedBy))
            .GroupBy(e => e.UploadedBy)
            .Select(g => new { Id = g.Key, Count = g.Count(), Last = g.Max(e => e.UploadedAt) })
            .ToDictionaryAsync(g => g.Id, ct);
        return list.Select(u => new AdminUserRow(u.Id, u.CreatedAt, u.Banned, u.IsAdmin,
            u.Characters.OrderBy(c => c.Name).Select(CharacterRef.From).ToList(),
            uploads.GetValueOrDefault(u.Id)?.Count ?? 0, uploads.GetValueOrDefault(u.Id)?.Last)).ToList();
    }

    private async Task<Dictionary<Guid, string>> UserLabelsAsync(IEnumerable<Guid> userIds, CancellationToken ct)
    {
        var ids = userIds.Distinct().ToList();
        var names = await db.Characters.Where(c => c.UserId != null && ids.Contains(c.UserId.Value))
            .Select(c => new { UserId = c.UserId!.Value, c.Name })
            .ToListAsync(ct);
        return names.GroupBy(n => n.UserId).ToDictionary(g => g.Key, g => g.Min(n => n.Name)!);
    }
}
