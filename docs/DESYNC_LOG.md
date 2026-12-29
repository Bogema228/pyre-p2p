# Pyre P2P Lockstep — Desync Investigation Log

## Desync #1 — Tick 60: `RngState` Diverged by 2 Calls (`A=6109` vs `B=6107`)

- **Test Command**: `harness/run-desync-test.ps1 -TargetTicks 300` (0ms lag, 0% loss, Delay=3, Seed=1337)
- **Observed**:
  - Ticks 0 and 30 matched bit-exact (`StateHash` identical).
  - Tick 60: All gameplay fields (`OrbX/Y/VX/VY`, `LeftPyreHP`, `RightPyreHP`, all 6 Exiles in `ExileSummary`) matched bit-exact, but `RngState` diverged (`A=2B01631A0BA6809F_6109` vs `B=DDA81BA3632D7940_6107`).
- **Root Cause**:
  1. `GSGE.App` constructor (`App.cs:660`) initializes `WorkerManager` with `Environment.ProcessorCount - 3` worker threads (`DisableWorkerThreads = false` by default).
  2. `AnimationManager.World.Update` (`AnimationManager.cs:456`), `ObstacleManager` (`ObstacleManager.cs:199`), and `FluidGridComponent` (`FluidGridComponent.cs:2063, 2146, 2147, 2880`) dispatch update slices to worker threads, where `Animation.UpdateInternal` invokes `Deterministic.Random*()` concurrently with the main thread in non-deterministic OS scheduling order.
  3. Additionally, routing `GSGE.RandomMath` into the same `DeterministicRandom.Shared` instance allowed render-path `SpriteBatchStatsComponent` (`Draw`) calls to perturb the gameplay RNG stream whenever `canWrite` skipped a draw frame.
- **Fix**:
  1. Pass `-DisableWorkerThreads=True` in `PyreP2P.Launcher` (and force `ConfigOptions.DisableWorkerThreads = true`) so `AnimationManager`, `ObstacleManager`, `FluidGridComponent`, and `LightSystem` execute synchronously in deterministic order on the main simulation thread (`WorkerManager.NumWorkers == 0`).
  2. Separate `GSGE.RandomMath` onto its own `DeterministicRandom.Visual` instance (also deterministically seeded from `matchSeed` at `World.BeginWorld`) so render-side `Draw()` RNG calls cannot perturb gameplay `DeterministicRandom.Shared`.

## Desync #2 — Tick 4 / Tick 30: Cosmetic Ambient Animation Phase Offset Polluting Gameplay PRNG

- **Test Command**: `harness/run-desync-test.ps1 -TargetTicks 60` (0ms lag, 0% loss, Delay=3, Seed=1337, with `-DisableWorkerThreads=True`)
- **Observed**:
  - Per-tick RNG caller tracing revealed **100% identical** gameplay RNG call counts across both peers (`Lua math.random = 1221`, `GunWeapon.calcFireAngle = 10`, `Projectile.Init = 10`, `Weapon.applyEffects = 10`, `WeaponArsenal.fireOnSpawnWeapon = 6`, `Unit.SetNextFidgetTime = 3`, `Weapon.charge = 2`).
  - Divergence occurred strictly in cosmetic animation methods (`Animation.Init`, `Animation.SetupDuration`, `BookAnimation.setFrames`), shifted by 1 tick (Peer B hit `TotalCalls=1389` at Tick 18 while Peer A hit the exact same state `1389` at Tick 19).
- **Root Cause**:
  - During `LaunchScreen`, `World.PostLoad()` executes on a background `Task` concurrently with `LaunchScreen.Update` animations on the main thread. Both called `GSGE.Deterministic.*` before `World.BeginWorld()`, initializing ambient map obstacle animations (`GoalFire`, embers, torches) with slightly different `m_timeRemaining` / `TimeTillNextVfx` offsets between peers.
  - Once the match started, those ambient map animations fired cosmetic VFX spawns 1 tick out of phase and drew from `GSGE.Deterministic`—the same PRNG stream used by gameplay weapons, projectiles, and Lua `math.random`.
