# Plan: Split RimTestBridge into a standalone RimWorld mod (own repo + submodule) with a WebSocket channel

## Context
RimTestBridge's in-game code has no references to Kalyphos, but it only ships *inside* Kalyphos:
- `Kalyphos/Kalyphos.csproj` has a `ProjectReference` to `RimTestBridge.csproj` (Private defaults to true), so `SolarWeb.RimTestBridge.dll` is copied into Kalyphos's Assemblies.
- Kalyphos owns the enable/port settings (`KalyphosSettings.cs` fields plus the `ApplyDiagnostics` bridge block, and the UI in `Kalyphos.cs` ~L49-75), and those settings start it.
- `Kalyphos/Source/TestBridge/KalyphosBridgeCommands.cs` (4,195 lines) has a hard compile-time reference to the bridge.

Goal: any mod can use RimTestBridge as an independent RimWorld mod, both to run automated in-game tests and for live two-way communication from a separate process. Kalyphos keeps its `kalyphos.*` commands through a soft dependency, so players never need the bridge.

Decisions made with the user:
- New repo with **fresh history** (no subtree split), mounted at `RimTestBridge/` as a submodule, like Pneuma.
- Kalyphos uses a **soft dependency via LoadFolders.xml**.
- Add a **WebSocket** channel for real-time traffic.
- The client library is consumed by **source/project reference only** (no NuGet package).

---

## Phase 1: Create the new repo (fresh history)
1. The user creates an empty GitHub repo (e.g. `SolarwebGames/RimTestBridge`).
2. Copy the current `RimTestBridge/` tree (src/, tests/, tools/) into it, restructure it as in Phase 2, then make an initial commit.
3. In DeadOrbit: `git rm -r RimTestBridge`, then `git submodule add <url> RimTestBridge`. The path stays the same, so the `DeadOrbit.sln` entries and the `Kalyphos.CalibrationTests` ProjectReference (`..\..\..\RimTestBridge\src\RimTestBridge.Client\...`) keep working.

Target layout of the new repo (mirrors the Kalyphos `Mod/` convention):
```
RimTestBridge/
  Mod/About/About.xml            packageId SolarWeb.RimTestBridge, depends on brrainz.harmony, 1.7 only
  Mod/About/Preview.png          placeholder
  Mod/Languages/English/Keyed/RimTestBridge.xml
  Mod/1.7/Assemblies/            Release build output (git-ignored)
  src/RimTestBridge/             in-game DLL (public extension API)
  src/RimTestBridge.Client/      pure net10.0 client (HTTP + WebSocket)
  tests/RimTestBridge.Tests/
  tools/rimbridge.ps1
  Directory.Build.props          RimWorldDir / HarmonyDir defaults, overridable by -p: or env
  RimTestBridge.sln, README.md, docs/PROTOCOL.md, LICENSE, .gitignore
```

