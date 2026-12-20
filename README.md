# LiveTvAccess: per-user Live TV tuners for Jellyfin

<img src="assets/livetvaccess.png" alt="LiveTvAccess TV and access keyhole logo" width="420">

A Jellyfin server plugin that gives each user their own Live TV tuner, or several. It works with the official Jellyfin apps and
needs no client changes.

Say you run one Jellyfin server with two M3U tuners (for example, two IPTV provider accounts):

- **User A** sees and plays only tuner 1's channels.
- **User B** sees and plays only tuner 2's channels.
- **User C** has no Live TV at all. This uses Jellyfin's own "Allow Live TV access" setting, so the plugin does
  nothing for it.
- Each user gets one clean channel list. Nobody sees duplicates from the other tuner.
- A user can have several tuners, and then sees the channels of all of them.
- A user can't run two Live TV streams at once, whatever tuners they have (a setting, on by default).
- Admins are never restricted.

> **This branch (`jellyfin-12.2`) is for Jellyfin 12.2 and tested on 12.4.0.** For Jellyfin 10.11.11, use the
> [`main` branch](https://github.com/25Braeden/jellyfin-livetv-plugin/tree/main).

| Jellyfin | Branch | Status |
|---|---|---|
| 10.11.11 | [`main`](https://github.com/25Braeden/jellyfin-livetv-plugin/tree/main) | tested (Gate 3 224/224, Core/plugin tests) |
| 12.2 | `jellyfin-12.2` (this branch) | tested (Gate 3 224/224); no real-client smoke test yet |
| 12.4.0 | `jellyfin-12.2` (this branch) | verified locally (244/244 checks); production health checks and a real-provider HLS segment passed; device UI testing remains incomplete |

A build from one branch does **not** work on the other server version. Jellyfin loads a plugin only if the server
version is >= the plugin's `targetAbi`, and the two branches target different .NET runtimes (`net10.0` here,
`net9.0` for 10.11) and different Jellyfin APIs. So this 12.2 build won't load on 10.11 (its `targetAbi` is
12.2.0.0 and 10.11 runs on .NET 9), and the 10.11 build is not supported on 12.2 (Jellyfin may try to load it, but
it was built against 10.11 APIs). Build from the branch that matches your server.

