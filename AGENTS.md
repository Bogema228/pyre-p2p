# Pyre P2P Lockstep Mod — Agent Rules

## Hard Constraints
1. NEVER modify any file inside `ref/` or overwrite `Pyre.exe` / `Engine.dll`. All game changes happen via runtime Harmony patches in `src/PyreP2P.Mod/`.
2. NEVER guess class names, method signatures, or Lua globals. Verify every target symbol inside `ref/EngineDecompiled/` or `ref/Content/Scripts/` before writing a patch.
3. Keep networking behind a clean `INetTransport` interface. Build and verify `LocalUdpTransport` (127.0.0.1 with configurable artificial latency/loss) before implementing STUN or lobby UI.
4. Keep `docs/ARCHITECTURE.md` updated whenever a new engine hook or Lua touchpoint is confirmed.

## Strict Milestone Order (Do Not Skip Ahead)
- Phase 0: Runtime check, engine map, minimal launcher + Harmony injection + unfocused-window bypass + state logger.
- Phase 1: Deterministic local lockstep over 127.0.0.1 with scripted inputs passing 3,600 consecutive ticks (60s) with zero hash mismatches.
- Phase 2: Manual STUN invite-code exchange (public + LAN candidates, NAT keepalive, UDP hole-punching).
- Phase 3: Main-menu "Online P2P PvP" button + lightweight lobby overlay.
