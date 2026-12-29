# Pyre P2P Lockstep Mod — Engine Architecture & Hook Map

Verified directly against `sandbox/peer-a/x64/Pyre.exe`, `sandbox/peer-a/x64/Engine.dll`, `ref/PyreExeDecompiled/`, `ref/EngineDecompiled/`, and `ref/Content/Scripts/`.

---

## 1. Binary & Runtime Metadata

| Binary | PE Kind / Arch | .NET Runtime / TFM | Version | Role |
|---|---|---|---|---|
| `Pyre.exe` | `ILOnly, PE32Plus` (`AMD64` / x64) | `v4.0.30319` / `.NETFramework,Version=v4.5` | `1.0.0.0` | Windows entry point (`Game.Windows.Program`), SDL2 window/event pump, OpenGL render thread, Steam wrapper |
| `Engine.dll` | `ILOnly, PE32Plus` (`AMD64` / x64) | `v4.0.30319` / `.NETFramework,Version=v4.5` | `1.0.0.0` | Core game engine (`GSGE.*`), `App`, `World`, `ScreenManager`, `PlayerManager`, `UnitManager`, `ScriptManager`, `Deterministic` |
| `MonoGame.Framework.Windows.dll` | `ILOnly, PE32Plus` (`AMD64` / x64) | `v4.0.30319` | `2.0.0.0` | XNA math/input/graphics types (`Vector2`, `Keys`, `GamePadState`, etc.) |
| `NLua.dll` | `ILOnly` (AnyCPU) | `v4.0.30319` | `1.1.0.0` | Managed Lua binding (`NLua.Lua`, `LuaTable`, `LuaFunction`) |
| `KeraLua.dll` + `lua52.dll` | Managed P/Invoke + native x64 | `v4.0.30319` / Lua 5.2 | — | Native Lua 5.2 VM backing `NLua` |
| `SDL2.dll` + `OpenTK.dll` | Native x64 + Managed | — | — | Windowing, input events, OpenGL context |

> **Compatibility note**: Pyre targets `.NET Framework 4.5` (`x64`) on CLR `v4.0.30319`. On Windows 10/11, the installed in-place CLR 4.x runtime (4.8) loads `net45`–`net48` x64 assemblies in the same process. `Lib.Harmony` 2.3.6 ships `net452`/`net472`/`net48` builds (compatible with CLR 4.x).

---

## 2. Main Game Loop & Timestep Behavior

Pyre does **not** use XNA/MonoGame's `Game.Run()` or `Update(GameTime)`. Instead, `Game.Windows.Program.Main` runs a custom SDL2 loop using `SDL_GetPerformanceCounter()` and feeds `float elapsedSeconds` into `GSGE.App.UpdateAndDraw(float)`.

### Call Chain
1. `Game.Windows.Program.Main(string[] args)` (`ref/PyreExeDecompiled/Game.Windows/Program.cs:493–654`)
   - Measures wall-clock `elapsedSeconds` via `SDL.SDL_GetPerformanceCounter()`.
   - Polls `SDL.SDL_PollEvent` (keyboard, mouse wheel, controller add/remove, window focus/minimize/move).
   - Calls `PlatformNetwork.Update()`, `SteamWrapper.SteamWrapper_RunCallbacks()`, `SDL2_GamePad.Update()`.
   - Calls `app.UpdateAndDraw(elapsedSeconds)`.
2. `public void GSGE.App.UpdateAndDraw(float elapsedSeconds)` (`ref/EngineDecompiled/GSGE/App.cs:294–349`)
   - **Cadence**: Once per host render/poll iteration.
   - **Fixed vs. Variable Timestep**:
     - `App.IsFixedTimeStep` defaults to `true` (`!ConfigOptions.NoFixedStep`, where `NoFixedStep` defaults to `false`).
     - `App.TargetElapsedTime` defaults to `TimeSpan.FromTicks(166666L)` (`0.0166666s`, ~60 Hz), clamped by `MaxElapsedSeconds = 1f / 12f`.
     - **CRITICAL DETERMINISM QUIRK (`App.cs:308–314`)**: Even when `IsFixedTimeStep == true`, if `_accum < num * 0.96f` AND `RenderCommands.IsEmpty && _accum > num * 0.1f`, Pyre overrides `num = _accum * 1.01f` and invokes `Update(num)` with a **variable** delta! Phase 1 lockstep **must** intercept `App.UpdateAndDraw` / `App.Update` so gameplay always steps with a bit-identical constant `dt` (`1f / 60f` or `(float)TargetElapsedTime.TotalSeconds`).
