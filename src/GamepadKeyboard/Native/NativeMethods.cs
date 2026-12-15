using System;
using System.Runtime.InteropServices;

namespace GamepadKeyboard.Native
{
    public static class NativeMethods
    {
        // ── SendInput ──────────────────────────────────────────────────────────
        [StructLayout(LayoutKind.Sequential)]
        public struct INPUT
        {
            public uint type;
            public InputUnion U;
            public static int Size => Marshal.SizeOf<INPUT>();
        }

        [StructLayout(LayoutKind.Explicit)]
        public struct InputUnion
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
            [FieldOffset(0)] public HARDWAREINPUT hi;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct HARDWAREINPUT
        {
            public uint uMsg;
            public ushort wParamL;
            public ushort wParamH;
        }

        public const uint INPUT_MOUSE = 0;
        public const uint INPUT_KEYBOARD = 1;
        public const uint KEYEVENTF_KEYUP = 0x0002;
        public const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
        public const uint KEYEVENTF_UNICODE = 0x0004;
        public const uint MOUSEEVENTF_MOVE = 0x0001;
        public const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
        public const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
        public const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
        public const uint MOUSEEVENTF_LEFTUP = 0x0004;
        public const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
        public const uint MOUSEEVENTF_RIGHTUP = 0x0010;
        public const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
        public const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
        public const uint MOUSEEVENTF_WHEEL = 0x0800;
        public const uint MOUSEEVENTF_HWHEEL = 0x1000;
        public const uint MOUSEEVENTF_XDOWN = 0x0080;
        public const uint MOUSEEVENTF_XUP = 0x0100;

        [DllImport("user32.dll", SetLastError = true)]
        public static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        [DllImport("user32.dll", SetLastError = true, EntryPoint = "SendInput")]
        public static extern unsafe uint SendInputUnsafe(uint nInputs, INPUT* pInputs, int cbSize);

        // ── Toggle-key state ───────────────────────────────────────────────────
        public const ushort VkCapital = 0x14;
        public const ushort VkScroll = 0x91;

        public const ushort KeyStateToggled = 0x0001;

        // ── Virtual-key to scan-code mapping (Interception keyboard mode) ─────
        public const uint MapVkToVscExtended = 4;   // MAPVK_VK_TO_VSC_EX: high byte = E0/E1 prefix for extended keys

        [DllImport("user32.dll")]
        public static extern IntPtr MapVirtualKeyEx(uint virtualKey, uint mapType, IntPtr keyboardLayout);

        [DllImport("user32.dll")]
        public static extern IntPtr GetKeyboardLayout(uint idThread);

        [DllImport("user32.dll", EntryPoint = "GetKeyState")]
        public static extern short GetKeyState(ushort virtualKey);

        /// <summary>True when the OS-level CapsLock toggle is ON (no polling
        /// cost — read on relabel only).</summary>
        public static bool CapsLockActive
        {
            get { return (GetKeyState(VkCapital) & KeyStateToggled) != 0; }
        }

        /// <summary>True when the OS-level ScrollLock toggle is ON (no polling
        /// cost — read on relabel only).</summary>
        public static bool ScrollLockActive
        {
            get { return (GetKeyState(VkScroll) & KeyStateToggled) != 0; }
        }

        // ── Window styles for the overlay ─────────────────────────────────────
        public const int GWL_EXSTYLE = -20;
        public const int WS_EX_LAYERED = 0x00080000;
        public const int WS_EX_TRANSPARENT = 0x00000020;
        public const int WS_EX_NOACTIVATE = 0x08000000;
        public const int WS_EX_TOOLWINDOW = 0x00000080;
        public const int WS_EX_TOPMOST = 0x00000008;

        [DllImport("user32.dll")]
        public static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        public static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

        [DllImport("shcore.dll")]
        private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

        private const uint MONITOR_DEFAULTTONEAREST = 2;
        private const int MDT_EFFECTIVE_DPI = 0;

        public static (double x, double y) EffectiveMonitorDpi(int x, int y)
        {
            try
            {
                IntPtr monitor = MonitorFromPoint(new POINT { X = x, Y = y }, MONITOR_DEFAULTTONEAREST);
                if (monitor != IntPtr.Zero
                    && GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, out uint dpiX, out uint dpiY) == 0)
                {
                    return (Math.Max(1u, dpiX), Math.Max(1u, dpiY));
                }
            }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            return (96, 96);
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT { public int X; public int Y; }

        // ── High-resolution timer (polling cadence when backgrounded) ──────────
        [DllImport("winmm.dll")]
        public static extern uint TimeBeginPeriod(uint ms);

        [DllImport("winmm.dll")]
        public static extern uint TimeEndPeriod(uint ms);

