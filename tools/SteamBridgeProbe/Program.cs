using System.Diagnostics;
using System.Globalization;
using System.Net.WebSockets;
using System.Text.Json;
using STS2Mobile.SteamBridge.Protocol;

// Stands in for the phone on the bridge server, with the bridge's own Steam account: it joins a friend's lobby, opens
// the native connection and reports how far the vanilla handshake gets. It never sends game packets, so the host only
// sees a player connect and leave.
const string Usage = """
    Usage: SteamBridgeProbe [--friend <name or Steam ID> | --lobby <lobby ID>] [--listen <seconds>]
                            [--steam-id <ID>] [--token-file <path>] [--endpoint ws://127.0.0.1:6092/bridge]
    Without --friend or --lobby it lists friends hosting Slay the Spire 2 and invitations, then exits.
    Run it from the repository root on the bridge server while the phone is disconnected.
    """;

var settings = new Dictionary<string, string>(StringComparer.Ordinal);
for (int i = 0; i < args.Length; i++)
{
    if (args[i] is not ("--friend" or "--lobby" or "--listen" or "--steam-id" or "--token-file" or "--endpoint") || i + 1 >= args.Length)
    {
        Console.Error.WriteLine(Usage);
        return 2;
    }
    settings[args[i]] = args[++i];
}
var endpoint = new Uri(settings.GetValueOrDefault("--endpoint") ?? "ws://127.0.0.1:6092/bridge");
if (endpoint.Scheme != "ws" || !endpoint.IsLoopback)
{
    Console.Error.WriteLine("The probe only talks to the bridge's local port, for example ws://127.0.0.1:6092/bridge.");
    return 2;
}
string? steamIdText = settings.GetValueOrDefault("--steam-id") ?? Environment.GetEnvironmentVariable("STEAM_BRIDGE_STEAM_ID") ?? ComposeSetting("STEAM_BRIDGE_STEAM_ID");
if (!ulong.TryParse(steamIdText, NumberStyles.None, CultureInfo.InvariantCulture, out ulong steamId) || steamId == 0)
{
    Console.Error.WriteLine("Pass --steam-id, set STEAM_BRIDGE_STEAM_ID, or run from the repository root after setup.");
    return 2;
}
if (!int.TryParse(settings.GetValueOrDefault("--listen") ?? "15", NumberStyles.None, CultureInfo.InvariantCulture, out int listen))
{
    Console.Error.WriteLine(Usage);
    return 2;
}
string home = Environment.GetEnvironmentVariable("STEAM_BRIDGE_HOME")
    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local/state/sts2-steam-bridge");
string tokenFile = settings.GetValueOrDefault("--token-file") ?? Path.Combine(home, "bridge-token");
string token;
try { token = File.ReadAllText(tokenFile).Trim(); }
catch (Exception error) when (error is IOException or UnauthorizedAccessException)
{
    Console.Error.WriteLine($"Could not read the pairing token at {tokenFile} ({error.GetType().Name}). Pass --token-file.");
    return 2;
}

var clock = Stopwatch.StartNew();
using var socket = new ClientWebSocket();
socket.Options.Proxy = null;
socket.Options.SetRequestHeader("Authorization", "Bearer " + token);
try
{
    using var opening = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    await socket.ConnectAsync(endpoint, opening.Token);
}
catch (Exception error) when (error is WebSocketException or OperationCanceledException)
{
    Say($"FAIL: could not open {endpoint}: {error.Message} Check that the container is running; a wrong token is refused with HTTP 401.");
    return 1;
}
Say("Bridge connected. Waiting for Steam on the server to start and sign in (up to 2 minutes)...");
BridgeClient bridge;
try
{
    using var startup = new CancellationTokenSource(TimeSpan.FromMinutes(2));
    bridge = await BridgeClient.AttachAsync(socket, steamId, startup.Token);
}
catch (Exception error) when (error is InvalidOperationException or OperationCanceledException or WebSocketException or JsonException or KeyNotFoundException)
{
    Say($"FAIL: Steam did not become ready: {error.Message} The bridge serves one session at a time, so disconnect the phone first.");
    return 1;
}
await using (bridge)
    return await ProbeAsync(bridge);

