---
name: lockstep-determinism
description: Enforce bit-exact lockstep simulation determinism across Pyre's C# engine and embedded Lua VM.
---

# Instructions
When implementing or debugging simulation sync:
1. Fixed Timestep: Ensure simulation ticks advance by an identical fixed `dt` on both peers; never feed raw wall-clock `Stopwatch` or `DateTime` deltas into gameplay logic.
2. Input Gating: Buffer local inputs at `currentTick + delayFrames`, transmit `(tick, bitmask, axes)` with the last 4 ticks of redundancy, and stall the simulation tick until both peers' inputs for `currentTick` are present.
3. Dual-Runtime RNG: Intercept both C# `System.Random` gameplay instances and Lua `math.random` / `math.randomseed`, routing them to a shared deterministic PRNG seeded from the handshake `matchSeed`.
4. Lua Iteration Audit: Flag every `pairs()` call in `ref/Content/Scripts/` that touches active units, projectiles, aura collisions, or scoring; patch or wrap them to iterate in deterministic sorted key order.
5. State Hashing: Every 30 ticks, compute a 32-bit xxHash/CRC32 over sorted entity IDs, all 6 exile `(X, Y, VX, VY)` floats (via bit-cast `int32`), orb `(X, Y, VX, VY)`, both Pyre HPs, banish timers, and current PRNG state. Log individual fields immediately on mismatch.
