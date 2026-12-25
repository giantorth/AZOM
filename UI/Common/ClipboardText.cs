using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;

namespace Azom.UI
{
    /// <summary>
    /// Puts text on the clipboard as finished data. WPF's Clipboard.SetText only offers it
    /// and then flushes, which fails with CLIPBRD_E_CANT_OPEN when a clipboard watcher
    /// opens the clipboard in between.
    /// </summary>
    internal static class ClipboardText
    {
        private const uint CF_UNICODETEXT = 13;
        private const uint GMEM_MOVEABLE = 0x0002;
        private const int Tries = 10;
        private const int RetryMs = 30;

        /// <summary>UI thread. Throws <see cref="Win32Exception"/> when the clipboard can't be set.</summary>
        internal static void Set(DependencyObject owner, string text)
        {
            // An owner window is required: without one SetClipboardData fails after EmptyClipboard.
            var window = Window.GetWindow(owner);
            IntPtr hwnd = window == null ? IntPtr.Zero : new WindowInteropHelper(window).Handle;
            for (int i = 1; !OpenClipboard(hwnd); i++)
            {
                if (i == Tries) throw new Win32Exception();
                Thread.Sleep(RetryMs);
            }
            try
            {
                if (!EmptyClipboard()) throw new Win32Exception();
                IntPtr memory = Allocate(text);
                // The clipboard owns the memory once this succeeds.
                if (SetClipboardData(CF_UNICODETEXT, memory) == IntPtr.Zero)
                {
                    var error = new Win32Exception();
                    GlobalFree(memory);
                    throw error;
                }
            }
            finally { CloseClipboard(); }
        }

        private static IntPtr Allocate(string text)
        {
            var chars = (text + "\0").ToCharArray();
            IntPtr memory = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)(uint)(chars.Length * sizeof(char)));
            if (memory == IntPtr.Zero) throw new Win32Exception();
            IntPtr target = GlobalLock(memory);
            if (target == IntPtr.Zero)
            {
                var error = new Win32Exception();
                GlobalFree(memory);
                throw error;
            }
            Marshal.Copy(chars, 0, target, chars.Length);
            GlobalUnlock(memory);
            return memory;
        }

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool OpenClipboard(IntPtr owner);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EmptyClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetClipboardData(uint format, IntPtr memory);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseClipboard();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalLock(IntPtr memory);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalUnlock(IntPtr memory);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalFree(IntPtr memory);
    }
}