async Task<int> ProbeAsync(BridgeClient bridge)
{
    Say("Steam is ready.");
    var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var firstPacket = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var ended = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    long packets = 0, bytes = 0;
    bridge.EventReceived += message =>
    {
        string? type = message.GetProperty("type").GetString();
        if (type == "transport_error") ended.TrySetResult("the bridge reported a transport error");
        if (type != "connection") return;
        JsonElement data = message.GetProperty("data");
        string state = data.GetProperty("state").GetString() ?? "";
        string detail = data.TryGetProperty("detail", out JsonElement text) ? text.GetString() ?? "" : "";
        Say("Steam peer state: " + state.Replace("k_ESteamNetworkingConnectionState_", "", StringComparison.Ordinal) + (detail.Length > 0 ? $" ({detail})" : ""));
        if (state.EndsWith("_Connected", StringComparison.Ordinal)) connected.TrySetResult();
        else if (state.EndsWith("_ClosedByPeer", StringComparison.Ordinal) || state.EndsWith("_ProblemDetectedLocally", StringComparison.Ordinal))
            ended.TrySetResult("the Steam connection closed" + (detail.Length > 0 ? ": " + detail : ""));
    };
    bridge.PacketReceived += packet =>
    {
        long count = Interlocked.Increment(ref packets);
        Interlocked.Add(ref bytes, packet.Payload.Length);
        if (count <= 5) Say($"Host packet {count}: {packet.Payload.Length} bytes, {(packet.Reliable ? "reliable" : "unreliable")}.");
        firstPacket.TrySetResult();
    };
    bridge.Disconnected += () => ended.TrySetResult("the bridge connection ended: " + bridge.LastDisconnectReason);

    string? lobby = settings.GetValueOrDefault("--lobby");
    try
    {
        JsonElement friends = await bridge.ExecuteAsync("friends");
        var rows = friends.EnumerateArray().Select(friend => (
            Name: friend.GetProperty("name").GetString() ?? "",
            SteamId: friend.GetProperty("steamId").GetString() ?? "",
            Lobby: friend.GetProperty("lobbyId").GetString() ?? "0",
            Invited: friend.TryGetProperty("invited", out JsonElement invited) && invited.GetBoolean())).ToList();
        Say(rows.Count == 0 ? "Steam shows no friends playing and no invitations." : "Friends playing and invitations:");
        foreach (var row in rows)
            Say($"  {row.Name}  steamId={row.SteamId}  lobby={(row.Lobby == "0" ? "(not advertised)" : row.Lobby)}{(row.Invited ? "  invitation" : "")}");
        if (lobby == null && settings.GetValueOrDefault("--friend") is { } wanted)
        {
            lobby = rows.Where(row => row.Lobby != "0" && (row.SteamId == wanted || row.Name.Contains(wanted, StringComparison.OrdinalIgnoreCase)))
                .Select(row => row.Lobby).FirstOrDefault();
            if (lobby == null)
            {
                Say($"FAIL: no joinable lobby for \"{wanted}\". Ask them to host a multiplayer game or send an invite, then retry.");
                return 1;
            }
        }
        if (lobby == null)
        {
            Say("Pass --friend <name> or --lobby <ID> to test joining.");
            return 0;
        }
        Say($"Joining lobby {lobby}...");
        JsonElement joined = await bridge.ExecuteAsync("join", lobby);
        Say($"Joined the lobby. Host Steam ID: {joined.GetProperty("ownerId").GetString()}.");
        await bridge.ExecuteAsync("connect", virtualPort: 0, channels: [0]);
        Say("Opening the Steam connection to the host...");
    }
    catch (Exception error) when (error is InvalidOperationException or TimeoutException or ArgumentException)
    {
        Say("FAIL: " + error.Message);
        return 1;
    }
    if (await Task.WhenAny(connected.Task, ended.Task, Task.Delay(TimeSpan.FromSeconds(25))) != connected.Task)
        return Fail("the Steam connection to the host never opened", ended.Task);
    Say("Connected. Waiting for the host's first game message...");
    if (await Task.WhenAny(firstPacket.Task, ended.Task, Task.Delay(TimeSpan.FromSeconds(10))) != firstPacket.Task)
        return Fail("the host never sent its first game message", ended.Task);
    Say($"PASS: the host's first game message arrived. Listening {listen} more seconds without sending game packets.");
    await Task.WhenAny(ended.Task, Task.Delay(TimeSpan.FromSeconds(listen)));
    Say($"Received {Interlocked.Read(ref packets)} host packets ({Interlocked.Read(ref bytes)} bytes)"
        + (ended.Task.IsCompleted ? "; then " + ended.Task.Result : "") + ".");
    try { await bridge.ExecuteAsync("disconnect"); }
    catch (Exception error) when (error is InvalidOperationException or TimeoutException) { }
    return 0;
}

int Fail(string stage, Task<string> ended)
{
    Say("FAIL: " + stage + (ended.IsCompleted ? "; " + ended.Result : "") + ". The server log has the matching Steam lines.");
    return 1;
}

void Say(string text) => Console.WriteLine($"[{clock.Elapsed.TotalSeconds,6:F2}s] {text}");

static string? ComposeSetting(string name)
{
    string path = Path.Combine(".work", "steam-bridge", "compose.env");
    if (!File.Exists(path)) return null;
    string prefix = name + "=";
    return File.ReadLines(path).FirstOrDefault(line => line.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..];
}
