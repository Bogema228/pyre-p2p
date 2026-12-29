---
name: dual-instance-test
description: Build the mod, deploy to both local sandboxes, run an automated two-peer match, and verify frame hashes.
---

# Instructions
Never declare a networking or determinism change complete until this loop passes:
1. Run `dotnet build src/PyreP2P.sln -c Debug` and verify zero errors.
2. Copy compiled mod + launcher DLLs into both `sandbox/peer-a/x64/` and `sandbox/peer-b/x64/`.
3. Execute `harness/run-desync-test.ps1` which launches Peer A (UDP 7777) and Peer B (UDP 7778) in windowed mode with separate log files and identical scripted inputs.
4. Parse `peer-a-hashes.csv` and `peer-b-hashes.csv`:
   - If hashes match through the target tick count, report PASS with max tick and average frame time.
   - If a mismatch occurs, print the exact first diverging tick and field diff, log the root cause in `docs/DESYNC_LOG.md`, and isolate the offending C# method or Lua script before editing again.
