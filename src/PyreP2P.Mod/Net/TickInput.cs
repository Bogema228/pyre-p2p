using System;

namespace PyreP2P.Mod.Net
{
    [Flags]
    public enum InputBits : uint
    {
        None           = 0,
        Up             = 1u << 0,
        Down           = 1u << 1,
        Left           = 1u << 2,
        Right          = 1u << 3,
        Cast           = 1u << 4,
        Jump           = 1u << 5,
        Sprint         = 1u << 6,
        Pass           = 1u << 7,
        CycleLeft      = 1u << 8,
        CycleRight     = 1u << 9,
        Taunt          = 1u << 10,
        Use            = 1u << 11,
        AutoLock       = 1u << 12,
        Stop           = 1u << 13,
        Select         = 1u << 14,
        AltSelect      = 1u << 15,
        Cancel         = 1u << 16,
        GuideBookLeft  = 1u << 17,
        GuideBookRight = 1u << 18,
        Confirm        = 1u << 19,
    }

    /// <summary>
    /// Wire-serialized deterministic input snapshot for a single simulation tick.
    /// Carries gameplay controls plus 1920x1080 virtual cursor coordinates for Versus setup & draft screens.
    /// </summary>
    public struct TickInput
    {
        public int Tick;
        public uint InputMask;
        public short AxisX;   // Quantized [-32767, 32767]
        public short AxisY;   // Quantized [-32767, 32767]
        public short CursorX; // Virtual 1920x1080 X coordinate
        public short CursorY; // Virtual 1920x1080 Y coordinate

        public static TickInput Neutral(int tick) => new TickInput
        {
            Tick = tick,
            InputMask = 0u,
            AxisX = 0,
            AxisY = 0,
            CursorX = 0,
            CursorY = 0
        };

        public static short QuantizeAxis(float value)
        {
            if (value <= -1f) return -32767;
            if (value >= 1f) return 32767;
            if (Math.Abs(value) < 0.0001f) return 0;
            return (short)Math.Round(value * 32767f);
        }

        public static short QuantizeCursor(float virtualCoord)
        {
            if (float.IsNaN(virtualCoord) || float.IsInfinity(virtualCoord)) return 0;
            if (virtualCoord <= -32767f) return -32767;
            if (virtualCoord >= 32767f) return 32767;
            return (short)Math.Round(virtualCoord);
        }

        public float AxisXFloat => AxisX / 32767f;
        public float AxisYFloat => AxisY / 32767f;
    }
}
