using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace PyreP2P.Mod.UI
{
    /// <summary>
    /// Pure Win32 P/Invoke UTF-16 clipboard helper (zero System.Windows.Forms or native DLL dependencies).
    /// </summary>
    public static class ClipboardHelper
    {
        private const uint CfUnicodeText = 13u;
        private const uint GmemMoveable = 0x0002u;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool OpenClipboard(IntPtr hWndNewOwner);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool CloseClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool EmptyClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr GetClipboardData(uint uFormat);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool IsClipboardFormatAvailable(uint format);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalLock(IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GlobalUnlock(IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalFree(IntPtr hMem);

        public static bool SetText(string text)
        {
            if (text == null)
            {
                text = string.Empty;
            }

            if (!TryOpenClipboard())
            {
                return false;
            }

            IntPtr hGlobal = IntPtr.Zero;
            try
            {
                EmptyClipboard();
                int byteCount = (text.Length + 1) * 2;
                hGlobal = GlobalAlloc(GmemMoveable, (UIntPtr)byteCount);
                if (hGlobal == IntPtr.Zero)
                {
                    return false;
                }

                IntPtr target = GlobalLock(hGlobal);
                if (target == IntPtr.Zero)
                {
                    GlobalFree(hGlobal);
                    hGlobal = IntPtr.Zero;
                    return false;
                }

                try
                {
                    char[] chars = text.ToCharArray();
                    Marshal.Copy(chars, 0, target, chars.Length);
                    Marshal.WriteInt16(target, chars.Length * 2, 0);
                }
                finally
                {
                    GlobalUnlock(hGlobal);
                }

                if (SetClipboardData(CfUnicodeText, hGlobal) == IntPtr.Zero)
                {
                    GlobalFree(hGlobal);
                    hGlobal = IntPtr.Zero;
                    return false;
                }

                // Clipboard now owns hGlobal
                hGlobal = IntPtr.Zero;
                return true;
            }
            catch
            {
                if (hGlobal != IntPtr.Zero)
                {
                    try { GlobalFree(hGlobal); } catch { }
                }
                return false;
            }
            finally
            {
                try { CloseClipboard(); } catch { }
            }
        }

        public static string GetText()
        {
            if (!IsClipboardFormatAvailable(CfUnicodeText))
            {
                return string.Empty;
            }

            if (!TryOpenClipboard())
            {
                return string.Empty;
            }

            try
            {
                IntPtr hData = GetClipboardData(CfUnicodeText);
                if (hData == IntPtr.Zero)
                {
                    return string.Empty;
                }

                IntPtr ptr = GlobalLock(hData);
                if (ptr == IntPtr.Zero)
                {
                    return string.Empty;
                }

                try
                {
                    return Marshal.PtrToStringUni(ptr) ?? string.Empty;
                }
                finally
                {
                    GlobalUnlock(hData);
                }
            }
            catch
            {
                return string.Empty;
            }
            finally
            {
                try { CloseClipboard(); } catch { }
            }
        }

        private static bool TryOpenClipboard()
        {
            for (int attempt = 0; attempt < 6; attempt++)
            {
                if (OpenClipboard(IntPtr.Zero))
                {
                    return true;
                }
                Thread.Sleep(10);
            }
            return false;
        }
    }
}