3. `private void GSGE.App.Update(float elapsedSeconds)` (`ref/EngineDecompiled/GSGE/App.cs:364–411`)
   - **Cadence**: Once per simulation step (0..5 times per `UpdateAndDraw` depending on `_accum`).
   - Calls `PlatformNetwork.Update()`, `NetworkManager.Update()`, checks `IsActive` transition -> `AudioManager.OnAppActiveChange(isActive)`, then calls `ScreenManager.Update(elapsedSeconds)`.
4. `public void GSGE.ScreenManager.Update(float elapsedSeconds)` -> `private void GSGE.ScreenManager.updateInternal(float elapsedSeconds)` (`ref/EngineDecompiled/GSGE/ScreenManager.cs:406–467`)
   - **Cadence**: Once per simulation step (skipped if `!Game.IsActive && ConfigOptions.RequireFocusToUpdate`).
   - Calls `PlayerManager.HandleInput(elapsedSeconds)`.
   - Updates every active `GameScreen` (including `GameplayScreen` and `InGameUI`) and dispatches screen input.
   - Increments `ScreenManager.ElapsedTime += elapsedSeconds` and `ScreenManager.Frame++`.
   - **Note**: Calls `RandomMath.RandomInt(screensToUpdate.Count)` at line 417 (used only for debug fast-forward focus selection).
5. `public override void GSGE.Code.GUI.GameplayScreen.Update(float elapsedSeconds, bool otherScreenHasFocus, bool coveredByOtherScreen)` (`ref/EngineDecompiled/GSGE.Code.GUI/GameplayScreen.cs:39–55`)
   - Handles pending `World.IsBeginRequested` -> `World.begin()`.
   - When `World.isInProgress()` (`m_frame > 0`), calls `World.Update(elapsedSeconds)`.
6. `public static World.Status GSGE.World.Update(float elapsedSeconds)` (`ref/EngineDecompiled/GSGE/World.cs:765–835`)
   - **Cadence**: Once per simulation step while a map is loaded (`World.isInProgress()`).
   - Multiplies `elapsedSeconds *= SpeedModifier`.
   - When `m_running && !isPaused()`:
     - Advances `World.ElapsedTime += elapsedSeconds` and `m_frame++`.
     - Updates `PlayerManager.Update`, all `ThingManager`s (`UnitManager`, `ProjectileManager`, `ObstacleManager`, `MapAreaManager`, `DamageFieldManager`, `VisualFxManager`, `DecalManager`), all 13 `ThingSystem`s (including `PhysicsSystem`, `LifeSystem`, `TranslateSystem`, `MagnetismSystem`, `VacuumSystem`, `MeteringSystem`), `AnimationManager.World`, `UpdateGameEvents()`, `Camera.update`, `ScriptManager.Update(elapsedSeconds)` (Lua VM!), `FlyerComponent`, `GlobalEffectManager`, `UseableManager`.
7. `GSGE.InGameUI.Update(float elapsedSeconds, bool otherScreenHasFocus, bool coveredByOtherScreen)` (`ref/EngineDecompiled/GSGE/InGameUI.cs:960–1065`)
   - **Important**: Runs inside `ScreenManager.updateInternal` alongside `GameplayScreen.Update`, and **decrements exile `RespawnTimer` values in Lua (`TeamACharacters`/`TeamBCharacters`)** by `elapsedSeconds * World.SpeedModifier`!

---

## 3. Window-Focus Pause / Throttle Checks

| Location | Exact Symbol | Behavior on Focus Loss |
|---|---|---|
| `ref/PyreExeDecompiled/Game.Windows/Program.cs:541–553` | `Game.Windows.Program.Main(string[])` | `SDL_WINDOWEVENT_FOCUS_LOST` sets `app.IsActive = false`; `SDL_WINDOWEVENT_FOCUS_GAINED` sets `app.IsActive = true`. `SDL_WINDOWEVENT_MINIMIZED` sets local `flag3 = true` which causes `Thread.Sleep(10); continue;` (skips `UpdateAndDraw` while minimized; `SDL_VIDEO_MINIMIZE_ON_FOCUS_LOSS` is already `"0"`). |
| `ref/EngineDecompiled/GSGE/ScreenManager.cs:409` | `private void GSGE.ScreenManager.updateInternal(float elapsedSeconds)` | `if (!Game.IsActive && ConfigOptions.RequireFocusToUpdate) return;` — **freezes all simulation, input, and `World.Update` when unfocused**. |
| `ref/EngineDecompiled/GSGE/App.cs:383–388` | `private void GSGE.App.Update(float elapsedSeconds)` | Detects `IsActive != _wasActive` and calls `AudioManager.OnAppActiveChange(isActive)`. |
| `ref/EngineDecompiled/GSGE/AudioManager.cs:1249` | `public static void GSGE.AudioManager.OnAppActiveChange(bool isActive)` | Pauses/resumes FMOD channels when `ConfigOptions.RequireFocusToUpdate == true`. |
| `ref/EngineDecompiled/GSGE/ConfigOptions.cs:111–112` | `public static bool GSGE.ConfigOptions.RequireFocusToUpdate { get; private set; }` | `[DefaultValue(true)]`. Reset back to `true` on every `App.Reset()` via `ConfigOptions.Defaults()`. |

