using System;

namespace PyreP2P.Mod.Lockstep
{
    /// <summary>
    /// Computes recommended lockstep input delay frames from measured RTT.
    /// Formula: ceil((RTT_ms / 2) / 16.67) + 1, clamped to [2, 8].
    /// </summary>
    public static class DelayCalculator
    {
        public const int AutoMinFrames = 2;
        public const int AutoMaxFrames = 8;
        public const double FrameDurationMs = 16.67;

        public static int ComputeAutoDelayFrames(double rttMs)
        {
            if (double.IsNaN(rttMs) || double.IsInfinity(rttMs) || rttMs < 0.0)
            {
                return AutoMinFrames;
            }

            int frames = (int)Math.Ceiling((rttMs / 2.0) / FrameDurationMs) + 1;
            if (frames < AutoMinFrames) return AutoMinFrames;
            if (frames > AutoMaxFrames) return AutoMaxFrames;
            return frames;
        }
    }
}
