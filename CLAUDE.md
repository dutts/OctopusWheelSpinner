# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What this is

A single-project .NET 10 ASP.NET Core service (`OctopusWheelSpinner/`) that, on a Quartz cron schedule, authenticates to
Octopus Energy's GraphQL API and spins the Octoplus Wheel of Fortune for each fuel, recording every attempt in SQLite and
exposing `/health` and `/spins` over HTTP. `README.md` is the user-facing reference for configuration, endpoints and
deployment.

## Commands

```sh
dotnet build                                        # build (solution: OctopusWheelSpinner.slnx)
dotnet run --project OctopusWheelSpinner            # needs OCTOPUS_API_KEY and OCTOPUS_ACCOUNT_NUMBER set
SPIN_CRON="0 * * * * ?" dotnet run --project OctopusWheelSpinner   # fire every minute for manual testing
docker compose up -d --build                        # build from source; reads OctopusWheelSpinner/.env (git-ignored)
docker build -f OctopusWheelSpinner/Dockerfile -t octopus-wheel-spinner .   # build context must be the repo root
dotnet test                                         # integration tests; needs Docker running
```

There is no linter configured.

`OctopusWheelSpinner.Tests` (xUnit v3, at the repo root beside the app project) is black-box: it does not reference the
app. A shared assembly fixture builds the app image once with Testcontainers' `ImageFromDockerfileBuilder` and creates a
Docker network. Each test gets a fresh WireMock.Net container (network alias `octopus`) standing in for both Octopus GraphQL
endpoints and ntfy, plus a fresh app container pointed at it through `OCTOPUS_API_URL`, `OCTOPUS_BACKEND_URL` and
`NTFY_URL`. Tests stub GraphQL operations by path and operation name, use WireMock scenarios to model state (e.g. a card
becoming scratched), then assert on the app's HTTP endpoints and on WireMock's request log. Cron schedules are set to
every second, or to a never-firing date, so nothing waits on real time. App logs go to the test output on failure.

## Architecture

- **`Program.cs`** reads and validates all configuration from environment variables up front (missing required vars,
  invalid `SPIN_CRON`, or only one of `NTFY_URL`/`NTFY_TOPIC` set all fail at startup), configures Serilog, then wires a
  `WebApplication`: typed `HttpClient`s for `OctopusClient` and `Notifier`, singleton `SpinStore` and `OctopusHealth`, the
  Quartz job/trigger, and the endpoints from `Api.cs`. Options are plain records (`OctopusOptions`, `NtfyOptions`)
  registered as singletons — there is no `IOptions`/appsettings configuration. Kestrel's port comes from `HEALTH_PORT`,
  set as the `http_ports` host setting so it replaces the aspnet image's `ASPNETCORE_HTTP_PORTS` without a warning.
- **`SpinJob`** (`[DisallowConcurrentExecution]`) loops over `FuelType` values, asks for spins allowed, spins that many
  times, and records each result. A failed spin stops that fuel for the run. It sends one ntfy summary at the end (none
  if nothing was spun), or an error notification and rethrow on an unexpected exception. The trigger uses
  `FireAndProceed` misfire handling so a missed schedule runs once on startup.
- **`ScratchJob`** (`[DisallowConcurrentExecution]`, own `SCRATCH_CRON` trigger, default Monday 09:00, also
  `FireAndProceed`) fetches the active scratch card session, does nothing if there is none or it is already scratched,
  otherwise scratches, records the attempt and sends one ntfy notification. It never claims offer prizes
  (`claimOctoplusReward` is deliberately not called); the notification points the user at the Octopus app.
- **`SavingSessionJob`** (`[DisallowConcurrentExecution]`, own `SAVING_SESSION_CRON` trigger, default every 30 minutes, also
  `FireAndProceed`) makes one `savingSessions` query, signs the account up to the campaign if it is eligible and not
  yet joined (`joinSavingSessionsCampaign`, first eligible MPAN), then joins each upcoming `TURN_DOWN`/`TURN_UP` event
  (`joinSavingSessionsEvent`) that is not a dev event, not already joined and has no recorded attempt. Failed joins are
  never retried (one attempt per event), and weekend happy hours are never joined because they spend tokens. It sends
  one ntfy summary per run (plus one for the campaign sign-up). A failed sign-up is retried every run but each distinct
  error is notified only once (a static field, since Quartz creates the job per run).
- **`OctopusClient`** talks to two GraphQL endpoints: `api.oegb-kraken.energy` to exchange the API key for a Kraken token
  (cached until ~5 min before expiry, in static fields shared by every instance, because the typed client is created per job run and per HTTP request), and `api.backend.octopus.energy` for the wheel-of-fortune query/mutation. Both URLs
  come from `OctopusOptions` and can be overridden with `OCTOPUS_API_URL`/`OCTOPUS_BACKEND_URL` (used by the tests to
  point at a mock; `OctopusHealth` probes the configured URLs too). Queries
  are built by string interpolation (raw `$$"""` literals). GraphQL `errors` become `OctopusApiException`; `SpinAsync`
  converts that into a failed `SpinResult` rather than throwing. Octopus returns 403 without a `User-Agent`, which is set
  on the typed client in `Program.cs`. `GetActiveScratchcardAsync` (`octoplusActiveScratchcardData`) and `ScratchAsync` (`scratchOctoplusScratchcard`)
  share a prize-field fragment; `ScratchAsync` also returns a failed `ScratchResult` rather than throwing. `GetSavingSessionsAsync`, `JoinSavingSessionsCampaignAsync` and `JoinSavingSessionsEventAsync` likewise return failed `SavingSessionJoinResult`s rather than throwing.
  `CheckConnectivityAsync` is an unauthenticated `{ __typename }` probe only. Octopus is retiring the token endpoint's old address,
  `api.octopus.energy`, but has said `api.backend.octopus.energy` is not changing, so the two domains differ on purpose.
