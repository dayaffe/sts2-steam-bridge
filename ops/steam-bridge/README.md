# Linux Steam bridge

An iPhone running the game locally can join a friend's **unmodified** Steam game through a Linux machine that owns the Steam networking session. Live vanilla multiplayer has been verified end to end, including character selection, combat, turns and room changes without packet desync. The server does not simulate the game or stream video.

This repository contains the server extracted from launcher version **1.2.6**. The current compatible launcher includes the phone adapter and pairing UI. The server, phone-side transport adapter, pairing UI and protocol have automated integration coverage with an in-process test backend. Gameplay forwarding defaults to `disabled`; enable the verified `sockets` transport as described below. Matching game versions and disabled mods are required. The diagnostic `messages` and `legacy` transports remain unvalidated.

## Components

- `src/STS2Mobile.SteamBridge`: Linux x64 ASP.NET service and Steamworks.NET backend. Steam calls run on one dedicated thread. A single authenticated phone may control a session. Lobby join, matching-account checks, host-only forwarding, bounded queues and disconnect cleanup are implemented.
- `src/STS2Mobile.SteamBridge.Protocol`: shared .NET 9/10 client and wire framing, with no game or Steamworks dependency. The client binds to the launcher's authenticated Steam ID and aborts on identity changes. It never automatically retries gameplay actions.
- `tools/SteamBridgeInspector`: reads the owner's desktop `sts2.dll` as metadata, without executing it. Reports the assembly hash, Steam API call sites, channel/port constants and the public/protected transport API. Reports and game inputs stay in ignored local directories.
- This folder: isolated Steam desktop with browser/VNC access, reproducible dependency downloads, and container-specific namespace settings.

The phone adapter first shipped in version 1.2.6 with a `Steam Bridge` button in the game's main menu for the inspected 0.113 multiplayer interface. Current builds pair with your own server, then let you choose a hosting friend or paste a Steam lobby link. The pairing token is stored in the iPhone's device-only Keychain and is bound to the selected endpoint. The UI requires mods to be off. Friend discovery waits for Steam's initial presence synchronization, refreshes without restarting Steam, and listens for new lobby invitations while connected. A friend whose name Steam has not delivered yet shows the account's nickname for them or a placeholder, until the name arrives. The server also reports the joined lobby's members and their Steam names; current launcher builds show those names in the game. Invitations are retained for five minutes, including invitations to private lobbies. An invite sent while the server was offline may need to be resent after connecting. It invokes the game's normal join flow on its cached screen without opening the desktop friend picker, whose automatic fallback would create a competing transport.

The owned Linux public-beta v0.113.1 assembly was inspected: its SteamClient uses SteamNetworkingSockets.ConnectP2P on virtual port 0, sends the original packet bytes with flags 0 (unreliable) or 8 (reliable), ignores the outgoing game channel argument, and passes the received message's channel to a handler that ignores it. Steam allocates every message with channel -1 and only `ISteamNetworkingMessages` assigns one, so connection messages report -1; with `sockets` the bridge forwards them on channel 0. The `sockets` path has passed live vanilla-game testing. The other diagnostic backends (`messages`, `legacy`) remain unvalidated; legacy receive does not expose reliability.

## Steam runs only during a phone session

The permanent HTTP endpoint never initializes Steam's game API. An authenticated phone connection starts the dedicated container's Steam client and a short-lived game worker. The worker owns the native game session; when the phone disconnects, it exits before the controller closes Steam. Stored sign-in credentials remain private on disk, but no Steam client or game worker runs while idle. `/health` reports `ready: false, state: idle` in that state; this is expected.

The iPhone disconnects when the player leaves the game's main menu outside a bridge game, or presses Disconnect. Closing the pairing panel keeps the connection; use Disconnect to end it explicitly. Launcher builds after 1.2.7 also keep the session, and a game in it, while the player is in another app: the app plays silence through a mixable background audio session, so it keeps running until the player returns or force-quits it, and music from other apps keeps playing. With the game's mute in background setting on, the game is silent meanwhile. 1.2.7 and earlier disconnect on switching apps. An abrupt connection loss is detected by 15-second WebSocket pings with a 15-second reply deadline. Resuming requires an explicit connection; gameplay packets are never replayed. While connected, this session still uses the account for Slay the Spire 2.

Launcher builds after 1.2.6 keep the server session after a failed join or a finished bridge game while the main menu is open. The server leaves the lobby and closes the peer connection, and Steam stays up, so the next join starts at once instead of waiting for Steam to start again. A join or connect request the server never answered, for example one cancelled mid-request, still ends the session, so a late lobby entry cannot linger. Those builds also hold up to 16 MiB of host packets while the game is loading a scene, where 1.2.6 disconnects past 64 packets.