- **Fix**:
  - Added `CosmeticRngScope` (`[ThreadStatic]` scope counter) patched via `Prefix`/`Finalizer` onto cosmetic VFX/animation/camera methods (`AnimationManager.Update`, `AnimationManager.CreateCustom`, `Animation.Init/SetupDuration/InitColor/UpdateVfx`, `BookAnimation.setFrames/chooseRandomFrame`, `SlideAnimation.slideStart`, `VisualFxManager.Update`, `FlyerComponent.Update`, `RainComponent.Update`, `Camera.update/shake/updateShake`).
  - When `CosmeticRngScope.IsActive`, `GSGE.Deterministic.get_random()` routes to `DeterministicRandom.Visual`, keeping `DeterministicRandom.Shared` 100% pure for gameplay logic (C# combat/weapons/projectiles + Lua `math.random`).

## Desync #3 — Tick 150: Idle Fidget Timer & Remaining Cosmetic RNG (`A=2892` vs `B=2891`)

- **Test Command**: `harness/run-desync-test.ps1 -TargetTicks 300` (0ms lag, 0% loss, Delay=3, Seed=1337)
- **Observed**:
  - Ticks 0, 30, 60, 90, 120 all matched bit-exact (`StateHash` identical).
  - Tick 150: All gameplay fields matched bit-exact, with a 1-call `RngState` divergence (`A=2892` vs `B=2891`).
- **Root Cause**:
  - Remaining cosmetic-only `GSGE.Deterministic` call sites outside `CosmeticRngScope`, notably `Unit.SetNextFidgetTime()` (idle fidget timers initialized during `World.PostLoad` expiring around ~2.5s / Tick 150), `Animation.Loop`, `Animation.SetRandomAttachOffset`, `SkeletonAnimation.InitSkeleton`, `Particle.Update`, `OffsetHelper`, `SpeechComponent.PlayWithChance`, `GUIComponent.randomizeWobbleShift`, `MenuScreen.GetRandomUseableComponent`, and `Dissolver`.
- **Fix**:
  - Added all remaining verified cosmetic methods to `CosmeticRngScopePatch` so they draw from `DeterministicRandom.Visual` rather than the gameplay PRNG stream `DeterministicRandom.Shared`.

## Stall/Deadlock #4 — Mid-Frame Lockstep Stall Deadlocking `PreDrawThread` (`60ms` Lag / `3%` Loss)

- **Test Command**: `harness/run-desync-test.ps1 -TargetTicks 3600 -ArtificialLatencyMs 60 -PacketLossPct 3 -DelayFrames 4`
- **Observed**:
  - Peer A reached Tick 9 and stalled waiting for Peer B; Peer B stopped advancing completely after Tick 4–8 without logging any stall.
- **Root Cause**:
  1. `GSGE.App.Update` only calls `World.StartPreDraw()` when `IsLastUpdate && canWrite` (`App.cs:393`).
  2. When our lockstep `App.UpdateAndDraw` loop ran a catch-up step (`IsLastUpdate = false`) and then stalled on the next step (`TryBeginTick() == false` -> `break`), it proceeded to `CallDraw()`, where `World.Draw()` (`World.cs:1906`) blocked forever in `s_preDrawDoneEvent.WaitOne()` because `World.StartPreDraw()` had never been signaled for that frame.
  3. Additionally, `PrepareMatchTickZero()` cleared remote inputs that had already arrived while the slower peer was exiting `WaitForMatchBarrier()`.
- **Fix**:
  1. Track `ranLastUpdate` in `AppUpdateAndDrawLockstepPatch`: if `CanWriteRef(__instance)` and `!ranLastUpdate`, call `World.StartPreDraw()` before `CallDraw()` so `PreDrawThread` always runs and signals `s_preDrawDoneEvent`.
  2. Yield `Thread.Sleep(1)` while stalled with `!tickedAny` to avoid busy-spinning CPU cores.
  3. Preserve already-received remote inputs `>= DelayFrames` in `PrepareMatchTickZero()`.