> **Status: v0.1.4.0, 12.2 port.** The plugin is built against Jellyfin 12.2 and has also been checked on 12.4.0 (see [Compatibility](#compatibility)). It
> passes the automated test suite and the live acceptance script (Gate 3, 224/224) on a local 12.2 server, but it
> has not yet been confirmed with any real client (web, Android TV, iOS); the plan is in
> [`docs/gate5-test-plan.md`](docs/gate5-test-plan.md). Try it on a test server first, and read [Known limitations / not yet verified](#known-limitations--not-yet-verified).

## How it works

Jellyfin has no per-user tuner setting, so the plugin builds one from Jellyfin's own features and then closes the gaps:

1. **Tags channels by tuner.** After every guide refresh, each channel gets a `livetv-<tuner>` tag, based on which
   M3U tuner it came from.
2. **Blocks the other tuners' tags per user.** Each non-admin user's *Block items with tags* list is set so their
   channel list and guide only show their own tuner. The plugin only manages tags that start with `livetv-`.
3. **Default-deny request filter.** A global MVC action filter checks every non-admin request that names a Live TV
   channel, program, live stream or open token, including streaming and legacy HLS routes. Anything the plugin can't
   positively match to the caller's tuner is refused (403), so a hand-built request can't reach another tuner's
   stream. Responses are also scrubbed so non-admins don't see tuner URLs or provider credentials.
4. **One stream per user.** With *Limit each user to one live stream at a time* (on by default), the plugin tracks
   which open streams each non-admin user is using, across all tuners, and refuses a second one with HTTP 409. The same
   channel on two of the user's devices shares one stream and counts once. Live items of other channel plugins, such as
   Sports Hub's *Live Sports* games, count too. Jellyfin's own *simultaneous stream limit*
   per tuner still applies too.
5. **Fails closed.** An unconfigured plugin, or one that detects a different Jellyfin version, denies Live TV to
   non-admins until fixed. Admins and library playback (movies, music) are unaffected.

A startup **self-check** verifies the Jellyfin endpoint shapes the filter relies on, that each configured tuner exists
and has channels, and that no stream URL appears on two tuners. Its result is shown on the settings page and at
`GET /LiveTvAccess/Status` (admin only; it never returns URLs).

The design notes, with Jellyfin source file and line references for every hook the plugin uses, are in
[`docs/research.md`](docs/research.md).

## Compatibility

- **Built against Jellyfin 12.2; also verified on 12.4.0** (official `jellyfin/jellyfin` images).
  Port notes and the 12.2 source review are in [`docs/research.md`](docs/research.md) and
  [`docs/port-12-setup.md`](docs/port-12-setup.md). The plugin relies on Jellyfin internals (endpoint argument
  names, response shapes, the channel ID scheme, the `RefreshGuide` task key). An endpoint incompatibility causes the self-check to fail and Live TV is denied to non-admins. Don't upgrade Jellyfin
  before re-testing the plugin against the new version.
- **Pin your server image** to an exact version (the full 12.2.x patch tag you tested, or an image digest) in
  Docker Compose, not `latest` or a floating tag, so an automatic pull can't upgrade Jellyfin underneath the plugin.
- M3U tuners only. Other tuner types such as HDHomeRun are not supported (the self-check rejects a tuner URL that
  isn't a Jellyfin M3U tuner).
- Built for `net10.0` against `Jellyfin.Controller`/`Jellyfin.Model` 12.2.0; `targetAbi` is 12.2.0.0.

## Install

### Plugin catalog

In **Dashboard → Plugins → Repositories**, add **LiveTvAccess** with this URL:

```text
https://raw.githubusercontent.com/25Braeden/jellyfin-livetv-plugin/main/manifest.json
```

Then open **Catalog**, select **LiveTvAccess**, install it, and restart Jellyfin.
The catalog includes the description, developer name, artwork, and verified download checksum.
Configure the tuner/user mappings under **Settings**; unconfigured non-admin Live TV access is denied.
Manually installed users can add the repository without deleting their plugin configuration.

For Jellyfin 10.11.11, use `manifest-10.11.json` instead. The .NET 9 and .NET 10 builds are not interchangeable.
Prebuilt ZIPs are also on the [GitHub releases page](https://github.com/25Braeden/jellyfin-livetv-plugin/releases).
Extract a ZIP into its own `LiveTvAccess_<version>` plugin folder, with DLLs and `meta.json` directly inside.

### Build this branch manually

1. Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).
2. Build and package it:

   ```sh
   scripts/package_release.sh
   ```

   This creates `dist/LiveTvAccess_0.1.4.0/` (two DLLs and a `meta.json`), a manual-deploy tarball, and
   `dist/LiveTvAccess_0.1.4.0_jellyfin-12.2.zip` for the catalog, and prints SHA-256 sums.
3. Copy the `LiveTvAccess_0.1.4.0` folder into your Jellyfin `plugins/` directory (for the Docker image, that is
   `/config/plugins/`, owned by the user Jellyfin runs as) and restart Jellyfin.
4. In Jellyfin, for each M3U tuner under *Dashboard > Live TV*, set **Simultaneous stream limit** to at least `1`, and
   to no more than your provider allows. (`0`, unlimited, lets apps play without Jellyfin opening a counted stream.)
5. Open *Dashboard > Plugins > LiveTvAccess* and configure it (below).

[`docs/deploy.md`](docs/deploy.md) is a full step-by-step runbook (pre-flight checklist, config pre-seeding so
there is no unprotected gap, backup, verification, troubleshooting and rollback). It was written for a Docker
Compose setup behind Caddy, so adjust the paths for your own layout.

For publishing catalog updates, see [catalog maintenance](docs/catalog.md).

## Configure

On the plugin's settings page:

- **Tuners:** give each tuner a key (`a-z`, `0-9`, `-`; `unassigned` is reserved) and its M3U path or URL, which
  must match the one in Jellyfin's Live TV settings exactly.
- **Users:** tick one or more tuners for each user. Users with no entry get no Live TV.
- **Limit each user to one live stream at a time:** on by default. An account shared by a household counts as one user.
- **Status:** shows the self-check result, per-tuner channel counts, and a "Run check now" button.

**Adding a tuner later:** add it in Jellyfin, let *Refresh Guide* finish so its channels exist, and only then add it
here. A configured tuner without channels (or whose URL isn't one of Jellyfin's tuners) is reported as a warning: its
users can't watch its channels, and the other tuners keep working. Only when every configured tuner is broken does the
self-check fail and deny Live TV to every non-admin.

Changes apply without a restart. After changing a tuner URL or playlist, run *Scheduled Tasks > Refresh Guide*.

Before you go live:

- **No stream URL may appear in more than one playlist.** Check with
  `python3 scripts/m3u_overlap.py tuner1.m3u tuner2.m3u` (standalone, standard library only, never prints URLs).
  Shared streams make users of different tuners interfere with each other.
- **Keep playlists short.** Jellyfin's guide refresh gets slow as channel counts grow (quadratic; about 13 hours
  projected at 16,000 channels). Import only the channels you want.
- Tuner URLs can contain provider credentials. The plugin hides them from non-admins, but keep them out of version
  control.

## Known limitations / not yet verified

- **The stream limit while a channel is being recorded.** If a user watches a channel that Jellyfin is also recording,
  the stream stays open after they stop, and counts for them until the recording ends.

**What this is, security-wise.** The plugin is a default-deny request filter plus Jellyfin's own tag-based
visibility (*Block items with tags*). It has been reviewed and has extensive automated and live tests, but it has not
been independently audited. Treat it as an access-control layer for a trusted household, not as a hardened security
boundary.

Not yet verified:

- **Real clients.** Tested with scripted API calls (Gate 3) only; no real client app (web, Android TV, iOS) has been
  smoke-tested yet (see [`docs/gate5-test-plan.md`](docs/gate5-test-plan.md)).
- **A real provider at scale.** Tests use small fake M3U playlists, not a real IPTV provider with thousands of
  channels.
- **A second real tuner.** Both test tuners are fake playlists on one local server; no second real tuner/provider
  account has been tested.
- **HLS/DASH provider sources.** Test streams are MP4/TS; providers whose M3U entries point at `.m3u8` or `.mpd`
  manifests are untested.
- **WebSocket safety.** Response scrubbing is tested on HTTP API responses; end-to-end WebSocket messages have not been
  checked live.

Accepted risks:

- **Anonymous legacy HLS segment requests.** Some browsers fetch HLS segments without auth, so anonymous requests on
  the legacy HLS segment routes are allowed, but only for a currently running transcode job; the random job name is
  the only secret. See accepted risk A1 in [`docs/research.md`](docs/research.md).
- Denial of service by device ID and raw logo URLs in image info, documented in [`docs/research.md`](docs/research.md)
  under "Remaining gaps".

Other limitations:

- Admins see every tuner's channels.
- With a simultaneous stream limit above 0, Jellyfin disables direct play for Live TV, so all Live TV goes through
  the server.
- A crashed client can hold its tuner slot until Jellyfin cleans the stream up.
- DVR recordings use the same tuner slot and are not per-user.
- For a few seconds after a guide refresh, new channels can show in lists before they are tagged. Playback is still
  enforced during that time.

## Development

```sh
dotnet build
dotnet test --settings tests/default.runsettings
```

Layout:

| Path | What |
|---|---|
| `src/LiveTvAccess.Core` | Framework-agnostic policy: tuner catalog, user-to-tuner map, access decisions, ID parsing. No Jellyfin or ASP.NET references, so it can be reused (for example behind a reverse proxy). |
| `src/Jellyfin.Plugin.LiveTvAccess` | The plugin: request filter, tag sync, config page, self-check, status API. |
| `tests/` | xUnit unit tests for both projects. |
| `scripts/` | Packaging, local deploy, and live acceptance/scale tests against a local Jellyfin. |
| `docker-compose.12.yml`, `tuners/`, `fakestreams/` | A local Jellyfin 12.2 with two fake M3U tuners (`docker-compose.yml` is the 10.11.11 stack). |
| `docs/` | Design research, deployment runbook, real-client test plan, progress log. |
| `review/` | Findings from independent code reviews. |

### Local test stack

```sh
docker compose -f docker-compose.12.yml up -d   # Jellyfin 12.2 at http://localhost:8097
cp .env.example .env                            # then add JELLYFIN_API_KEY_12 from your LOCAL Jellyfin
scripts/deploy_local12.sh                       # build, install into ./local12/config/plugins, restart
```

Server preparation and the environment variables that point `scripts/gate3_test.py` (the live acceptance test,
local only) at the 12.2 stack are in [`docs/port-12-setup.md`](docs/port-12-setup.md).

`test-media/` is gitignored, so on a fresh clone put two short H.264 clips there named `clip1.mp4` and `clip2.mp4`
(any small videos will do). Then `scripts/make_ts_fixture.sh` builds `live1.ts` from `clip1.mp4`, and
`scripts/library_fixture.py` builds the library fixture (both need `ffmpeg`). `scripts/gate3_test.py` creates test
users A, B and C and temporarily edits `tuners/tuner2.m3u`. Never point these scripts at a real server.

## Contributing

Issues and pull requests are welcome. Please run the unit tests first, and keep the plugin pinned to the Jellyfin
version it was verified against, with a note on any API that looks version-fragile.

## License

GPL-3.0, the same license as the Jellyfin plugin template. See [LICENSE](LICENSE).