## Phase 2: Make it a standalone mod
- **csproj** (`src/RimTestBridge/RimTestBridge.csproj`): copy the Kalyphos pattern:
  - Debug builds output to `$(RimWorldDir)Mods\RimTestBridge\1.7\Assemblies\`, with the robocopy `/MIR /XD Assemblies` post-build mirror of `Mod/`.
  - Release builds output to `Mod\1.7\Assemblies\`.
  - Move the `D:\Steam...` defaults into `Directory.Build.props`.
- **New `Core/RimTestBridgeMod.cs` (`Mod`) and `Core/RimTestBridgeSettings.cs` (`ModSettings`)**, holding `enabled`, `port`, and `token` (see security below).
  - Port the settings UI from `Kalyphos/Source/Kalyphos.cs` (the bridgeRect / forced-by-command-line / port buffer block).
  - Port the start/stop logic from `KalyphosSettings.ApplyDiagnostics`.
  - Rename the keys to `SolarWeb_RimTestBridge_*`, moving them from `Kalyphos/Mod/Languages/English/Keyed/General.xml` (L12-15).
- **Startup:** move the command-line check (`-testbridge`, `-testbridge-port=`) out of the `[StaticConstructorOnStartup]` static ctor in `BridgeBootstrap.cs` and into the `Mod` constructor.
  - `/health` then answers while defs are loading, which matches today's behaviour (Kalyphos starts the bridge from its Mod ctor).
  - All assemblies are already loaded at that point, so `DiscoverExtensionProviders()` via `GenTypes.AllTypes` still sees every provider.
  - Drop `[StaticConstructorOnStartup]` from `BridgeBootstrap`.
- Remove `kalyphos.atmosphere.*` from `tests/RimTestBridge.Tests/LiveRimWorldSmokeTests.cs` (L78-81) and replace them with checks on built-in commands.

## Phase 3: Harden the public API for any mod
- **Stable public surface** (document it in README): `IBridgeCommandProvider`, `BridgeCommandRegistry`, `CommandContext`, `IFrameContinuation`, `BridgeCommandException`, `RimWorldCommandContextExtensions` (`RequireMap`/`RequireCell`, already public), plus the new `BridgeEvents` (Phase 4). Mod authors reference `SolarWeb.RimTestBridge.dll` with `Private=false` and put the code that uses the bridge in a LoadFolders-gated assembly; Kalyphos in Phase 5 is the reference example.
- **Versioning:** add `BridgeInfo.ProtocolVersion` (start at 1) and the assembly version to `/health` (`HealthSnapshot` in `BridgeProtocolModels.cs`), and `BridgeHealth` in the client. The client warns or throws if the major protocol version doesn't match.
- **Name collisions:** `BridgeCommandRegistry.Register` (`CommandRegistry.cs`) currently overwrites an existing name silently. Log a warning naming both providers. Document the `modprefix.*` naming convention.
- **Security** (a public mod lets any local process drive the game):
  - In `BridgeServer.HandleClientAsync`, reject requests whose `Host` isn't `127.0.0.1`/`localhost[:port]` (blocks DNS rebinding).
  - Reject any request that carries a browser `Origin` header.
  - Require `Content-Type: application/json` on `POST /rpc`.
  - Optional shared token: setting or `-testbridge-token=`, sent as `Authorization: Bearer`, and also required on the WebSocket upgrade. `RimBridgeClient` and the harness read `RIMBRIDGE_TOKEN`.
- **Harness portability** (`RimWorldProcessHarness.cs`): resolve the exe from `RIMWORLD_EXE`, falling back to a per-OS Steam default instead of a hard-coded `D:\` path. Add an `extraArgs` parameter (e.g. `-savedatafolder=` for isolated test profiles).

## Phase 4: WebSocket real-time channel
**Server** (`src/RimTestBridge/Core/`):
- `BridgeServer`: on `GET /ws` with `Upgrade: websocket`, validate Host/Origin/token and reply 101 with `Sec-WebSocket-Accept` (SHA-1 of key + RFC 6455 GUID). Then call `WebSocket.CreateFromStream(stream, new WebSocketCreationOptions { IsServer = true, KeepAliveInterval = 15s })`. Skip the 15 s Receive/Send timeouts on this path; the connection stays open.
  - **Check first** that `System.Net.WebSockets.dll` is in the game's CoreCLR runtime folder next to `RimWorld.exe`. If it isn't, write a minimal RFC 6455 framer in `Core/WebSocketFraming.cs` (text, ping/pong, close; no extensions or fragmentation on send).
- New `BridgeSocketSession`: one receive loop plus **one send loop** that drains a bounded per-connection `Channel<string>` (single writer per socket). When the channel is full, drop the oldest events and emit a `{"type":"dropped","count":n}` marker. The main thread never blocks on a slow client.
- New `BridgeEventHub` (fan-out to sessions by topic) and a public static `BridgeEvents.Publish(string topic, object payload)` so any mod can push its own events.
  - Built-in sources: `LogCaptureBuffer` append → `logs`; `BridgeWatch` record → `watch`; `BridgeBootstrap.OnMainThreadUpdate` → `state` (sent only when the health snapshot changes: scene / programState / paused / map count / long event) and `tick` (throttled to the subscriber's `tickInterval`).
- `BridgeServer.Stop` closes every session with 1001 Going Away.

**Message protocol** (JSON text frames, documented in `docs/PROTOCOL.md`):
- Client → server:
  - `{"type":"rpc","id","command","params","timeoutMs","includeLogs"}`: routed through the existing `MainThreadDispatcher.EnqueueAsync`, and several can be in flight at once.
  - `{"type":"subscribe","topics":[...],"logLevel","tickInterval"}` and `{"type":"unsubscribe",...}`.
- Server → client:
  - `{"type":"rpcResult","id",...RpcResponse fields}`
  - `{"type":"event","topic","seq","ticksGame","data"}`
  - `{"type":"dropped",...}` and `{"type":"error",...}`

**Client** (`src/RimTestBridge.Client/`):
- New `RimBridgeSocket` (wraps `ClientWebSocket`):
  - `ConnectAsync`
  - `InvokeAsync`/`InvokeAsync<T>`, which match responses by `id` through `ConcurrentDictionary<string, TaskCompletionSource>`
  - `SubscribeAsync(topics)`
  - `IAsyncEnumerable<BridgeEvent> ReadEventsAsync(ct)`
- Add `RimWorldProcessHarness.OpenSocketAsync()`.
- `tools/rimbridge.ps1`: new `stream -Topics logs,watch` action, using `System.Net.WebSockets.ClientWebSocket`.

## Phase 5: Kalyphos soft dependency
- New project `Kalyphos/TestBridge/Kalyphos.TestBridge.csproj` (AssemblyName `SolarWeb.Kalyphos.TestBridge`). Move `Kalyphos/Source/TestBridge/KalyphosBridgeCommands.cs` into it.
  - It references Kalyphos, Pneuma and RimTestBridge (all `Private=false`), Stratum, and the game DLLs.
  - Debug output goes to `$(RimWorldDir)Mods\Kalyphos\TestBridge\1.7\Assemblies\`; Release output to `Mod\TestBridge\1.7\Assemblies\`.
- Add `[assembly: InternalsVisibleTo("SolarWeb.Kalyphos.TestBridge")]` in Kalyphos (`GenerateAssemblyInfo` is false, so add `Source/AssemblyInfo.cs`) to cover any of the ~29 `internal` members the commands touch.
- New `Kalyphos/Mod/LoadFolders.xml`. List the default folders explicitly, because the file replaces the default loading:
  ```xml
  <loadFolders><v1.7>
    <li>/</li><li>1.7</li>
    <li IfModActive="SolarWeb.RimTestBridge">TestBridge/1.7</li>
  </v1.7></loadFolders>
  ```
  Add a placeholder `Mod/TestBridge/1.7/` (with `.gitkeep`) so the robocopy `/MIR` deploy doesn't purge the deployed folder.
- Strip the bridge from Kalyphos:
  - Remove the `RimTestBridge` ProjectReference from `Kalyphos.csproj` and add `TestBridge\**` to `DefaultItemExcludes`.
  - In `KalyphosSettings.cs`, remove `enableTestBridge`/`testBridgePort`, their Scribe lines, the `BridgeBootstrap` block in `ApplyDiagnostics`, and the `using`. Stale keys left in existing config files are ignored harmlessly.
  - Remove the bridge UI block and `testBridgePortBuffer` from `Kalyphos.cs`.
  - Delete the four keys from `General.xml`.
- `Kalyphos/Tests/Kalyphos.CalibrationTests/CalibrationRigHelper.cs` `GlobalSetUp`: after connecting, check `/commands` for `kalyphos.*` and fail fast with "enable RimTestBridge + Kalyphos in the mod list" if they're missing.

## Phase 6: DeadOrbit wiring and docs
- `.gitmodules`: add the RimTestBridge entry. `DeadOrbit.sln`: keep the three RimTestBridge projects (same paths) and add `Kalyphos.TestBridge`.
- Move `Docs/RimTestBridge.md` into the new repo's README. Replace it in DeadOrbit with a short page: a pointer to the submodule, the `kalyphos.*` command list, and the soft-dependency setup.

## Verification
1. Build: `dotnet build DeadOrbit.sln -p:RimWorldDir=... -p:HarmonyDir=...` (Windows with the game installed). Also build the new repo standalone (`RimTestBridge/RimTestBridge.sln`) to confirm it has no references to DeadOrbit.
2. Unit tests: `dotnet test RimTestBridge/tests/RimTestBridge.Tests --filter "Category!=LiveRimWorld"`. Add tests for:
   - the WS accept-key computation
   - WS envelope (de)serialization
   - event hub drop-oldest behaviour
   - Host/Origin/Content-Type/token rejection, using a `BridgeServer` on an ephemeral port with a stub dispatcher
3. Live, with Harmony + RimTestBridge + Kalyphos enabled:
   - Launch with `rimbridge.ps1 launch -QuickTest`.
   - `rimbridge.ps1 commands` lists both built-in and `kalyphos.*` commands, and `/health` reports `protocolVersion`.
   - `rimbridge.ps1 stream -Topics logs,state`, then trigger an error via `debug.invokeAction`. Log and state events arrive live.
   - Run `LiveRimWorldSmokeTests` and the full `Kalyphos.CalibrationTests`.
4. Kalyphos without RimTestBridge: the log has no errors or TypeLoad exceptions, Mod Settings has no bridge toggle, and Kalyphos plays normally.
5. RimTestBridge alone (no Kalyphos): it loads, has its own settings page, and the setting and the `-testbridge` flag both start and stop the server.
