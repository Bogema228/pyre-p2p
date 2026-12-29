using System;

namespace PyreP2P.Mod.Determinism
{
    /// <summary>
    /// Thread-local scope depth tracker isolating purely cosmetic VFX / animation / camera RNG calls
    /// onto DeterministicRandom.Visual so ambient animations cannot perturb the gameplay PRNG stream.
    /// </summary>
    public static class CosmeticRngScope
    {
        [ThreadStatic]
        private static int _depth;

        public static bool IsActive => _depth > 0;

        public static void Enter()
        {
            _depth++;
        }

        public static void Exit()
        {
            if (_depth > 0)
            {
                _depth--;
            }
        }
    }

    /// <summary>
    /// Shared deterministic PRNG (SplitMix64-seeded XorShift64*) subclassing System.Random.
    /// Replaces GSGE.Deterministic, GSGE.RandomMath, and (through Deterministic) Lua's math.random.
    /// Exposes exact State and CallCount for per-30-tick desync hashing.
    /// </summary>
    public sealed class DeterministicRandom : Random
    {
        public static readonly DeterministicRandom Shared = new DeterministicRandom(1337);
        public static readonly DeterministicRandom Visual = new DeterministicRandom(1337 ^ 0x5A5A5A5A);

        private readonly object _sync = new object();
        private ulong _state;
        private long _callCount;

        public DeterministicRandom(int seed) : base(seed)
        {
            Reset(seed);
        }

        public ulong State
        {
            get { lock (_sync) return _state; }
        }

        public long CallCount
        {
            get { lock (_sync) return _callCount; }
        }

        public string StateSummary
        {
            get
            {
                lock (_sync)
                {
                    return string.Format("{0:X16}_{1}", _state, _callCount);
                }
            }
        }

        public void Reset(int seed)
        {
            lock (_sync)
            {
                ulong z = (ulong)(uint)seed + 0x9E3779B97F4A7C15UL;
                z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
                z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
                z ^= z >> 31;
                _state = z != 0UL ? z : 0xA0761D6478BD642FUL;
                _callCount = 0;
            }
        }

        private ulong NextUInt64Internal()
        {
            lock (_sync)
            {
                ulong x = _state;
                x ^= x >> 12;
                x ^= x << 25;
                x ^= x >> 27;
                _state = x;
                _callCount++;
                return x * 2685821657736338717UL;
            }
        }

        protected override double Sample()
        {
            // 53-bit precision IEEE 754 double in [0.0, 1.0)
            return (NextUInt64Internal() >> 11) * (1.0 / (1UL << 53));
        }

        public override double NextDouble()
        {
            return Sample();
        }

        public override int Next()
        {
            return (int)(NextUInt64Internal() >> 33);
        }

        public override int Next(int maxValue)
        {
            if (maxValue < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxValue));
            }
            if (maxValue <= 1)
            {
                return 0;
            }
            return (int)(NextUInt64Internal() % (ulong)(uint)maxValue);
        }

        public override int Next(int minValue, int maxValue)
        {
            if (minValue > maxValue)
            {
                throw new ArgumentOutOfRangeException(nameof(minValue));
            }
            long range = (long)maxValue - minValue;
            if (range <= 1)
            {
                return minValue;
            }
            return (int)(minValue + (long)(NextUInt64Internal() % (ulong)range));
        }

        public override void NextBytes(byte[] buffer)
        {
            if (buffer == null)
            {
                throw new ArgumentNullException(nameof(buffer));
            }
            int i = 0;
            while (i < buffer.Length)
            {
                ulong v = NextUInt64Internal();
                for (int b = 0; b < 8 && i < buffer.Length; b++)
                {
                    buffer[i++] = (byte)(v & 0xFF);
                    v >>= 8;
                }
            }
        }
    }
}