### Phase 0 Unfocused-Window Bypass Hooks (Confirmed)
- `HarmonyPrefix` on `GSGE.App.set_IsActive(bool value)` (`System.Void`, event-driven on SDL focus events): forces `value = true`.
- `HarmonyPrefix` on `GSGE.App.get_IsActive()` (`System.Boolean`, per-tick): sets `__result = true; return false;`.
- `HarmonyPrefix` on `GSGE.ConfigOptions.get_RequireFocusToUpdate()` (`System.Boolean`, per-tick): sets `__result = false; return false;` (immune to `App.Reset()` restoring defaults).

---

## 4. Local Versus Input Polling (Player 1 & Player 2)

### Setup & Controller Assignment
- `GSGE.Code.GUI.LocalMPScreen.Confirm()` (`LocalMPScreen.cs:697–705`) sets `ConfigOptions.LocalMPReady = true` and invokes `GSGE.Code.Players.PlayerManager.CheckLocalMPInputSetup()`.
- `PlayerManager.Players` is `public static Player[2]` (`Players[0]` = Team A / `PlayerIndex == 1`; `Players[1]` = Team B / `PlayerIndex == 2`).
- `PlayerManager.Inputs` is `public static InputHandler[5]`, indexed by `(int)player.ControllerIndex` (`ControllerIndex.One` .. `ControllerIndex.Four`, `None`).
- `InputHandler.MouseControllerIndex` selects which `ControllerIndex` polls keyboard + mouse; other controller indices poll gamepads only.

### Per-Tick Polling & Dispatch
- **Entry point**: `public static void GSGE.Code.Players.PlayerManager.HandleInput(float elapsedSeconds)` (`ref/EngineDecompiled/GSGE.Code.Players/PlayerManager.cs:109–271`)
  - **Cadence**: Once per simulation tick at the start of `ScreenManager.updateInternal(float)`.
  - **Calls Lua VM?**: Yes, via `ScriptManager.HandleInput(inputHandler, player)` (fires `OnControlPressed` / `OnKeyPressed` triggers).
  - **Flow**:
    1. For each `Players[i]` (`i = 0, 1`): calls `Inputs[(int)player.ControllerIndex].HandleInput(elapsedSeconds)`.
       - `InputHandler.HandleInput(float)` (`InputHandler.cs:45–71`) polls `_keyboardHandler.Handle()`, `_mouseHandler.HandleMouse()`, `HandleCursor(elapsedSeconds)`, `_gamePadHandler.Handle(ControllerIndex)` and computes:
         - `public RemappableControlState[] State` (length `Controls.Scheme.Count`)
         - `public Vector2 LeftStickLocation`
         - `public Cursor Cursor` (`Cursor.Location`)
         - `public bool UsingDirectControl`, `public bool UsingMouse`
    2. (Dormant built-in netcode path when `Client.State == ClientState.Active` — unused in Local Versus.)
    3. Local dispatch loop (`PlayerManager.cs:256–270`): for each `Players[0..1]`, calls:
       - `player.HandleInput(elapsedSeconds, inputHandler)` -> `PlayerUnit.HandleInput(elapsedSeconds, inputHandler)` -> `PlayerUnitInput.HandleInput(...)` (also calls `PlayerAI.CreateInput` if `ShouldUsePlayerAI()` is true)
       - `ScriptManager.HandleInput(inputHandler, player)`
       - `Debug.HandleInput(inputHandler)`
- **Phase 1 Input Injection Reference**: `GSGE.Code.Network.InputState` (`InputState.cs`) and `GSGE.Code.Network.Server.ApplyInputState(InputState state, InputHandler handler)` (`Server.cs:357–368`) confirm the exact `InputHandler` fields (`State[]`, `Cursor.Location`, `LeftStickLocation`, `UsingDirectControl`, `UsingMouse`) needed to deterministically replace raw hardware input with lockstep-buffered inputs for both P1 and P2.

---

## 5. Match / Arena State Container

