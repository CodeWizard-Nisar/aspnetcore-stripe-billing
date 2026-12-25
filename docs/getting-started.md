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
catalogue, then serves the pricing page on **https://localhost:7021**
(or http://localhost:5080).

Watch the console for `Applying migration '…_InitialSchema'` — that line is the proof the
database connection worked. It appears once; on later runs the migration is already
applied and the app starts silently.

First time only, so your browser trusts the development certificate:

```bash
dotnet dev-certs https --trust
```

Verify independently of the UI:

```bash
curl -k https://localhost:7021/health
```

`Healthy` means the app reached the database.

---

# Troubleshooting: cannot connect to SQL Server

Work down this list. Each step tells you what the result means, so you are not guessing.

## 0a. Is Docker installed at all?

The first thing to rule out, because its error looks similar to the next one and the fix is
completely different. On Windows:

```
docker : The term 'docker' is not recognized as the name of a cmdlet, function, script
file, or operable program.
```

or on macOS or Linux, `command not found: docker`. That is the **shell** saying it cannot
find the program — nothing has tried to reach a daemon yet. Docker Desktop is not installed,
or it is installed and its directory is not on this shell's `PATH`.

The distinction to keep hold of: a message naming a *pipe*, a *socket* or *the daemon* means
the CLI exists and the engine is not running, which is step 0 below. A message that the
command itself was not found means the CLI is not there.

Install Docker Desktop from
[docker.com/products/docker-desktop](https://www.docker.com/products/docker-desktop/), then
**open a new terminal**. A running shell keeps the `PATH` it started with, so `docker` stays
unrecognised in the window you installed from however long you wait — which reads as a
failed installation and is not one.

```bash
docker --version
```

If that prints a version in a fresh terminal and the command still fails elsewhere, it is a
`PATH` problem in that other shell, not an installation problem.

> On Windows this needs WSL2 and hardware virtualization, and both can be blocked on a
> managed machine. If the installer will not proceed, do not fight it — the no-Docker option
> below needs none of it.

## 0. Is the Docker daemon running at all?

Next, if the command exists. If you see this on Windows:

```
failed to connect to the docker API at npipe:////./pipe/dockerDesktopLinuxEngine;
check if the path is correct and the daemon is running
```

or this on macOS or Linux:

```
Cannot connect to the Docker daemon at unix:///var/run/docker.sock. Is the docker daemon running?
```

then **Docker Desktop is installed but not started**. The `docker` CLI is just a client; it
talks to the engine over that pipe/socket, and the pipe only exists while the engine runs.
Nothing about SQL Server is involved yet.

Launch Docker Desktop and wait for the tray icon to read *Engine running*. Confirm with:

```bash
docker version
```

A **Server** section in the output means the daemon is up. Only a Client section means it
is not.

### If Docker Desktop will not start

Three causes dominate on a managed or corporate machine:

- **WSL is too old**, which Docker Desktop reports in those words. Different state from
  "missing" and a different command: `wsl --update`, then `wsl --shutdown`, then start
  Docker Desktop again. Usually needs an elevated PowerShell. `wsl --version` afterwards
  shows what you ended up with.

  But check *which* of the two you actually have first, because Docker says "too old" for
  both and the commands do not overlap. Run `wsl --help`. If the only arguments it lists are
  `--install`, `--list`, `--status` and `--help`, then **WSL is not installed at all** and
  what you are talking to is a stub: `--update`, `--shutdown` and `--version` do not exist
  yet, and running them just prints that same help text, which reads like a syntax error on
  your part. The fix is `wsl --install --no-distribution` and a restart — no distribution,
  because Docker Desktop brings its own and a Ubuntu you never use is just a download and a
  UNIX account to invent. Add `--web-download` if the Microsoft Store is blocked, which on a
  managed machine it often is.
- **WSL2 is not enabled.** Run `wsl --status` in an elevated PowerShell. If WSL is missing,
  `wsl --install` needs administrator rights, which you may not have.
- **Hardware virtualization is off in the BIOS.** Intel VT-x or AMD-V. Task Manager's
  Performance tab shows "Virtualization: Disabled" when this is the cause, and no amount of
  reinstalling fixes it.
- **Your account is not in the `docker-users` group.** Docker Desktop installs but refuses
  to start. Adding yourself needs an administrator.
- **Licensing.** Docker Desktop requires a paid subscription for companies above a size
  threshold. Some IT departments block it for that reason alone.

If any of those apply, do not fight it — use the no-Docker option below. Nothing in this
project needs containers; they are a convenience for getting a database.

## No-Docker alternative: SQL Server LocalDB

LocalDB is a lightweight SQL Server that ships with Visual Studio and the Data Storage
workload. It needs **no administrator rights and no Docker**, which makes it the practical
choice on a locked-down work machine. Windows only.

Check whether you already have it:

```bash
sqllocaldb info
```

If that prints `MSSQLLocalDB`, you are done — start it:

```bash
sqllocaldb start MSSQLLocalDB
```

Then point the app at it with **user-secrets**, which is one command rather than two file
edits:

```bash
dotnet user-secrets set "ConnectionStrings:Meterly" "Server=(localdb)\MSSQLLocalDB;Database=Meterly;Trusted_Connection=True;MultipleActiveResultSets=False;TrustServerCertificate=True" --project src/Meterly.Web
```

`Trusted_Connection=True` uses your Windows account, so there is no password anywhere. Note
there is only ONE backslash here — this is a shell argument, not JSON.

WHY USER-SECRETS RATHER THAN EDITING `appsettings.Development.json`, which earlier versions
of this page suggested: that file is **committed**, so editing it leaves a permanent local
modification that shows up in every `git status`, gets caught in an unrelated commit, and
then breaks the clone for everybody without LocalDB. User-secrets lives outside the
repository entirely, and it is read AFTER `appsettings.Development.json`, so it wins.

It also covers both processes at once. `Meterly.Web` and `Meterly.Jobs` share one
user-secrets store deliberately — they read the same database and the same Stripe
configuration, so a key set once serves both.

Everything in this project works on LocalDB: the migration's filtered indexes, `rowversion`
columns and all the rest are full SQL Server engine features, not Enterprise ones. The only
practical difference is that LocalDB is single-user and stops when idle, which is fine for
development and irrelevant to any of the billing logic.

> LocalDB is Windows-only. On macOS or Linux without Docker there is no equivalent — use
> Docker, or a SQL Server instance somewhere you can reach.

## 1. Is the container actually running?

```bash
docker compose ps
```

| What you see | What it means |
|---|---|
| No `meterly-sqlserver` row | Never started it — run `docker compose up -d sqlserver` |
| `Exited (1)` | It started and died — go to step 2 |
| `Up (health: starting)` | Still booting; wait 30s and re-check |
| `Up (unhealthy)` | Either it is rejecting logins, **or** the healthcheck itself is broken while the server is fine — see the note below |
| `Up (healthy)` | The database is fine; the problem is the connection string — go to step 4 |

> **`unhealthy` does not necessarily mean the database is down.** The healthcheck shells
> out to `sqlcmd` inside the container, and if that binary is not where the check expects,
> the check fails for ever against a perfectly healthy server. Step 4 settles it by running
> a real query. And if you are starting the app yourself with `dotnet run`, the healthcheck
> is irrelevant to you entirely — only `docker compose up` uses it, to decide when the
> `web` and `jobs` services may start.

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