If the server's Steam client briefly loses its connection to Steam's servers, a ready session is kept for up to 20 seconds, because an established peer connection can survive that. The server logs the loss and the recovery; past 20 seconds the session ends as before. An account change or lost ownership still ends it at once.

`STEAM_BRIDGE_MANAGE_STEAM=1` is set by the supplied Compose file and is accepted only inside Docker. Outside this dedicated container, the service can end its game worker but does not terminate the user's desktop Steam client.

## Prepare on Linux

Requires Docker access, Linux x86_64, Python 3 and the repository's pinned .NET SDK (`10.0.401`) on PATH. The publish output is self-contained; the running container needs no SDK.

```sh
python3 ops/steam-bridge/prepare-linux.py --desktop --load-profile
```

`--load-profile` runs a short-lived privileged Docker helper that loads **only** `sts2-steam-bridge` into AppArmor. It writes no host sysctl and changes no other AppArmor profile. Steam itself runs as uid 1000, with no effective capabilities. A `SYS_ADMIN` bounding capability enables namespace syscalls in Docker's default seccomp policy. The prepared syscall profile is Moby's pinned default plus `pivot_root`, required by bubblewrap. The named AppArmor profile permits Steam's nested sandbox; `aa-exec` removes the extra unconfined label that otherwise sends Ubuntu 26.04's children into `unprivileged_userns`.

The AppArmor profile must be loaded again after reboot before starting this container. The setup command preserves existing tokens, Steam data and the selected transport, account pin and desktop bind in the ignored `.work/steam-bridge/compose.env`. Explicit `STEAM_BRIDGE_*` environment values override those settings on a later setup run. App state defaults to `~/.local/state/sts2-steam-bridge`, mode 0700; it is outside the checkout. Set `STEAM_BRIDGE_HOME` to choose another private directory. The current Compose image assumes host uid 1000.

By default only loopback ports are published:

- `127.0.0.1:6091`: private Steam desktop, protected by a generated VNC password.
- `127.0.0.1:6092`: bridge diagnostics and authenticated WebSocket endpoint.

For private tailnet desktop access, set `STEAM_BRIDGE_DESKTOP_BIND` to this server's Tailscale IPv4 address before setup. Other non-loopback addresses are refused. Alternatively tunnel the default desktop:

```sh
ssh -L 6091:127.0.0.1:6091 <you>@<your-server>
```

Open `http://127.0.0.1:6091/vnc.html?autoconnect=1&resize=scale`. Read the VNC password from the private `.vnc/password` file in the data directory. Steam is normally closed while idle. For initial sign-in or maintenance, open it explicitly:

```sh
docker exec -d sts2-steam-bridge aa-exec -p sts2-steam-bridge -- steam -cef-disable-gpu
```

Sign in **in Steam**, including Steam Guard, install your owned game, and choose **Steam > Exit** when finished. Later phone connections start it automatically using that saved sign-in. Do not put Steam passwords, cookies, login QR codes, app files, bridge tokens or VNC passwords in issues, source control or CI logs.

The bridge never receives a Steam password: it uses the regular running Steam client. `/health` exposes readiness only, without account identity. `Authorization: Bearer <bridge-token>` is required for `/bridge`; query-string credentials are refused.

## Audit and enable the correct transport

```sh
dotnet run --project tools/SteamBridgeInspector -- \
  '/path/to/owned/game/sts2.dll' > .work/steam-bridge/game-transport.json
```

Inspect `SteamClient`, its connection initializer and the packet receive/send methods. Establish the exact Steam API family, virtual port, reliability semantics, game channel framing, initialization callbacks and version/mod/data handshake. Use the matching original game version and no gameplay mods. The server must be signed into the same Steam ID as the launcher.

After auditing, pin `STEAM_BRIDGE_STEAM_ID` and select `STEAM_BRIDGE_TRANSPORT=sockets` when starting Compose. The startup script creates a private `bridge-state/steam_appid.txt` and launches the bridge from that directory, alongside the ordinary Steam client. `connect` refuses a disabled transport and forwarding refuses every peer except the joined lobby's owner. The prototype only joins another host's lobby; it does not host.

The production phone client accepts only `wss://<host>/bridge` on port 443, with normal certificate validation. Put the bridge behind your existing TLS proxy or private network before phone testing. It does not connect to the local plaintext diagnostic port. Do not expose the Steam desktop publicly.

## Phone setup