| State Element | Primary C# Accessor | Exact Types / Fields | Lua Mirror (`ScriptManager.LuaInterface`) |
|---|---|---|---|
| **6 Exiles** | `GSGE.Code.Things.UnitManager.GetPlayerControlled()` (also `World.GetActiveMapThingGroup("TeamA")` / `"TeamB"`, `UnitManager.Get(int id)`) | `List<PlayerUnit>` (6 units in a 3v3 Rite: `unit.Data.PlayerUnitData.PlayerIndex` is `1` for Team A, `2` for Team B). Per unit: `Id` (`int`), `Location` / `getLocation()` (`Vector2`), `getZLocation()` (`float`), `Physics.Velocity` (`Vector2`), `Physics.UpwardVelocity` (`float`), `Angle` (`float`), `Stamina` (`float`), `isAlive()` (`bool`), `AttachedLua` (`LuaTable`). | `TeamAObjectIds`, `TeamBObjectIds`, `CharacterCache[objectId]` (`MatchScripts.lua:217–228`) |
| **Orb** | `GSGE.Ball.Get()` (`World.GetActiveMapThingGroup("Token")`) | `GSGE.Code.Things.Thing` (or `null` when not in a match). Fields: `Id` (`int`), `Location` / `getLocation()` (`Vector2`), `getZLocation()` (`float`), `Physics.Velocity` (`Vector2`), `Physics.UpwardVelocity` (`float`), `AttachedTo` (`Thing`, carrier or `null`). | `ballId`, `BallCarrierId` (`MatchScripts.lua:240, 2413`) |
| **Pyre HPs** | Via `ScriptManager.LuaInterface.GetTable("TeamA")` / `GetTable("TeamB")` | `TeamA["PyreHealth"]`, `TeamA["PyreMaxHealth"]`, `TeamB["PyreHealth"]`, `TeamB["PyreMaxHealth"]` (`double`/numeric Lua values). | `TeamA.PyreHealth`, `TeamB.PyreHealth` (`MatchScripts.lua:4145–4440`) |
| **Banish / Respawn Timers** | `unit.AttachedLua["RespawnTimer"]` and `App.GetScreenManager().GetInGameUI().TeamACharacters` / `TeamBCharacters` | `float` / `double` (`<= 0` alive, `> 0` banished countdown, `999999` sacrificed). Decremented every tick inside `GSGE.InGameUI.Update` by `elapsedSeconds * World.SpeedModifier`. | `character.RespawnTimer` (`MatchScripts.lua:2499–3407`) |
| **Active Timers & Clocks** | `GSGE.World.ElapsedTime`, `GSGE.World.getFrame()`, `GSGE.World.SpeedModifier`, `GSGE.ScreenManager.ElapsedTime`, `GSGE.ScreenManager.Frame`, `GSGE.ScriptManager.getTimerValue(string)` (`private static Dictionary<string, ScriptManager.Timer> m_timers`) | `float` / `double` / `int`. Delayed C# events live in `World.m_gameEvents` and `ScriptManager.s_toFire`. | `_worldTime`, `_screenTime`, `_threads` coroutine wake table (`Main.lua:11–13, 395–415`) |

---

## 6. Embedded Lua VM Wrapper & Gameplay RNG Entry Points

### Embedded Lua VM (`GSGE.ScriptManager`)
- **Instance**: `public static NLua.Lua GSGE.ScriptManager.LuaInterface` (`ref/EngineDecompiled/GSGE/ScriptManager.cs:88`).
- **Initialization**: `private static void GSGE.ScriptManager.InitLua()` (`ScriptManager.cs:544–645`) creates `new NLua.Lua()`, registers all `Script.Trigger` and `ScriptAction.Action` callbacks, hooks RNG functions, loads `Main.lua`, and caches `s_luaUpdate` (`update`), `s_luaNotify` (`notify`), and `RunScript` (`dispatch`).
- **Per-Tick Step**: `public static void GSGE.ScriptManager.Update(float elapsedSeconds)` (`ScriptManager.cs:166–284`)
  - Runs `LuaInterface.DoGC(ConfigOptions.LuaGCStepSize)`.
  - Ticks `m_timers` while `!World.isPaused() && World.isRunning()`.
  - Executes due `s_toFire` delayed script actions against `World.isTimePast(item.FireTime)`.
  - Calls `s_luaUpdate.Call(World.ElapsedTime, ScreenManager.ElapsedTime)` which resumes waiting Lua coroutines in `_threads` (`Main.lua:395–415`).
  - **Determinism note for Phase 1**: `Main.lua:400` iterates `for k,v in pairs(_threads)` and `MatchScripts.lua` uses `pairs(...)` extensively; these must be audited in Phase 1.

