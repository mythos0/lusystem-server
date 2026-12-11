# LuServer — the LuSystem Windows server

The personal server software behind **[LuSystem](https://github.com/mythos0/lusystem)**
(the Ludo game for Android). Runs on your Windows PC, exposes itself through a
Cloudflare quick tunnel, and gives you a live dashboard of your players with
three superpowers:

| Superpower | What it does |
|---|---|
| **Live dashboard** | Every player that opens the LuSystem app appears here: name, device, online state, what they're playing — updated in realtime. |
| **Realtime notifications with images** | Compose a title + message + picture and push it to all active phones (or pick specific players). Arrives as a rich Android notification with the image, plus an in-app card — instantly, no app restart. |
| **Premium items & gifts** | Your 3D/premium content library. Players request items from the in-game shop; you approve with one click and the item is **streamed straight into their phone and applied immediately** (hot-apply — no restart needed for skin items). Or gift items to any player, any time. |

No passwords, no accounts: the phone app and this server authenticate each other
with **LXA-1**, a passwordless HMAC-based handshake that only works between the
LuSystem app and your server. Players discover your current tunnel link
automatically from a signed file this server publishes to the game repo —
nobody ever types an address.

---

## Quick start (Windows 10 1809+ / 11)

1. Download `LuServer-vX.Y.Z-win-x64.zip` from [Releases](../../releases) and
   extract it anywhere (e.g. `C:\LuServer`).
2. Run `LuServer\LuServer.WinUI.exe`.
   - The first start auto-downloads `cloudflared.exe` (~40 MB) from Cloudflare's
     official releases and starts a quick tunnel.
3. **Set your GitHub token** (Settings → GitHub link publishing):
   - Create a fine-grained token with **Contents: read & write** on your fork /
     the `lusystem` repo.
   - The moment the tunnel starts, the server publishes the current link to
     `server/tunnel.json` in the game repo. Every player's app picks it up
     automatically (they poll the raw GitHub file).
4. Add premium items: put item folders in `LuServer\PremiumLibrary\` and hit
   *Rescan library* (see format below).
5. Hand the LuSystem APK to your players — done. They appear on the dashboard
   as soon as they open the app.

> The headless console build (`LuServer-Headless\`) runs the identical engine +
> API; use it for servers without a desktop session or on Linux/macOS.

## Premium item format

```
PremiumLibrary/
  <itemId>/
    meta.json    {"id":"neon-board","name":"Neon Board","type":"board_theme",
                  "version":2,"hotApply":true,"desc":"Neon glow skin"}
    item.obj     the content (JSON skin spec for board/token/dice/effect packs)
    icon.png     shown in the in-game shop
```

- `type`: `board_theme` | `token_skin` | `dice_skin` | `effect_pack` | `sound_pack`
- `hotApply: true` → applied instantly in the running app (no restart).
  `sound_pack` requires a restart — the app tells the player when needed.

## Admin HTTP API (headless / scripting)

Bearer token from `config.json` (`adminToken`) — the WinUI dashboard talks to
the engine in-process and doesn't need it:

```
GET  /admin/state                       devices, requests, gifts, notifications, catalog
POST /admin/notify    {title, body, imagePath?, all|deviceIds[]}
POST /admin/gift      {itemId, all|deviceIds[]}
POST /admin/request/{id}/approve | /deny
POST /admin/catalog/refresh
POST /admin/tunnel/start | /stop
GET  /admin/logs
```

## Device API (used by the app — LXA-1 signed)

```
POST /api/hello          handshake (X-LXA-Auth header)
GET  /api/events         signed long-poll event stream (notifications, gifts)
POST /api/ack            acknowledge event ids
POST /api/status         heartbeat + match status for the dashboard
GET  /api/premium/catalog
POST /api/premium/request
GET  /premium/{item}/{file}   item bundle download (session-authenticated)
GET  /notifimg/{file}         notification image download (session-authenticated)
```

Everything the server pushes is HMAC-signed; the app verifies each envelope and
rejects anything unsigned — knowing the tunnel URL is worthless without the
LXA keys.

## Build from source

```
dotnet test tests/LuServer.Core.Tests       # engine + full integration test (any OS)
dotnet build LuServer.WinUI -c Release -p:Platform=x64   # dashboard (Windows only)
dotnet run --project LuServer.Headless      # console server (any OS)
```

CI runs the Core tests on Linux and builds the WinUI app on Windows for every
push; releases are packaged automatically by GitHub Actions.

## Layout

- `LuServer.Core` — engine: LXA-1 crypto (byte-identical mirror of the app's
  Kotlin implementation), device registry, event queues, premium catalog,
  Kestrel API, tunnel manager, GitHub link publisher
- `LuServer.WinUI` — the dashboard (WinUI 3, .NET 8, unpackaged)
- `LuServer.Headless` — console host of the same engine
- `tests/LuServer.Core.Tests` — cross-language LXA vectors + full-stack
  integration test (simulated Android client drives the real HTTP API)

## Security notes

- The GitHub token is stored in `config.json` next to the app — keep the folder
  private. (DPAPI encryption of the token is on the roadmap.)
- LXA-1 uses daily-rotated HMAC keys; replays are rejected; session signatures
  are verified with constant-time comparison.
- The tunnel publishes an *authenticated* link file — the URL alone can't call
  the API (per-device LXA credentials are required for every endpoint).

## License

MIT — see [LICENSE](LICENSE).
