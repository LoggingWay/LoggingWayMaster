REST backend for the [LoggingWay plugin](https://github.com/LoggingWay/LoggingWayPlugin). All routes live under `/api/v1/`.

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