### Gameplay RNG Entry Points
1. **`GSGE.Deterministic`** (`ref/EngineDecompiled/GSGE/Deterministic.cs`) — **Primary gameplay PRNG (C# + Lua)**:
   - Backed by `[ThreadStatic] private static System.Random _random`.
   - Seeded via `public static void GSGE.Deterministic.RandomSeed(int seed)`.
   - **Non-deterministic default seeding**: `App` constructor (`App.cs:537–539`) calls `Deterministic.RandomSeed(Environment.TickCount)`, and `World.Init` (`World.cs:370`) sets `World.NextRandomSeed = Environment.TickCount`.
   - **Lua integration (already routed!)**: `ScriptManager.InitLua()` (`ScriptManager.cs:618–626`) registers `Deterministic.RandomDouble(int)` as `random`, `Deterministic.RandomInt(int, int, byte)` as `randomint`, and executes:
     ```lua
     math.random = function( a, b ) if a and b then return randomint(a,b,23) elseif a then return randomint(1,a,24) else return random(25) end end
     ```
   - No scripts in `ref/Content/Scripts/*.lua` call `math.randomseed`, `os.time`, or `os.clock`.
   - Used across gameplay C#: `World.activateMapThings`, `ScriptAction`, `ScriptArgs`, `ScriptManager`, `GunWeapon`, `Projectile`, `LobProjectile`, `DamageOverTime`, `Effect`, `SpeechComponent`.
2. **`GSGE.RandomMath`** (`ref/EngineDecompiled/GSGE/RandomMath.cs`) — **Secondary unseeded PRNG**:
   - Backed by `[ThreadStatic] private static System.Random _random` (no seed method!).
   - Call sites: `GSGE.Functions` (shuffle helpers), `GSGE.ScreenManager.updateInternal:417` (`RandomMath.RandomInt(screensToUpdate.Count)`), `GSGE.Rendering.FlyerComponent:77`, `GSGE.Code.Rendering.SpriteBatchStatsComponent:130`.
   - In Phase 1, route `RandomMath` to the shared deterministic PRNG or verify no gameplay path touches it.
3. **Wall-clock leak to audit in Phase 1**: `ScriptAction.cs:5637` exposes `PlatformService.GetWallClockTime()` to Lua scripts.

---

## 7. Multi-Instance Isolation Notes (Local Sandboxes)

When running two Pyre instances simultaneously (`sandbox/peer-a` and `sandbox/peer-b`):
- `Program.Main` sets `Directory.SetCurrentDirectory(Path.GetFullPath("..\\"))`, so each sandbox uses its own root for `DebugLog.txt` (`ConfigOptions.DebugLog`).
- `PCSaveDevice` defaults `RootDirectory` to `%USERPROFILE%\Documents\Saved Games\Pyre` (`SDL2_Service.UserDataPath()`), which **would collide** across simultaneous peers! Passing Pyre's built-in `-UserDataPath=<peer-specific-dir>` flag overrides `SDL2_Service.UserDataPathOverride` and prevents save/profile file-lock collisions.
- **Shared Content Package File-Lock Bug (`WindowsFile.cs:30`)**: `sandbox/peer-a/Content` and `sandbox/peer-b/Content` are junctions to the same Steam `Content` directory. `Game.Windows.WindowsFile.Internal_CreateStream(string, PlatformFile.FileType)` opens `FileType.Package` streams with `FileShare.None` (exclusive lock), causing the second peer to throw `IOException` during concurrent `.pkg` reads (`ScreenManager.LoadContent` -> `AssetManager.LoadPackage("Launch")`). Patching `WindowsFile.Internal_CreateStream` to use `FileShare.ReadWrite | FileShare.Delete` resolves concurrent loading cleanly without copying gigabytes of assets.
- `ConfigOptionsSet` accepts `-windowed`, `-x=<width>`, `-y=<height>`, `-WindowX=<x>`, `-WindowY=<y>`, `-log=<file>` directly on the command line.

---

## 8. Confirmed Phase 0 Harmony Hook Registry

| Hook Purpose | Target Method Signature | Patch Type | Cadence | Calls Lua / RNG / Wall-Clock? |
|---|---|---|---|---|
| Unfocused bypass (setter) | `public void GSGE.App.set_IsActive(bool value)` | `HarmonyPrefix` | Event-driven (`SDL_WINDOWEVENT`) | No |
| Unfocused bypass (getter) | `public bool GSGE.App.get_IsActive()` | `HarmonyPrefix` | Per-tick (`App.Update`, `ScreenManager.updateInternal`) | No |
| Unfocused bypass (config) | `public static bool GSGE.ConfigOptions.get_RequireFocusToUpdate()` | `HarmonyPrefix` | Per-tick (`ScreenManager.updateInternal`, `AudioManager.OnAppActiveChange`) | No |
| Shared `.pkg` read fix | `protected override Stream Game.Windows.WindowsFile.Internal_CreateStream(string filename, PlatformFile.FileType fileType)` | `HarmonyPrefix` | Event-driven (asset/package loads) | No |
| Main simulation tick logger | `private void GSGE.ScreenManager.updateInternal(float elapsedSeconds)` | `HarmonyPostfix` | Per fixed simulation tick (~60 Hz) | Indirectly calls `World.Update` -> `ScriptManager.Update` (Lua VM) and `RandomMath.RandomInt` |

---

## 9. Confirmed Phase 1 Lockstep & Determinism Hook Registry

| Hook Purpose | Target Method Signature | Patch Type | Cadence | Calls Lua / RNG / Wall-Clock? |
|---|---|---|---|---|
| Match-start barrier & clock reset | `public static void GSGE.World.BeginWorld()` | `HarmonyPrefix` | Once per map load | Resets `ScreenManager.Frame/ElapsedTime`, `World.ElapsedTime`, Lua `_worldTime`/`_screenTime`, and seeds PRNG before `OnAnyLoad` |
| Activate lockstep stepping | `public static void GSGE.World.start()` | `HarmonyPostfix` | Once per map load | No |
| Fixed `1/60s` step + input gate | `public void GSGE.App.UpdateAndDraw(float elapsedSeconds)` | `HarmonyPrefix` | Per host loop iteration | Eliminates variable short-step branch (`App.cs:308–314`), gates each tick on P1+P2 inputs, ensures `World.StartPreDraw()` before `Draw()` after mid-frame stalls |
| Deterministic P1/P2 input injection | `public static void GSGE.Code.Players.PlayerManager.HandleInput(float elapsedSeconds)` | `HarmonyPrefix` | Per fixed tick (~60 Hz) | Calls `Player.HandleInput` & `ScriptManager.HandleInput` using lockstepped `TickInput`s |
| Gameplay PRNG hijack | `private static Random GSGE.Deterministic.get_random()` | `HarmonyPrefix` | Per RNG draw | Routes gameplay calls to `DeterministicRandom.Shared` and cosmetic calls (`CosmeticRngScope.IsActive`) to `DeterministicRandom.Visual` |
| Lock gameplay PRNG seed | `public static void GSGE.Deterministic.RandomSeed(int seed)` | `HarmonyPrefix` | Startup / match init | Ignores non-deterministic `Environment.TickCount` reseeds once lockstep seed is locked |
| Secondary PRNG isolation | `private static Random GSGE.RandomMath.get_random()` | `HarmonyPrefix` | Per visual/screen RNG draw | Routes `RandomMath` to `DeterministicRandom.Visual` |
| Cosmetic VFX RNG isolation | `AnimationManager.Update/CreateCustom`, `Animation.Init/SetupDuration/InitColor/UpdateVfx/Loop/SetRandomAttachOffset`, `BookAnimation.setFrames/chooseRandomFrame`, `SlideAnimation.slideStart`, `SkeletonAnimation.InitSkeleton`, `VisualFxManager.Update`, `FlyerComponent.Update`, `RainComponent.Update`, `Particle.Update/randomIsometricAngle`, `Camera.update/shake/updateShake`, `Unit.SetNextFidgetTime`, `OffsetHelper.init/pickAngle`, `SpeechComponent.PlayWithChance`, `GUIComponent.randomizeWobbleShift`, `MenuScreen.GetRandomUseableComponent`, `Dissolver..ctor` | `HarmonyPrefix` + `HarmonyFinalizer` | Per VFX/anim/camera call | Increments/decrements `[ThreadStatic]` `CosmeticRngScope` depth |
| Lua deterministic `pairs()` & `math.randomseed` | `private static void GSGE.ScriptManager.InitLua()` | `HarmonyPostfix` | Once per Lua VM init | Wraps global Lua `pairs()` in sorted-key order (with `ipairs` fast-path for pure arrays) and disables non-deterministic `math.randomseed` |

---

## 10. Phase 2 — Serverless STUN Transport, Invite Token & Hole-Punching

- **Transport Abstraction**: All networking stays behind `INetTransport` (`LocalUdpTransport` for Phase 1 loopback; `StunUdpTransport` for Phase 2 STUN/hole-punching and direct VPN override).
- **STUN Client (`StunClient.cs`)**: Pure managed C# RFC 5389/8489 Binding Request/Response codec supporting `XOR-MAPPED-ADDRESS` (`0x0020`/`0x8020`) with `MAPPED-ADDRESS` (`0x0001`) fallback for IPv4 & IPv6, querying `stun.l.google.com:19302` → `stun.cloudflare.com:3478` → `stun.stunprotocol.org:3478` on the exact game UDP socket, with 15-second NAT keepalives while waiting/punching.
- **Invite Token (`InviteToken.cs`)**: Compact RFC 4648 Base32 string (`PYRE-XXXX-...`, 43 chars for Public IPv4 + LAN IPv4, 19 bytes binary) packing `(version|flags)`, 32-bit `sessionId`, Public IPv4:Port, LAN IPv4:Port, optional IPv6:Port, and trailing CRC-16/CCITT-FALSE checksum.
- **Hole-Punching (`PunchCodec.cs` / `StunUdpTransport.cs`)**: Fires 13-byte `Punch` datagrams (`PacketType 10/11`, authenticating both `senderSessionId` and `targetSessionId`) every 200 ms up to 60 s simultaneously to Public, LAN, and optional IPv6 candidates, locks onto the first replying endpoint (supporting peer-reflexive candidates), resolves P1/P2 deterministically (explicit CLI role → Host/Join flag → `sessionId` tie-break), and hands off seamlessly to the Phase 1 lockstep handshake on the same socket. Supports `--direct <ip:port>` to bypass STUN on ZeroTier/Tailscale/Radmin VPNs.

---

## 11. Phase 3 — UI Recon, Menu Injection, Pure-C# Overlay & Versus Handoff

Verified directly against `ref/EngineDecompiled/GSGE.Code.GUI/PauseScreen.cs`, `MenuScreen.cs`, `LocalMPScreen.cs`, `RosterScreen.cs`, `LoadScreen.cs`, `CursorManager.cs`, `ref/EngineDecompiled/GSGE/DrawManager.cs`, `Fonts.cs`, `ScreenManager.cs`, `Resolution.cs`, `ComponentData.cs`, `ref/Content/Game/GUI/MainMenuScreen.xml`, and `ref/Content/Scripts/UIScripts.lua`.

### 11.1 Main Menu Screen & Versus Button Layout
- **Actual Main Menu Class**: Pyre's boot Main Menu is **`GSGE.Code.GUI.PauseScreen`** constructed with `styleXML = "MainMenuScreen"` (opened by `Campaign.lua:165` and `MatchScripts.lua:414`). `MainMenuScreen.cs` is an unused abstract base.
- **Constructor**: `public PauseScreen(ScreenManager screenManager, ControllerIndex pausingPlayer, string styleXML = "PauseScreen")`.
  - Instantiates `LocalMPButton` (`LocalMPButton.OnActivated = OpenLocalMPScreen`), hidden `ArcadeButton`, `CampaignButton`, `SettingsButton`, `AboutUsButton`, `ExitButton`, `CampaignInfo`, `LocalMPInfo`, and calls `Load("Content\\Game\\GUI\\" + styleXML + ".xml")`.
- **`MainMenuScreen.xml` Vertical Stack (`X = 960`)**:
  - `CampaignButton` (`Y = 430`), `LocalMPButton` (`Y = 520`), `SettingsButton` (`Y = 610`), `AboutUsButton` (`Y = 700`), `ExitButton` (`Y = 790`), `MoveHintText` (`Y = 975`).
  - `CampaignInfo` attaches at `OffsetX = -170` from `CampaignButton`; `LocalMPInfo` attaches at `OffsetX = -150` from `LocalMPButton`.
- **Cloning & Injection Strategy (`MenuPatch.cs`)**:
  - `HarmonyPostfix` on `PauseScreen` constructor when `styleXML == "MainMenuScreen"`:
  - Clone `LocalMPButton.Data` via `ComponentData.Copy`, clear `AttachTo`/`HelpTextId`/`DisplayNameId`, set `Name = "OnlineP2PButton"`, instantiate `new GUIComponentButton(__instance)`, initialize with `ComponentData.setupComponent(...)`, set label `"Online P2P PvP"` via `setText(...)`, bind `OnActivated` to open `LobbyOverlay`, re-space the 6 visible menu buttons cleanly (`Y = 420, 500, 580, 660, 740, 820`, keeping `CampaignInfo` and `LocalMPInfo` aligned), and insert into `MenuScreen.m_components` directly after `LocalMPButton`.

### 11.2 Local Versus & Exile Draft Entry Flow
1. `PauseScreen.OpenLocalMPScreen()` → `ScreenManager.AddScreen("LocalMPScreen")`.
2. **`LocalMPScreen.Update` Gamepad Gate (`LocalMPScreen.cs:701–720`)**: Disables `ConfirmButton` (`"LocalMP_Start_NoPlayer2_PC"`) when `LocalMPHumanTeamA && LocalMPHumanTeamB` and `InputHandler.GetNumConnectedGamepads() == 0`. Must patch `InputHandler.GetNumConnectedGamepads()` to return `>= 1` during active online P2P sessions so keyboard/mouse players can confirm 2-player online Versus without physical controllers.
3. **Profile Option Parity**: Before opening `LocalMPScreen` on both peers simultaneously, force identical `ConfigOptions.LocalMP*` defaults (`TeamAIndex=1`, `TeamBIndex=2`, `PyreHealth=100`, `Map="MatchSiteA"`, `IntroPresentation="LocalMP_Intro_Short"`, `UseItems=false`, `UseConstellations=false`, `CharacterLevel=1`, `TeamADraft=true`, `TeamBDraft=true`, `HumanTeamA=true`, `HumanTeamB=true`, `NeedSpoilerWarning=false`) so differing local save profiles never diverge.
4. `LocalMPScreen.Confirm()` → `ConfigOptions.LocalMPReady = true` → `LocalMPConfirmPressed()` (`UIScripts.lua:3460`) → `RequestStartLocalMP()` → `LoadMap` (`LoadScreen`) → `World.BeginWorld()` → `StartLocalMP()` → `CommenceDraft` (`RosterScreen`) → `StartMatch()`.
5. **`LoadScreen` Async Pause & Re-Sync**: While `ScreenManager.HasLoadingScreen()` is true, pause lockstep stepping (letting disk loads run unthrottled while pumping UDP keepalives), then re-sync at `World.BeginWorld()` using an incrementing `BarrierId` before resuming lockstep for `RosterScreen` draft and live Rite play.
6. **`RosterScreen` Turn-Swapped Mouse (`RosterScreen.cs:232–248`)**: In human-vs-human LocalMP draft, `RosterScreen` switches `InputHandler.MouseControllerIndex` between `Players[0].ControllerIndex` (Team A) and `Players[1].ControllerIndex` (Team B). `TickInput` therefore carries `(CursorX, CursorY)` and menu buttons (`Select`, `AltSelect`, `Cancel`, `GuideBookLeft`, `GuideBookRight`), and `LockstepInputPatch` synthesizes both `MouseHandler` and `GamePadHandler` state on both `Inputs[One]` and `Inputs[Two]`.
7. **Clean Exit to Main Menu (`UIScripts.lua:225–242`)**: Calling `LockstepSession.Teardown()` closes the UDP socket, resets lockstep flags, and triggers `MenuExitMP` / `World.RequestBegin(Map.getFullName("Campaign"), World.BeginRequest.NORMAL)` to safely return to the Main Menu.

### 11.3 Pure-C# Rendering & Menu Input Suppression
- **Draw Hook**: `HarmonyPostfix` on `public void GSGE.ScreenManager.Draw(float elapsedSeconds)` (`ScreenManager.cs:480–590`), which runs immediately after all screens/subtitles/debug and before `CursorManager.Draw`.
- **Rendering API**: `DrawManager.Begin(__instance.SpriteBatch)` → `DrawManager.DrawRectangle(sb, RectangleF, Color)` (blank 1x1 white texture) & `DrawManager.DrawString(sb, StringDrawable)` using `Fonts.GetFont(Fonts.Menu)` / `Fonts.UiText` / `Fonts.Debug` → `DrawManager.End()`. Virtual coordinate space is `1920x1080` (`Resolution.ScaleMatrix`).
- **Pointer & Key Polling**: Virtual mouse position via `Resolution.ScreenToVirtualCoordinates(Mouse.State.X, Mouse.State.Y)`; button edges from `Mouse.State.LeftButton`; hotkeys (`Keys.Escape`, `Keys.F3`) from `Keyboard.GetState()`.
- **Menu Input Suppression**: `HarmonyPrefix` on `PlayerManager.HandleScreenInput(GameScreen)` and `MenuScreen.HandleInput(InputHandler)` returning `false` while `LobbyOverlay.IsOpen` or `MatchHudOverlay.IsModalOpen` so clicks and Escape/arrows never bleed into the underlying Main Menu or Pause Menu.

### 11.4 Confirmed Phase 3 Harmony Hook Registry

| Hook Purpose | Target Method Signature | Patch Type | Cadence |
|---|---|---|---|
| Main Menu button injection | `public GSGE.Code.GUI.PauseScreen..ctor(ScreenManager, ControllerIndex, string)` | `HarmonyPostfix` | Once per Main Menu open (`styleXML == "MainMenuScreen"`) |
| Suppress menu input behind overlay | `public static void GSGE.Code.Players.PlayerManager.HandleScreenInput(GameScreen)` | `HarmonyPrefix` | Per tick while menus active |
| Suppress menu input behind overlay (fallback) | `public override void GSGE.Code.GUI.MenuScreen.HandleInput(InputHandler)` | `HarmonyPrefix` | Per tick while menus active |
| Enable 2P Versus without physical gamepads | `public static int GSGE.Code.GUI.Input.InputHandler.GetNumConnectedGamepads()` | `HarmonyPrefix` | Per tick on `LocalMPScreen` |
| Ensure virtual cursor usable during P2P menus | `public static bool GSGE.Code.GUI.CursorManager.IsCursorUseable()` | `HarmonyPrefix` | Per tick on menus during online P2P |
| Overlay & HUD update tick | `private void GSGE.ScreenManager.updateInternal(float elapsedSeconds)` | `HarmonyPostfix` | Per frame/tick |
| Overlay & HUD rendering | `public void GSGE.ScreenManager.Draw(float elapsedSeconds)` | `HarmonyPostfix` | Per render frame (topmost, below platform cursor) |
