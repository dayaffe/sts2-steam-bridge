# STS2 Steam Bridge

Experimental Linux server for connecting the STS2 Mobile iPhone launcher to friends hosting Slay the Spire 2 on Steam. The iPhone runs the game locally. The server owns the Steam networking session and forwards the game's packets.

**Live multiplayer joining remains unresolved.** Steam sign-in, friend discovery, lobby entry and native peer connection have worked in live tests. The phone then disconnected before exchanging game packets: the bridge refused the host's first message because Steam reports channel -1 for connection messages. That refusal is fixed but not yet verified live. The 64 automated bridge tests exercise an in-process backend, the client adapter, the native channel mapping, offline grace, lobby refusal text and name fallbacks. The Steamworks backend itself runs only against live Steam; `tools/SteamBridgeProbe` checks its join path from the server.

## Included code

- `src/STS2Mobile.SteamBridge` contains the ASP.NET gateway, per-session Steam worker, Steamworks backend, friend discovery and connection cleanup.
- `src/STS2Mobile.SteamBridge.Protocol` contains the shared WebSocket client, control messages and packet framing.
- `ops/steam-bridge` contains the Docker image, Compose configuration, AppArmor profile and Linux setup script.
- `tools/SteamBridgeInspector` inspects the multiplayer API in an owner's desktop game assembly.
- `tools/SteamBridgeProbe` stands in for the phone on the server: it joins a friend's lobby with the bridge's own Steam account and reports whether the host's first game message arrives. It needs no second Steam account and never sends game packets.
- `tests/SteamBridge.Tests` contains the protocol, lifecycle and friend-discovery tests. Its `Fixtures` directory includes the launcher adapter so compatibility tests build independently of the iPhone application.

## Setup

Use Linux x86_64, Docker with Compose, Python 3 and .NET SDK 10.0.401 on PATH. The supplied container setup uses AppArmor and assumes host uid 1000.

```sh
git clone https://github.com/dayaffe/sts2-steam-bridge.git
cd sts2-steam-bridge
export STEAM_BRIDGE_STEAM_ID='<your numeric Steam ID>'
export STEAM_BRIDGE_TRANSPORT=sockets
python3 ops/steam-bridge/prepare-linux.py --desktop --load-profile
```

The setup publishes a self-contained Linux executable, downloads checksum-pinned native dependencies, prepares private persistent state, loads the supplied AppArmor profile and starts the desktop container. The `--load-profile` option uses a privileged Docker helper to load that profile.

Then open the private Steam desktop, sign in to your Steam account, install your owned game and choose Steam > Exit when finished. Phone connections use that saved sign-in.

The server and launcher must use the same Steam account. Native Steam transport was inspected against game version 0.113.1. The phone and host need matching game versions with mods disabled.

The default desktop address is `http://127.0.0.1:6091/vnc.html?autoconnect=1&resize=scale`, and the local bridge health endpoint is `http://127.0.0.1:6092/health`. Configure HTTPS through your private network or reverse proxy for the phone endpoint `wss://<your-server>/bridge` on port 443. The pairing token is generated in `~/.local/state/sts2-steam-bridge/bridge-token` by default.

Steam starts when an authenticated phone connects. The game worker exits and Steam closes when the phone session ends. Idle health reports `ready=false` and `state=idle`.

Complete sign-in, TLS, pairing, maintenance and acceptance-test instructions are in the [Linux setup guide](ops/steam-bridge/README.md).

## Build and test

```sh
dotnet test tests/SteamBridge.Tests
dotnet build tools/SteamBridgeInspector
dotnet build tools/SteamBridgeProbe
dotnet publish src/STS2Mobile.SteamBridge -c Release -r linux-x64 --self-contained true -o .work/steam-bridge-publish
```

For a runnable server, use the setup script to provision `libsteam_api.so` beside the published executable.

## Source and license

Extracted from `dayaffe/sts2-ios-launcher-public` at commit `f01de8f5f816f6d0297fcd56507d472876681d38`, corresponding to launcher release 1.2.6. The server and shared protocol source have changed since the extraction; this repository now owns the server, and the launcher keeps a synced copy. Standalone project wiring, SDK discovery and documentation were adapted for this repository. The adapter test fixture mirrors the launcher's `src/STS2Mobile.GameHost/SteamBridgeNetClient.cs` and must stay identical to it, as must the shared protocol project. [Original source](https://github.com/dayaffe/sts2-ios-launcher-public/tree/f01de8f5f816f6d0297fcd56507d472876681d38)

The compatible iPhone build and SideStore source are published in the launcher repository. [Launcher release 1.2.6](https://github.com/dayaffe/sts2-ios-launcher-public/releases/tag/v1.2.6)

MIT licensed. The original copyright and license are preserved in [LICENSE](LICENSE).
