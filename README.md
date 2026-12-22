REST backend for the [LoggingWay plugin](https://github.com/LoggingWay/LoggingWayPlugin), and the LoggingWay website. API routes live under `/api/v1/`, the website is served from the same process.

## Setup
```
git clone --recurse-submodules https://github.com/LoggingWay/LoggingWayMaster.git
cd LoggingWayMaster
dotnet restore
```

Place an `appsettings.json` in the project root:
```
{
  "Database": {
    "Provider": "Sqlite" // or "Postgres"
  },
  "ConnectionStrings": {
    "Loggingway": "Data Source=loggingway.db"
    // Postgres: "Host=localhost;Database=loggingway;Username=postgres;Password=yourpassword"
  },
  "XivAuth": {
    "ClientId": "your client id",
    "ClientSecret": "your client secret",
    // Our own callback, it must be registered as a redirect URI on the XivAuth application
    "RedirectUri": "https://your.host/api/v1/auth/xivauth/callback"
  },
  "Logging": {
    "LogLevel": {
      "Default": "Information",
      "Microsoft.AspNetCore": "Warning"
    }
  },
  "AllowedHosts": "*"
}
```
The plugin talks plain HTTP/1.1 REST, so Kestrel must not be restricted to `Http2`.

## Database
EF Core with one migration set per provider: `Migrations/Sqlite` and `Migrations/Postgres`. Pending migrations are applied on startup.
Switching provider only means changing `Database:Provider` and the connection string (data is not carried over).

After changing anything in `Data/`, add a migration for **both** providers:
```
dotnet ef migrations add <Name> --context SqliteDbContext --output-dir Migrations/Sqlite
dotnet ef migrations add <Name> --context PostgresDbContext --output-dir Migrations/Postgres
```

## Login flow
The plugin never talks to XivAuth directly. It opens `auth/xivauth/authorize` with a loopback redirect and a PKCE challenge, we bounce through XivAuth
(which calls back `auth/xivauth/callback`), then hand the plugin a one-time code that it redeems on `auth/token` for an access/refresh token pair.
`me/characters/enroll` redeems the same kind of code to resync characters from XivAuth.

## Website
Static server rendered Blazor components in `Web/`, styles in `wwwroot/app.css`. Pages: home, leaderboards, character profiles and
encounter reports (overview, abilities, timeline, PScore). Reports are derived from the stored MessagePack payload by `Web/Reports/EncounterAnalysis.cs`
and cached in memory; encounters uploaded before the MessagePack format only show their totals.

Game names, icons and the loading screen backgrounds are read from the game files through Lumina, so `Lumina:GameDataPath` must point at a game install's `sqpack` folder.

Visitors sign in with XivAuth through `GET /web/login`, which reuses the plugin's `auth/xivauth/callback` (no extra redirect URI to register) and ends with a cookie.
The cookie is protected with ASP.NET Core data protection. The key ring is kept in `keys/` under the content root, or in `DataProtection:KeysPath`
when set: it must survive restarts and deploys (a container needs a volume there, several instances must share it) or everyone is signed out.

Leaderboards, profiles and encounter reports are public unless their owner makes them private on `/settings`. Private rankings still rank,
but show as Anonymous to everyone but the owner, encounter reports included (admins still see the name there). A character's wipes are only listed to its owner.

## Admin panel
`/admin` (dashboard, users, encounters, maintenance, audit log) is only reachable by users with `is_admin`, everyone else gets a 404.
The app never grants the first admin, promote yourself once you have signed in on the website:
```sql
UPDATE users SET is_admin = true WHERE id = '<your user id>';  -- SQLite: is_admin = 1
```
Further admins can then be appointed from the panel. Admins can ban/unban (bans revoke plugin sessions and drop the user's parses from
the rankings), delete users or single encounters, unlink characters, download raw payloads, and reprocess encounters through the current
stats/PScore code (one at a time, or all of them in the background after a formula change). Every action is recorded in `admin_log`.