Install the current compatible iPhone launcher from [the latest launcher release](https://github.com/dayaffe/sts2-ios-launcher-public/releases/latest). Use the same bundle ID and sideloader as your current fork. Enable Tailscale on the iPhone if the server is private, match the host's game version, turn mods off, and open **Steam Bridge** from the game's main menu. Enter `wss://<your-private-server>/bridge` and the token from the server's private `bridge-token` file. Press **Connect to server**, then choose a hosting friend. No credentials or game files belong in the Actions build.

A failed phone connection shows its stage, exception type and message in the Steam Bridge panel, with the stack trace in the local `full-game-startup.log`. The first host message can arrive on Steam channel -1; the verified `sockets` path maps it to game channel 0 and continues forwarding packets. Launcher builds after 1.2.6 also show the reason Steam gives when the host closes the connection, such as "Player is not in the lobby!", and, back on the main menu, why the last bridge game's connection ended.

The bridge joins another player's Steam lobby; it does not host. Losing the bridge disconnects the game; it does not replay packets or silently reconnect. The verified gameplay path requires the compatible launcher, an owned game signed in to the same Steam account, matching game versions and mods disabled.

## Protocol

Server greeting: `{"type":"hello","protocol":1,"status":{...}}`. Steam IDs and lobby IDs use decimal strings to preserve all 64 bits.

Text commands have `id` and `type`: `status`, `friends`, `join` (`lobbyId`), `connect` (`virtualPort`, `channels`) and `disconnect`. Replies have `type=result`, the request `id`, `ok`, and `data` or `error`. Control commands are bounded to 8 KiB and have a 20-second deadline. Native transport opening is distinct from the game's successful handshake.

Binary messages preserve an entire original game packet in one WebSocket message: ASCII `S2B1` (4 bytes), reliability byte (0/1), reserved zero byte, little-endian channel u16, peer Steam ID u64, then the unchanged payload. Payload limit is 512 KiB, matching the audited Steam send limit. The server holds up to 8 MiB for a phone that reads slowly, so a host's burst of many small messages is delivered in order. Oversize or invalid envelopes, slow-reader overflow past that limit and account changes end the session, with the reason in the server log. Packets for an unknown peer or unauthorized channel never reach Steam. Like the game's own SteamClient, the server drops a phone packet that Steam refuses, or one that arrives after the host connection closed, instead of ending the session; it logs the first drop and every hundredth. Phone packets queue for the Steam thread without waiting for each send, and the thread wakes as soon as a command or packet arrives. Friend presence stops refreshing while a game connection is open. Game packets and credentials are not logged.

## Validation

```sh
dotnet test tests/SteamBridge.Tests
dotnet build tools/SteamBridgeInspector
```

### Server-side join probe

The probe checks the join path from the server itself, without the phone or a new IPA. It uses the bridge's own Steam account, so it needs no second account; a friend still hosts as in a phone test. Disconnect the phone first: the bridge serves one session at a time. From the repository root on the server:

```sh
dotnet run --project tools/SteamBridgeProbe
dotnet run --project tools/SteamBridgeProbe -- --friend '<friend name or Steam ID>'
```

The first command starts Steam, lists friends hosting the game and invitations, then exits. The second joins that friend's lobby, opens the Steam connection, waits for the host's first game message and listens 15 more seconds (`--listen` changes this). It reads the Steam ID from `.work/steam-bridge/compose.env` (or `--steam-id`) and the token from the state directory (or `--token-file`), and connects only to the local bridge port. It never sends game packets: the host sees a player connect and leave, and nothing joins the host's game. `PASS` confirms the server can join and receive the initial host message; the probe does not exercise the phone gameplay path. Because it never answers, the host's game may close the silent connection while it listens; a "then the Steam connection closed" line after `PASS` is expected. Phone-to-host forwarding is exercised by a phone session, as confirmed in the live acceptance above.

Live acceptance passed: a friend hosts an unmodified matching desktop game; the iPhone joins through Linux; both select characters, enter combat, play cards, finish turns and change rooms without desync. The bridge is intended for this configuration: compatible launcher, signed-in Steam account, matching game versions and no gameplay mods. Automated protocol tests complement this live check but do not replace it.

## Dependency provenance

Steam launcher: Valve's official Linux package, SHA-256 pinned in `Dockerfile`; it updates itself normally at runtime. Steamworks.NET: MIT-licensed NuGet 2024.8.0, locked by NuGet content hash. Its Linux native companion is fetched from the maintainer's release tag and verified by SHA-256. Moby's Apache-2.0 seccomp policy is fetched from commit `f862455628f78f84c937e967e4a03902fb1dee11` and verified before applying the local pivot rule. No game files or Steam credentials are included in source, images or CI artifacts.
