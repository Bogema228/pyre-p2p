using System;
using PyreP2P.Mod.Net;

namespace PyreP2P.Mod.Lockstep
{
    /// <summary>
    /// Deterministic scripted input driver for unattended 3v3 Versus desync tests (--scripted-input).
    /// Drives Peer A (Team A, left side) and Peer B (Team B, right side) through repeatable movement,
    /// sprint, dash/jump, aura-cast, orb-throw, and exile-passing sequences.
    /// Pure function of (peerId, tick) — never reads local state or RNG.
    /// </summary>
    public static class ScriptedInputDriver
    {
        public static TickInput Generate(byte peerId, int tick)
        {
            if (tick < 150)
            {
                // Intro meteor / orb drop countdown (~2.65s): neutral inputs
                return TickInput.Neutral(tick);
            }

            int t = tick - 150;
            int cycle = t % 480; // 8-second repeating combat choreography
            int phaseIndex = t / 480;

            float ax;
            float ay;
            InputBits mask = InputBits.None;

            if (peerId == 0)
            {
                // Team A (left -> right toward center Orb & Team B Pyre)
                if (cycle < 110)
                {
                    // Sprint straight toward Orb / center with gentle vertical wave
                    ax = 1.0f;
                    ay = (float)Math.Sin((cycle + phaseIndex * 17) * 0.06) * 0.35f;
                    if (cycle >= 20 && cycle < 95) mask |= InputBits.Sprint;
                }
                else if (cycle < 190)
                {
                    // Engage with jump/dash + aura cast / orb throw
                    ax = 0.85f;
                    ay = (phaseIndex % 2 == 0) ? 0.50f : -0.50f;
                    if (cycle >= 120 && cycle < 132) mask |= InputBits.Jump;
                    if (cycle >= 145 && cycle < 165) mask |= InputBits.Cast;
                }
                else if (cycle < 270)
                {
                    // Cycle/pass to another exile and push diagonally
                    ax = 0.65f;
                    ay = (phaseIndex % 2 == 0) ? -0.75f : 0.75f;
                    if (cycle >= 195 && cycle < 205) mask |= InputBits.CycleRight;
                    if (cycle >= 220 && cycle < 255) mask |= InputBits.Sprint;
                }
                else if (cycle < 360)
                {
                    // Aim and throw/cast toward enemy half
                    ax = 1.0f;
                    ay = (float)Math.Cos(cycle * 0.05) * 0.45f;
                    if (cycle >= 290 && cycle < 312) mask |= InputBits.Cast;
                    if (cycle >= 330 && cycle < 342) mask |= InputBits.Jump;
                }
                else
                {
                    // Regroup slightly left & cycle exile
                    ax = -0.70f;
                    ay = (float)Math.Sin(cycle * 0.08) * 0.60f;
                    if (cycle >= 390 && cycle < 400) mask |= InputBits.CycleLeft;
                    if (cycle >= 430 && cycle < 448) mask |= InputBits.Cast;
                }
            }
            else
            {
                // Team B (right -> left toward center Orb & Team A Pyre)
                if (cycle < 115)
                {
                    // Sprint left toward Orb / center
                    ax = -1.0f;
                    ay = (float)Math.Cos((cycle + phaseIndex * 23) * 0.055) * 0.35f;
                    if (cycle >= 15 && cycle < 90) mask |= InputBits.Sprint;
                }
                else if (cycle < 205)
                {
                    // Aura cast + jump/dash clash
                    ax = -0.80f;
                    ay = (phaseIndex % 2 == 0) ? -0.55f : 0.55f;
                    if (cycle >= 130 && cycle < 150) mask |= InputBits.Cast;
                    if (cycle >= 170 && cycle < 182) mask |= InputBits.Jump;
                }
                else if (cycle < 295)
                {
                    // Switch exile and flank
                    ax = -0.70f;
                    ay = (phaseIndex % 2 == 0) ? 0.70f : -0.70f;
                    if (cycle >= 210 && cycle < 220) mask |= InputBits.CycleRight;
                    if (cycle >= 235 && cycle < 275) mask |= InputBits.Sprint;
                }
                else if (cycle < 385)
                {
                    // Attack / throw orb back left
                    ax = -1.0f;
                    ay = (float)Math.Sin(cycle * 0.06) * 0.40f;
                    if (cycle >= 305 && cycle < 328) mask |= InputBits.Cast;
                    if (cycle >= 350 && cycle < 362) mask |= InputBits.Jump;
                }
                else
                {
                    // Fall back briefly and cycle exile
                    ax = 0.65f;
                    ay = (float)Math.Cos(cycle * 0.07) * 0.60f;
                    if (cycle >= 400 && cycle < 410) mask |= InputBits.CycleLeft;
                    if (cycle >= 440 && cycle < 458) mask |= InputBits.Cast;
                }
            }

            return new TickInput
            {
                Tick = tick,
                InputMask = (uint)mask,
                AxisX = TickInput.QuantizeAxis(ax),
                AxisY = TickInput.QuantizeAxis(ay)
            };
        }
    }
}
