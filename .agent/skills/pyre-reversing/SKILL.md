---
name: pyre-reversing
description: Inspect decompiled Pyre C# code and Lua scripts to locate exact Harmony patch targets without hallucinating signatures.
---

# Instructions
1. Search `ref/EngineDecompiled/` and `ref/PyreExeDecompiled/` using exact text/regex search before proposing any Harmony patch.
2. Check both C# (`Engine.dll`) and Lua (`ref/Content/Scripts/MPScripts.lua` and related match scripts) whenever tracing gameplay flow.
3. For every target method you plan to hook, record in `docs/ARCHITECTURE.md`:
   - Full namespace, class name, method name, exact parameter types, and return type.
   - Calling cadence (per-frame `Update`, fixed step, menu init, or event-driven).
   - Whether it calls into the Lua VM or reads wall-clock time / RNG.
4. Prefer `HarmonyPrefix` / `HarmonyPostfix` over `HarmonyTranspiler`. Only use IL transpilers when prefix/postfix cannot intercept an internal loop or local timer.