- **`Api`** defines the minimal API endpoints. `/` serves the embedded `status.html` (a single vanilla page that calls the
  other endpoints), and `/schedule` reads the cron, previous and next run from the Quartz triggers (`TriggerNames`). `/openapi.json` is generated by `Microsoft.AspNetCore.OpenApi` from the
  endpoint definitions (parameter types and `[Description]`/`[Range]`/`[DefaultValue]` attributes, `WithSummary`/
  `WithDescription`, and the named response records), and `Scalar.AspNetCore` serves `/scalar` from it — document API
  changes there, not by hand. `/health` must always return 200 while the process runs (the Docker `HEALTHCHECK` curls
  it, and an Octopus outage must not cause restarts). Non-obvious parts of `/spins`:
  - `fuel` binds through `FuelFilter` (a `TryParse` type) because minimal APIs bind enums case-sensitively and
    `?fuel=gas` must work; a schema transformer puts `FuelType`'s names back into the document as the enum.
  - `limit`'s range is enforced by `AddValidation()`. Bind failures (`limit=abc`) throw via `ThrowOnBadRequest` so the
    exception handler returns a 400 problem naming the parameter; without that they are an empty 400, and without the
    `StatusCodeSelector` a 500 that is logged as an error.
- **`HappyHours.cs`** holds the `/happy-hours` endpoints. `POST`/`DELETE /happy-hours/{code}/booking` are the only writes: they
  spend tokens, so `SameOriginFilter` requires `X-Requested-With: OctopusWheelSpinner` and a matching `Origin` (no CORS),
  and the `code` must match `^[A-Z0-9_]{1,64}$` and be a current Happy Hour from a fresh fetch before it is interpolated
  into GraphQL. `SavingSessionJob` still never books them.
- **`OctopusHealth`** is the Octopus reachability `/health` reports: a background probe (`OctopusClient.CheckConnectivityAsync`)
  cached for 30s so the request never waits on Octopus, logging only status changes.
- **`SpinStore`** uses `Microsoft.Data.Sqlite` directly with hand-written SQL, opening a connection per call. The
  `spin_attempts` table is created with `CREATE TABLE IF NOT EXISTS` in the constructor; `scratch_attempts` and `saving_session_attempts` are created the same way alongside it; there is no migration system,
  so schema changes need explicit handling for existing databases.
- **`Notifier`** posts to ntfy and swallows/logs every non-cancellation failure — notifications must never fail a run.

## Conventions

- Feature changes update `README.md` in the same commit (env var table, endpoint docs, project layout table).
- Code style: file-scoped namespaces, primary constructors, `sealed` classes/records, nullable enabled.
- CI (`.github/workflows/docker-publish.yml`) runs the integration tests first (`dotnet test`, in a `test` job) and only
  builds and pushes the multi-arch (amd64/arm64) image to GHCR on `main` and `v*` tags if they pass; version numbers
  come from GitVersion (`GitVersion.yml`, TrunkBased workflow: each commit on `main` bumps the patch from the latest
  `v*` tag; push a tag to change major/minor) and are passed into the
  Dockerfile as `VERSION`/`INFORMATIONAL_VERSION` build args. A separate `deploy` job (pushes to `main` only) then
  asks the home-swarm Woodpecker to roll the service forward. It holds `WOODPECKER_TOKEN`, a Woodpecker user token
  that can trigger any pipeline, so it runs nothing but `curl`: no third-party actions and no `GITHUB_TOKEN`
  permissions. Keep it that way. Every action is pinned to a commit SHA with its tag in a trailing comment; update
  both together.
- The container runs as non-root (`$APP_UID`); `DB_PATH` is set to `/data/spins.db` with `/data` mounted as a volume.
  The image also sets `DOTNET_GCgen0size=0x400000` and `DOTNET_TieredPGO=0`, and the project enables
  `InvariantGlobalization`, to keep memory low (~50 MiB).

## Backend probe failures (open, found 3 Dec 2026)

The health probe logs `api.backend.octopus.energy: HttpRequestException` many times a day (about 130 on 3 Dec), usually
followed by "reachable again" 30 to 60 seconds later. The cause is unknown, and it isn't the token endpoint's move to
`api.oegb-kraken.energy`: it was happening before the old address started returning 410s. The probe now logs the
`HttpRequestError` and the underlying socket error or exception type in brackets; start from those in the live logs.
Delete this section once it is explained.

## Deployment

The live instance is at `https://octopuswheelspinner.dutton.family` (`octopus.dutton.family` also still works). From the
internet, through Cloudflare, every path, including `/health`, redirects unauthenticated requests (302) to a sign-in
gateway, so curl can't reach the app without a session. On the home LAN the name resolves to the swarm directly, where
Authelia is bypassed for most apps; this one is listed in the host-side Authelia config beside swarmpit, traefik and
dozzle, so it requires sign-in on the LAN too (302, or 303 for a `POST`). Keep it there. The app has no authentication of its
own, and its only write endpoints are the Happy Hour booking ones (`POST`/`DELETE /happy-hours/{code}/booking`), which
spend Octopus tokens and are guarded by the `X-Requested-With`/`Origin` check; every other endpoint must stay read-only
and never return the API key or account details.
