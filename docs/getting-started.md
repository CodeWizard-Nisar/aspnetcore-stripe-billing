# Getting started

## Prerequisites

- **.NET 10 SDK** — `dotnet --version` should print `10.0.x`
- **Docker Desktop** — running, with the whale icon in the tray showing "Engine running"
- Stripe CLI (from Phase 2 only)

## Run it

```bash
docker compose up -d sqlserver
```

Wait for the container to report healthy. SQL Server accepts TCP connections several
seconds before it will accept a **login**, so starting the app immediately fails even
though the container is "up":

```bash
docker compose ps
```

Look for `meterly-sqlserver` with status `Up (healthy)`. Then:

```bash
dotnet run --project src/Meterly.Web
```

On first run the app creates the database, applies the migration and seeds the plan
catalogue, then serves the pricing page. Verify independently of the UI:

```bash
curl -k https://localhost:7265/health
```

`Healthy` means the app reached the database.

---

# Troubleshooting: cannot connect to SQL Server

Work down this list. Each step tells you what the result means, so you are not guessing.

## 1. Is the container actually running?

```bash
docker compose ps
```

| What you see | What it means |
|---|---|
| No `meterly-sqlserver` row | Never started it — run `docker compose up -d sqlserver` |
| `Exited (1)` | It started and died — go to step 2 |
| `Up (health: starting)` | Still booting; wait 30s and re-check |
| `Up (unhealthy)` | Running but rejecting logins — go to step 2 |
| `Up (healthy)` | The database is fine; the problem is the connection string — go to step 4 |

## 2. Why did it die?

```bash
docker compose logs sqlserver
```

The two common messages:

**`ERROR: Unable to set system administrator password: Password validation failed.`**
The SA password does not meet complexity rules: at least 8 characters, from three of
upper case, lower case, digits, symbols. If you overrode `MSSQL_SA_PASSWORD` in `.env`,
that is the cause. The committed default satisfies the rules.

**`sqlservr: This program requires a machine with at least 2000 megabytes of memory.`**
Docker Desktop is capped below 2 GB. Raise it in **Settings → Resources → Memory** to
4 GB and restart Docker Desktop.

If the password was wrong on first boot, fixing it in `.env` alone is not enough — the
password is only applied when the data volume is initialised. Destroy the volume and start
clean:

```bash
docker compose down -v && docker compose up -d sqlserver
```

> `-v` deletes the database. Harmless here: migrations and seeding recreate everything.

## 3. Is something else already on port 1433?

This is the most common cause on a **work machine**, because SQL Server Express, LocalDB
or a company tool may already be listening. The container then either fails to bind the
port, or your app silently connects to the *wrong* SQL Server — which rejects the `sa`
login because it is not our container.

Windows (PowerShell):

```powershell
Get-NetTCPConnection -LocalPort 1433 -State Listen | Select-Object OwningProcess
```

```powershell
Get-Process -Id (Get-NetTCPConnection -LocalPort 1433 -State Listen).OwningProcess
```

macOS or Linux:

```bash
lsof -nP -iTCP:1433 -sTCP:LISTEN
```

If anything other than Docker owns it, move our container to a free port. In `.env`:

```bash
MSSQL_PORT=14330
```

Then change the port in `src/Meterly.Web/appsettings.Development.json` **and**
`src/Meterly.Jobs/appsettings.Development.json` to `Server=localhost,14330`, and recreate:

```bash
docker compose up -d --force-recreate sqlserver
```

## 4. Can anything connect at all?

Test from inside the container, which takes your host, your firewall and the app entirely
out of the picture:

```bash
docker compose exec sqlserver /opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -P 'Meterly_Dev_Pa55word!' -C -Q "SELECT @@VERSION"
```

(On older images the path is `/opt/mssql-tools/bin/sqlcmd`, without the `-C`.)

| Result | Meaning |
|---|---|
| Prints a version banner | SQL Server is healthy. The problem is between your host and the container — go to step 5. |
| `Login failed for user 'sa'` | Password mismatch, usually a stale volume. See the `down -v` fix in step 2. |
| `command not found` | Just the tools path differing; the server may still be fine. Try step 5 directly. |

## 5. Host-to-container connectivity

```bash
docker compose exec sqlserver bash -c "echo ok"
```

If that works but your app still cannot connect, the remaining candidates are:

- **Corporate antivirus or endpoint protection** intercepting loopback traffic. Common on
  managed office machines, and the usual giveaway is that `docker compose exec` works
  while a host connection times out. Ask IT, or develop inside the container
  (`docker compose up`, which puts the app on the same network and uses
  `Server=sqlserver,1433`).
- **A VPN** rewriting routes to `localhost`. Try with it disconnected.
- **Docker Desktop's WSL2 backend** in a bad state. `wsl --shutdown`, then restart Docker
  Desktop.

## 6. Connection string specifics

Two mistakes produce misleading errors.

**Wrong host.** `localhost` is correct when the app runs on your machine from an IDE.
`sqlserver` is correct when the app runs *inside* compose. Using `localhost` from inside a
container means "this container", and nothing is listening there.

**Missing `TrustServerCertificate`.** The modern SQL client encrypts by default, and the
container's certificate is self-signed. Without it you get:

```
A connection was successfully established with the server, but then an error occurred
during the login process. (certificate chain was issued by an authority that is not trusted)
```

Note "a connection was successfully established" — this one is **not** a connectivity
problem, and chasing it as one wastes an afternoon. The committed connection strings
already include `TrustServerCertificate=True;Encrypt=True`.

## Still stuck?

Collect this and it is almost always diagnosable at a glance:

```bash
docker compose ps && docker compose logs --tail=50 sqlserver && dotnet --version
```