        // ── Power throttling (EcoQoS) opt-out ───────────────────────────────────
        // Windows 11 classifies a process with no visible window (our state in
        // Mouse mode — the overlay is hidden on purpose — and whenever another app
        // covers us) as background work: it drops the CPU into EcoQoS and stops
        // honouring the process' timer resolution request, so a 4 ms poll sleep
        // comes back as 15.6 ms and the pointer visibly stutters. Setting both
        // policies to StateMask 0 pins the process out of both behaviours. Older
        // Windows rejects the call (ERROR_INVALID_PARAMETER) — harmless, the
        // default behaviour is what it was before.
        private const int ProcessPowerThrottlingClass = 4;   // PROCESS_INFORMATION_CLASS.ProcessPowerThrottling
        private const uint PowerThrottlingCurrentVersion = 1;
        private const uint PowerThrottlingExecutionSpeed = 0x1;        // EcoQoS / efficiency mode
        private const uint PowerThrottlingIgnoreTimerResolution = 0x4; // Win11: ignore timeBeginPeriod

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessPowerThrottlingState
        {
            public uint Version;
            public uint ControlMask;
            public uint StateMask;
        }

        [DllImport("kernel32.dll", EntryPoint = "SetProcessInformation", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetProcessInformation(
            IntPtr process, int informationClass, ref ProcessPowerThrottlingState state, uint size);

        [DllImport("kernel32.dll", EntryPoint = "GetCurrentProcess")]
        private static extern IntPtr GetCurrentProcessHandle();

        /// <summary>Opts this process out of execution-speed (EcoQoS) throttling and
        /// of timer-resolution ignoring. Returns false when the OS refuses the call
        /// (Windows 10 and older), never throws.</summary>
        public static bool DisablePowerThrottling()
        {
            try
            {
                ProcessPowerThrottlingState state = new()
                {
                    Version = PowerThrottlingCurrentVersion,
                    // One call with both bits: setting the two policies separately
                    // makes the second call undo the first.
                    ControlMask = PowerThrottlingExecutionSpeed | PowerThrottlingIgnoreTimerResolution,
                    StateMask = 0
                };
                return SetProcessInformation(GetCurrentProcessHandle(), ProcessPowerThrottlingClass,
                    ref state, (uint)Marshal.SizeOf<ProcessPowerThrottlingState>());
            }
            catch (DllNotFoundException)
            {
                return false;
            }
            catch (EntryPointNotFoundException)
            {
                return false;
            }
        }

        // ── Keyboard repeat (OS settings) ───────────────────────────────────────
        private const int SpiGetKeyboardDelay = 0x0016;   // 0..3 → 250..1000 ms (steps of 250)
        private const int SpiGetKeyboardSpeed = 0x000A;   // 0..31 → ~2..30 chars/second

        [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SystemParametersInfo(uint action, uint parameter, ref uint value, uint initialization);

        /// <summary>OS keyboard repeat: (initial delay ms, repeat period ms).
        /// Reads the Control Panel "Keyboard" values once per process; on any
        /// failure falls back to the Windows defaults (500 ms delay, 33 ms
        /// period ≈ 30 characters/second).</summary>
        public static (int DelayMs, int RepeatPeriodMs) KeyboardRepeatTiming()
        {
            uint delaySetting = 1;
            uint speedSetting = 31;
            bool ok = SystemParametersInfo(SpiGetKeyboardDelay, 0, ref delaySetting, 0)
                && SystemParametersInfo(SpiGetKeyboardSpeed, 0, ref speedSetting, 0);
            if (!ok)
            {
                return (500, 33);
            }
            int delayMs = 250 + 250 * (int)Math.Clamp(delaySetting, 0, 3);
            // Speed setting 0..31 maps to roughly 2..30 repeats/second.
            int repeatsPerSecond = (int)Math.Round(2.5 + 27.5 * Math.Clamp(speedSetting, 0, 31) / 31.0);
            int repeatPeriodMs = Math.Clamp(1000 / Math.Max(2, repeatsPerSecond), 33, 400);
            return (Math.Clamp(delayMs, 250, 1000), repeatPeriodMs);
        }

        // ── Cursor position (absolute mouse-move injection) ────────────────────
        [DllImport("user32.dll", EntryPoint = "GetCursorPos", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool TryGetCursorPos(out POINT point);

        [DllImport("user32.dll", EntryPoint = "GetSystemMetrics")]
        private static extern int GetSystemMetrics(int index);

        internal const int SmXVirtualScreen = 76;
        internal const int SmYVirtualScreen = 77;
        internal const int SmCxVirtualScreen = 78;
        internal const int SmCyVirtualScreen = 79;

        /// <summary>(x, y, width, height) of the virtual desktop in pixels.</summary>
        public static (int X, int Y, int Width, int Height) VirtualDesktopBounds()
        {
            return (
                GetSystemMetrics(SmXVirtualScreen),
                GetSystemMetrics(SmYVirtualScreen),
                GetSystemMetrics(SmCxVirtualScreen),
                GetSystemMetrics(SmCyVirtualScreen));
        }

        // ── Window focus (WGI is OS-gated on our window's focus) ───────────────
        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    }
}
