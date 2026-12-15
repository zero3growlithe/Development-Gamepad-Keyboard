using System;
using System.Collections.Generic;

namespace GamepadKeyboard.Input
{
    /// <summary>
    /// Gamepad polling service. Uses Windows.Gaming.Input: RawGameController for
    /// enumeration/names, Gamepad wrapper for readings. Multi-pad aware: the pad
    /// with active input wins; otherwise the first idle pad provides zeros.
    /// WGI delivers real readings only while a window of this process owns the
    /// foreground (OS focus gate); while unfocused, XInput — which has no such
    /// gate — carries all pads. Every state transition and controller change is
    /// logged to crash.log.
    /// </summary>
    public sealed class GamepadService : IDisposable
    {
        private readonly System.Threading.Thread _pollThread;
        private volatile bool _stop;
        private GamepadSnapshot _last = default;
        private int _lastRawCount = -1;
        private readonly Dictionary<Windows.Gaming.Input.RawGameController, Windows.Gaming.Input.Gamepad?> _padCache = new();
        private string _lastActivePad = "";
        private string _lastPollError = "";
        private DateTime _lastPollErrorLog = DateTime.MinValue;
        private int _resetCachesRequested;
        private string _lastInputSource = "";   // "WGI" | "XInput" — drives the source-flip log
        private DateTime _lastFlipLog = DateTime.MinValue;   // rate limit for source-flip lines
        private bool _lastWgiFocused;                        // logs the focus-gate transition once
        private DateTime _lastUnfocusedProbe = DateTime.MinValue;  // ground-truth probe cadence
        private int _unfocusedProbeBudget = 90;              // cap probe lines per session

        // ── Stick center calibration (resting-offset compensation) ─────────────
        // See Input/StickCenter.cs: every reactivation (pad appeared, input
        // enabled, input source changed) re-measures where the sticks rest and
        // subtracts that offset, so a pad that reconnects off-center (or was
        // bumped while it was being switched off) cannot keep the cursor drifting.
        private readonly StickCenter _stickCenter = new();
        private string _lastDeviceSource = "";
        private string _lastDeviceName = "";
        private bool _lastInputEnabled;
        private bool _deviceAbsent = true;

        // XInput slot labels are constant strings: building "XInput slot " + i per
        // tick allocated a string on every poll while XInput carried the input.
        private static readonly string[] XInputSlotNames =
        {
            "XInput slot 0", "XInput slot 1", "XInput slot 2", "XInput slot 3"
        };

        // ── Legacy joystick fallback (winmm/DirectInput) — the LAST reading source.
        // Windows.Gaming.Input enumerates nothing when the GameInput service is
        // stopped/disabled (Win11 24H2+ WGI is GameInput-backed), while the layer
        // joy.cpl reads keeps working. See Native/LegacyJoystick.cs.
        private Native.LegacyJoystick.Device? _legacyDevice;
        private DateTime _lastLegacyScan = DateTime.MinValue;
        private DateTime _lastLegacyRead = DateTime.MinValue;
        private GamepadSnapshot _lastLegacySnapshot;
        private Native.LegacyJoystick.Reading _lastLegacyReading;
        private bool _hasLegacyReading;
        private long _legacyReads;
        private long _legacyReadFails;

        public event Action<GamepadSnapshot>? StateChanged;

        public int PollHz { get; set; } = 250;

        public GamepadService()
        {
            // Dedicated thread avoids UI stalls. Normal priority while input is
            // disabled (the pad belongs to a game then); the loop raises itself to
            // AboveNormal while input is enabled so a busy foreground app cannot
            // starve the 250 Hz cadence and make the cursor stutter.
            _pollThread = new System.Threading.Thread(PollLoop)
            {
                IsBackground = true,
                Priority = System.Threading.ThreadPriority.Normal,
                Name = "GamepadPoll"
            };
            _pollThread.Start();
        }

        private void PollLoop()
        {
            bool highResolution = false;
            long nextDeadline = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                while (!_stop)
                {
                    bool active = InputEnabledProbe?.Invoke() ?? false;
                    if (active != highResolution)
                    {
                        try
                        {
                            if (active) Native.NativeMethods.TimeBeginPeriod(1);
                            else Native.NativeMethods.TimeEndPeriod(1);
                            highResolution = active;
                        }
                        catch { }
                        if (active)
                        {
                            ApplySchedulingForActiveInput();
                        }
                        try
                        {
                            _pollThread.Priority = active
                                ? System.Threading.ThreadPriority.AboveNormal
                                : System.Threading.ThreadPriority.Normal;
                        }
                        catch { }
                    }

                    Poll(null);

                    // Deadline pacing. Sleeping "interval" AFTER the work made every
                    // tick as long as the work took plus the sleep, so a 4 ms tick
                    // silently became 6-9 ms and the cadence (and with it the cursor
                    // speed) wobbled with whatever the tick did. Aiming at a fixed
                    // next-tick deadline keeps the cadence steady; a long overrun
                    // (system stall, suspend) resyncs instead of firing a burst.
                    long now = System.Diagnostics.Stopwatch.GetTimestamp();
                    long intervalTicks = System.Diagnostics.Stopwatch.Frequency /
                        Math.Max(1, active ? PollHz : 62);
                    nextDeadline += intervalTicks;
                    long remaining = nextDeadline - now;
                    if (remaining < -intervalTicks * 2)
                    {
                        // Overran by more than two ticks (system stall, suspend, a
                        // slow device read): resync to now instead of firing a
                        // burst of catch-up ticks.
                        nextDeadline = now;
                    }
                    else if (remaining > 0)
                    {
                        int sleepMs = (int)(remaining * 1000 / System.Diagnostics.Stopwatch.Frequency);
                        if (sleepMs > 0)
                        {
                            System.Threading.Thread.Sleep(sleepMs);
                        }

                        // Sub-millisecond remainder: a very short spin so the tick
                        // lands on the deadline instead of up to a millisecond late.
                        long left = nextDeadline - System.Diagnostics.Stopwatch.GetTimestamp();
                        if (active && left > 0 && left < System.Diagnostics.Stopwatch.Frequency / 1000)
                        {
                            System.Threading.SpinWait spin = new(64);
                            while (System.Diagnostics.Stopwatch.GetTimestamp() < nextDeadline && !_stop)
                            {
                                spin.SpinOnce();
                            }
                        }
                    }

                    TrackPacing(active, intervalTicks);
                }
            }
            finally
            {
                if (highResolution)
                {
                    try { Native.NativeMethods.TimeEndPeriod(1); } catch { }
                }
            }
        }

        // ── Pacing diagnostics ────────────────────────────────────────────────
        // A cursor that "sometimes lags" is almost always the polling cadence, so
        // the loop measures itself: the observed rate, the longest gap and how many
        // ticks missed their deadline. Reported by the tray diagnostics and by the
        // unfocused probe line in crash.log.
        private readonly long _pollStartTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        private long _pollTicks;
        private long _pollLateTicks;
        private long _lastPollTimestamp;
        private double _pollMaxGapMs;

        private void TrackPacing(bool active, long intervalTicks)
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            _pollTicks++;
            if (_lastPollTimestamp != 0)
            {
                double gapMs = (now - _lastPollTimestamp) * 1000.0 /
                    System.Diagnostics.Stopwatch.Frequency;
                if (gapMs > _pollMaxGapMs)
                {
                    _pollMaxGapMs = gapMs;
                }
                double intervalMs = intervalTicks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                if (active && gapMs > Math.Max(2.0, intervalMs * 2.0))
                {
                    _pollLateTicks++;
                }
            }
            _lastPollTimestamp = now;
        }

        private string PacingTrace()
        {
            double elapsedSeconds = (System.Diagnostics.Stopwatch.GetTimestamp() - _pollStartTimestamp) /
                (double)System.Diagnostics.Stopwatch.Frequency;
            double hertz = elapsedSeconds > 0.5 ? _pollTicks / elapsedSeconds : 0;
            return "pacing[hz=" + hertz.ToString("0") +
                   " maxgap=" + _pollMaxGapMs.ToString("0.0") + "ms" +
                   " lateTicks=" + _pollLateTicks +
                   " targetHz=" + PollHz + "]";
        }

        /// <summary>
        /// Windows 11 puts a background process (no visible window — exactly our
        /// state while another app owns the screen, and in Mouse mode where the
        /// overlay is hidden on purpose) into EcoQoS and starts ignoring its timer
        /// resolution request: 4 ms sleeps come back as 15.6 ms and the pointer
        /// stutters. The documented opt-out is SetProcessInformation with
        /// ProcessPowerThrottling and StateMask 0 for both execution-speed and
        /// timer-resolution throttling. Best effort: fails harmlessly on Windows 10.
        /// </summary>
        private static int _powerThrottleOptOut;

        private static void ApplySchedulingForActiveInput()
        {
            if (System.Threading.Interlocked.Exchange(ref _powerThrottleOptOut, 1) != 0)
            {
                return;
            }
            bool disabled = Native.NativeMethods.DisablePowerThrottling();
            App.Log("power throttling: opt-out " +
                    (disabled ? "applied (EcoQoS + timer-resolution ignoring off)" : "NOT applied (Windows 10?)"));
        }

        /// <summary>Optional mode probe (true = mouse mode) for the per-mode stick deadzone.</summary>
        public static Func<bool>? MouseModeProbe;
        public static Func<bool>? InputEnabledProbe;
        /// <summary>Optional mapper-state trace appended to the unfocused probe line
        /// (wired by AppOrchestrator; the poll layer cannot reference the mapper).</summary>
        public static Func<string>? MapperStateProbe;

        public void ResetDeviceCaches() =>
            System.Threading.Interlocked.Exchange(ref _resetCachesRequested, 1);

        private void Poll(object? state)
        {
            try
            {
                if (System.Threading.Interlocked.Exchange(ref _resetCachesRequested, 0) != 0)
                    ClearDeviceCaches();

                var app = Settings.AppSettings.Instance;
                bool mouse = MouseModeProbe?.Invoke() ?? false;
                bool inputEnabled = InputEnabledProbe?.Invoke() ?? false;
                GamepadSnapshot.Deadzone = mouse ? app.MouseStickDeadzone : app.StickDeadzone;   // live per-mode value
                var raws = Windows.Gaming.Input.RawGameController.RawGameControllers;

                if (raws.Count != _lastRawCount)
                {
                    ClearDeviceCaches();
                    _lastRawCount = raws.Count;
                    var names = new List<string>();
                    foreach (var r in raws)
                        names.Add("\"" + r.DisplayName + "\" (" + r.ButtonCount + " btn, " + r.AxisCount + " axes)");
                    App.Log("controllers changed: " + raws.Count + (names.Count > 0 ? " -> " + string.Join(" | ", names) : ""));
                }

                GamepadSnapshot chosen = default;
                string chosenName = "";
                bool foundIdle = false;
                bool sourceSelected = false;
                string inputSource = "";

                // Focus gate, not a filter: Windows.Gaming.Input readings are OS-gated
                // on our own window owning the foreground (WGI returns rest/frozen
                // values when another app's window is focused — SFML #2428,
                // Chromium #392661398). While unfocused, only XInput can deliver real
                // input, so WGI must not win source selection or it blocks the
                // fallback with its zeros.
                bool wgiFocused = IsOwnWindowForeground();
                if (wgiFocused != _lastWgiFocused)
                {
                    _lastWgiFocused = wgiFocused;
                    App.Log("wgi readings " + (wgiFocused
                        ? "active -> live (our window focused)"
                        : "frozen -> XInput carries input while another app is focused") +
                        " " + OutcomeTrace() + " mapper[" +
                        (MapperStateProbe?.Invoke() ?? "n/a") + "]");
                }

                // Per-tick source priority: whichever path delivers real input wins,
                // with one hard gate — WGI may win ONLY while our own window owns
                // the foreground, because Windows.Gaming.Input readings are OS-gated
                // on the calling process owning focus (unfocused: rest values/frozen
                // zeros — SFML #2428, Chromium #392661398). While unfocused, XInput
                // (process-independent) is the only source that can deliver real
                // input, so the focus-frozen WGI snapshot must not block it.
                // XInput stays fallback-only for OTHER reasons: physical pads must
                // read through WGI when focused (WGI stays stable where the XInput
                // stack hiccups while SendInput injects), and hidden/virtual pads
                // (HidHide, Steam Input, DS4Windows) are visible ONLY via XInput.
                // No latch: a transient glitch can never park one source for the
                // whole session.
                // Indexed walks: a foreach over the WinRT IReadOnlyList allocates a
                // fresh enumerator on every one of the 250 ticks per second, which
                // is pure Gen0 traffic on the hot path.
                for (int rawIndex = 0; rawIndex < raws.Count; rawIndex++)
                {
                    var raw = raws[rawIndex];
                    try
                    {
                        GamepadSnapshot snap;
                        var gp = GetPad(raw);
                        if (gp != null)
                        {
                            snap = GamepadSnapshot.From(gp.GetCurrentReading(), ReadHome(raw));
                        }
                        else
                        {
                            // No Gamepad wrapper for this device (e.g. DualSense
                            // standalone) — read the raw controller directly.
                            var buffers = ReadRaw(raw);
                            var (cal, map) = GetCalibration(raw, buffers.Axes);
                            snap = GamepadSnapshot.FromRaw(raw, buffers.Buttons, buffers.Switches,
                                buffers.Axes, ReadHome(raw, buffers.Buttons), cal, map);
                        }
                        if (wgiFocused && snap.AnyInput)
                        {
                            chosen = snap;
                            chosenName = raw.DisplayName;
                            inputSource = "WGI";
                            sourceSelected = true;
                            break;
                        }
                        if (!foundIdle)
                        {
                            chosen = snap;
                            chosenName = raw.DisplayName;
                            foundIdle = true;
                        }
                    }
                    catch (Exception ex)
                    {
                        ForgetRawController(raw);
                        LogPollError("WGI device read failed", ex);
                    }
                }

                // XInput fallback: when no WGI device reported input this tick OR our
                // process is unfocused (WGI cannot report real input then — the pad
                // still reads here; XInput state is not window-gated).
                if (!sourceSelected && Native.XInput.Available)
                {
                    for (int i = 0; i < 4; i++)
                    {
                        _xiAttempts++;
                        int xiErr = TryReadXInputDetailed(i, out var snap, out int lastErr);
                        _xiLastError[i] = lastErr;
                        if (xiErr != 0) { _xiReadFails++; continue; }
                        if (!snap.AnyInput) { _xiOkIdle++; continue; }
                        chosen = snap;
                        chosenName = XInputSlotNames[i];
                        inputSource = "XInput";
                        foundIdle = sourceSelected = true;
                        if (_loggedExtras.Add("xinput-slot" + i))
                            App.Log("WGI idle -> using XInput slot " + i + " as the stable input source");
                        break;
                    }
                }

                // Legacy joystick fallback — the LAST source. When Windows.Gaming.Input
                // enumerates NOTHING (GameInput service stopped/disabled on Win11 24H2+:
                // WGI is GameInput-backed) and XInput has no pad to read, fall back to
                // the winmm/DirectInput layer behind joy.cpl so a DualSense still works
                // with Windows' GameInput stack down.
                if (!sourceSelected && raws.Count == 0 &&
                    TryReadLegacy(out GamepadSnapshot legacySnapshot, out string legacyName))
                {
                    chosen = legacySnapshot;
                    chosenName = legacyName;
                    inputSource = "Legacy";
                    foundIdle = true;
                    if (legacySnapshot.AnyInput)
                    {
                        sourceSelected = true;
                    }
                }

                // ── Stick center recalibration ────────────────────────────────
                // A pad that was just plugged in, woken up, re-enabled or reached
                // through another input path can rest off-center; without this the
                // raw offset reads as input and the Mouse mode cursor keeps drifting.
                bool devicePresent = sourceSelected || foundIdle;
                if (inputEnabled && devicePresent)
                {
                    if (_deviceAbsent)
                    {
                        _deviceAbsent = false;
                        _stickCenter.RequestRecenter("pad appeared");
                    }
                    else if (!_lastInputEnabled)
                    {
                        _stickCenter.RequestRecenter("input enabled");
                    }
                    else if (sourceSelected && !SameDevice(inputSource, chosenName))
                    {
                        _stickCenter.RequestRecenter("input source " + inputSource + " (" + chosenName + ")");
                    }
                    if (sourceSelected)
                    {
                        _lastDeviceSource = inputSource;
                        _lastDeviceName = chosenName;
                    }
                    chosen = _stickCenter.Apply(chosen, capture: true);
                }
                else
                {
                    // No pad, or input disabled: the stored bias belongs to no live
                    // device, so the next activation measures a fresh center.
                    _stickCenter.Reset();
                    _deviceAbsent = !devicePresent;
                    if (!devicePresent)
                    {
                        _lastDeviceSource = "";
                        _lastDeviceName = "";
                    }
                }
                _lastInputEnabled = inputEnabled;

                if (sourceSelected)
                {
                    if (inputSource == "WGI") _ticksWgiWin++;
                    else if (inputSource == "Legacy") _ticksLegacyWin++;
                    else _ticksXiWin++;
                }
                else if (foundIdle) _ticksIdleCarried++;
                else _ticksNoSource++;

                // A flip between WGI and XInput mid-session is diagnostic gold when a
                // pad dies in one app type (XInput hiccups while SendInput injects).
                // Rate-limited: one line per actual source change, capped to one per
                // minute so rapid oscillation cannot flood crash.log.
                if (sourceSelected && inputSource != _lastInputSource &&
                    (DateTime.UtcNow - _lastFlipLog).TotalMinutes >= 1)
                {
                    _lastInputSource = inputSource;
                    _lastFlipLog = DateTime.UtcNow;
                    App.Log("input source: " + inputSource + " (pad \"" + chosenName + "\")");
                }

                GamepadSnapshot previous = _last;
                _last = chosen;

                if (sourceSelected)
                {
                    if (chosenName != _lastActivePad)
                    {
                        _lastActivePad = chosenName;
                        App.Log("active pad: \"" + chosenName + "\"");
                    }
                }

                if (inputEnabled || !chosen.Equals(previous))
                    StateChanged?.Invoke(chosen);

                // Probe only while input is DISABLED: once the diagnosis tools did
                // their job, steady-state unfocused sessions (input enabled) should
                // not grow the log. Counters keep accumulating either way; every
                // focus transition dumps them once below.
                if (!wgiFocused && !inputEnabled)
                    RunUnfocusedProbe(raws);
            }
            catch (Exception ex)
            {
                LogPollError("poll failed", ex);
            }
        }

        /// <summary>True when the snapshot's source and pad name match the last
        /// tick that had a selected source (no string allocation per tick).</summary>
        private bool SameDevice(string source, string name) =>
            string.Equals(_lastDeviceSource, source, StringComparison.Ordinal) &&
            string.Equals(_lastDeviceName, name, StringComparison.Ordinal);

        /// <summary>
        /// Last-resort reading through the winmm joystick layer — the SAME stack as
        /// joy.cpl/DirectInput, which keeps working when Windows.Gaming.Input is dead
        /// (GameInput service stopped/disabled → WGI lists zero controllers, and the
        /// shell loses gamepad navigation too). Devices are rescanned at most every
        /// 3 s; readings are throttled to ~125 Hz and the previous snapshot is reused
        /// in between so the mapper still sees a steady state at poll cadence.
        /// </summary>
        private bool TryReadLegacy(out GamepadSnapshot snapshot, out string name)
        {
            snapshot = _lastLegacySnapshot;
            name = "";
            DateTime now = DateTime.UtcNow;

            // Scan on a strict 3 s cadence (a `_legacyDevice == null ||` shortcut here
            // re-enumerated every HID device on each 250 Hz tick while no pad existed).
            if ((now - _lastLegacyScan).TotalSeconds >= 3)
            {
                _lastLegacyScan = now;
                List<Native.LegacyJoystick.Device> found = Native.LegacyJoystick.Enumerate();
                if (found.Count == 0)
                {
                    if (_legacyDevice != null)
                    {
                        App.Log("legacy joysticks: none present -> fallback idle");
                    }
                    _legacyDevice = null;
                    _lastLegacySnapshot = default;
                    return false;
                }
                bool stillPresent = false;
                Native.LegacyJoystick.Device? previous = _legacyDevice;
                if (previous != null)
                {
                    foreach (Native.LegacyJoystick.Device candidate in found)
                    {
                        if (candidate.Id == previous.Id)
                        {
                            stillPresent = true;
                            _legacyDevice = candidate;
                            break;
                        }
                    }
                }
                if (!stillPresent)
                {
                    _legacyDevice = found[0];
                    // Field-verified on a DualSense: the winmm layer reports the sticks in
                    // the generic order (X/Y = left, Z/R = right) but swaps the triggers
                    // (U = R2, V = L2). Two independent roles, never one "layout" flag.
                    bool autoSticks = false;
                    bool autoTriggers = _legacyDevice.SwappedTriggers;
                    bool swapSticks = Settings.AppSettings.Instance.LegacySwapSticks ?? autoSticks;
                    bool swapTriggers = Settings.AppSettings.Instance.LegacySwapTriggers ?? autoTriggers;
                    App.Log("legacy joystick: " + _legacyDevice.Describe() +
                            " sticks=" + (swapSticks ? "swapped" : "standard") +
                            " triggers=" + (swapTriggers ? "swapped" : "standard") +
                            ((Settings.AppSettings.Instance.LegacySwapSticks == null &&
                              Settings.AppSettings.Instance.LegacySwapTriggers == null)
                                ? " (auto)"
                                : " (override from settings.json)"));
                }
            }

            if (_legacyDevice == null)
            {
                snapshot = default;
                return false;
            }
            Native.LegacyJoystick.Device device = _legacyDevice;

            if ((now - _lastLegacyRead).TotalMilliseconds >= 8)
            {
                _lastLegacyRead = now;
                _legacyReads++;
                if (Native.LegacyJoystick.TryRead(device, out Native.LegacyJoystick.Reading reading))
                {
                    _lastLegacyReading = reading;
                    _hasLegacyReading = true;
                    bool swapSticks = Settings.AppSettings.Instance.LegacySwapSticks ?? false;
                    bool swapTriggers = Settings.AppSettings.Instance.LegacySwapTriggers ?? device.SwappedTriggers;
                    _lastLegacySnapshot = GamepadSnapshot.FromLegacy(reading, device.IsSony, swapSticks, swapTriggers);
                }
                else
                {
                    // Vanished between scan and read (unplugged). Keep the 3 s
                    // cadence before rescuing, otherwise a device that keeps
                    // failing would re-enumerate the HID stack every tick.
                    _legacyReadFails++;
                    _legacyDevice = null;
                    _lastLegacyScan = now;
                    _lastLegacySnapshot = default;
                    return false;
                }
            }

            snapshot = _lastLegacySnapshot;
            name = "\"" + device.Name + "\" (legacy)";
            return true;
        }

        /// <summary>
        /// Raw legacy packet for the diagnostics probes. Built only when a probe line
        /// is composed (every few seconds), so the 125 Hz read path stays allocation-free.
        /// </summary>
        private string LegacyRawTrace()
        {
            if (!_hasLegacyReading)
            {
                return "n/a";
            }
            Native.LegacyJoystick.Reading raw = _lastLegacyReading;
            return "x=" + raw.RawX + " y=" + raw.RawY + " z=" + raw.RawZ +
                   " r=" + raw.RawR + " u=" + raw.RawU + " v=" + raw.RawV +
                   " b=0x" + raw.Buttons.ToString("X4") +
                   " pov=" + (raw.PovCentered ? "c" : raw.PovHundredths.ToString());
        }

        /// <summary>Reads one XInput slot, converting to a snapshot and returning the
        /// raw XInput error code (0 = ok) plus the DLL-level lastError for probes.</summary>
        private static DateTime _lastReadFaultLog = DateTime.MinValue;   // rate limit for read-fault lines

        private static int TryReadXInputDetailed(int slot, out GamepadSnapshot snapshot, out int lastErr)
        {
            snapshot = default;
            lastErr = 0;
            try
            {
                var state = new Native.XInput.XINPUT_STATE();
                int err = Native.XInput.GetState(slot, ref state);
                if (err != 0) { lastErr = err; return err; }
                snapshot = GamepadSnapshot.FromXInput(state);
                return 0;
            }
            catch (Exception ex)
            {
                lastErr = -1;   // thrown, not an XInput error code — see fault line
                var now = DateTime.UtcNow;
                if ((now - _lastReadFaultLog).TotalSeconds >= 5)
                {
                    _lastReadFaultLog = now;
                    App.Log("xinput slot " + slot + " read fault: " + ex.GetType().Name +
                            " (" + ex.Message + ")");
                }
                return -1;
            }
        }

        /// <summary>
        /// True when a window of THIS process owns the foreground. WGI readings are
        /// OS-gated on the calling process owning focus — unfocused they arrive
        /// rest-valued/frozen, so the poll loop consults XInput instead (XInput is
        /// process-independent). Cheap call on the poll thread, no thread affinity.
        /// </summary>
        internal static bool IsOwnWindowForeground()
        {
            try
            {
                Native.NativeMethods.GetWindowThreadProcessId(
                    Native.NativeMethods.GetForegroundWindow(), out uint owner);
                return owner != 0 && owner == GetCurrentProcessId();
            }
            catch { return false; }
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern uint GetCurrentProcessId();

        /// <summary>
        /// While unfocused: every 5 s (first 90 probes only) dump what EVERY reading
        /// path sees for the foreground-foreign pad — WGI raw reading, the raw
        /// buttons/axes arrays, and every available XInput runtime — so crash.log
        /// shows which path is frozen, erroring, or silent instead of a guess.
        /// </summary>
        private void RunUnfocusedProbe(System.Collections.Generic.IReadOnlyList<
            Windows.Gaming.Input.RawGameController> raws)
        {
            var now = DateTime.UtcNow;
            if (_unfocusedProbeBudget <= 0 ||
                (now - _lastUnfocusedProbe).TotalSeconds < 5) return;
            _lastUnfocusedProbe = now;
            _unfocusedProbeBudget--;

            string wgiSummary = "(no WGI controllers)";
            if (raws.Count > 0)
            {
                var parts = new List<string>();
                for (int rawIndex = 0; rawIndex < raws.Count; rawIndex++)
                {
                    var raw = raws[rawIndex];
                    try
                    {
                        var buffers = ReadRaw(raw);
                        int pressed = 0;
                        for (int i = 0; i < buffers.Buttons.Length; i++)
                            if (buffers.Buttons[i]) pressed++;
                        var axes = new List<string>();
                        for (int i = 0; i < buffers.Axes.Length; i++)
                            axes.Add(buffers.Axes[i].ToString("0.00"));
                        parts.Add("\"" + raw.DisplayName + "\" down=" + pressed +
                                  "/" + buffers.Buttons.Length + " axes=[" + string.Join(",", axes) + "]");
                    }
                    catch (Exception ex)
                    {
                        parts.Add("\"" + raw.DisplayName + "\" read failed: " + ex.Message);
                    }
                }
                wgiSummary = string.Join(" | ", parts);
            }

            string xinputSummary;
            if (Native.XInput.Available)
            {
                var slots = new List<string>();
                for (int i = 0; i < 4; i++)
                {
                    int err;
                    try { err = Native.XInput.GetState(i, ref _probeState); }
                    catch (Exception ex)
                    {
                        slots.Add("slot " + i + ": READ FAULT " + ex.GetType().Name + " (" + ex.Message + ")");
                        continue;
                    }
                    if (err != 0)
                    {
                        slots.Add("slot " + i + ": err " + err);
                        continue;
                    }
                    int pressed = 0;
                    for (int bit = 0; bit < 12; bit++)
                        if ((_probeState.Game.wButtons & (1 << bit)) != 0) pressed++;
                    slots.Add("slot " + i + ": packet " + _probeState.dwPacketNumber +
                              " btn=0x" + _probeState.Game.wButtons.ToString("X4") +
                              " LX=" + _probeState.Game.sThumbLX +
                              " LY=" + _probeState.Game.sThumbLY +
                              " RX=" + _probeState.Game.sThumbRX +
                              " RY=" + _probeState.Game.sThumbRY +
                              " LT=" + _probeState.Game.bLeftTrigger +
                              " RT=" + _probeState.Game.bRightTrigger);
                }
                xinputSummary = string.Join(", ", slots);
            }
            else
            {
                // per-DLL ground truth: which runtime failed with which exception
                xinputSummary = "no XInput runtime — " + string.Join("; ", Native.XInput.DescribeProbe());
            }

            App.Log("unfocused probe: wgi[" + wgiSummary + "] xinput[" + xinputSummary + "] " +
                        OutcomeTrace() + " legacyraw[" + LegacyRawTrace() + "] mapper[" +
                        (MapperStateProbe?.Invoke() ?? "n/a") + "]");
        }

        private Native.XInput.XINPUT_STATE _probeState = new();

        // ── Poll outcome distribution (cumulative since launch; dumped by the
        // unfocused probe) — distinguishes "XInput read errors" from "XInput ok
        // but AnyInput false" from "WGI idle zeros carried the tick".
        private long _ticksWgiWin, _ticksXiWin, _ticksIdleCarried, _ticksNoSource;
        private long _ticksLegacyWin;
        private long _xiAttempts, _xiReadFails, _xiOkIdle;
        private readonly int[] _xiLastError = new int[4];

        /// <summary>Compact per-tick outcome counters for the unfocused probe.</summary>
        private string OutcomeTrace()
        {
            string errs = "";
            for (int i = 0; i < 4; i++)
                errs += (i > 0 ? "," : "") + _xiLastError[i];
            return "ticks[wgi=" + _ticksWgiWin + " xi=" + _ticksXiWin +
                   " legacy=" + _ticksLegacyWin +
                   " idle=" + _ticksIdleCarried + " none=" + _ticksNoSource +
                   "] xread[tries=" + _xiAttempts + " fail=" + _xiReadFails +
                   " okIdle=" + _xiOkIdle + " lastErr[" + errs + "]]" +
                   " legacyread[tries=" + _legacyReads + " fail=" + _legacyReadFails + "]" +
                   " " + PacingTrace();
        }

        private void LogPollError(string context, Exception ex)
        {
            string error = context + " — " + ex.GetType().Name + ": " + ex.Message;
            var now = DateTime.UtcNow;
            if (error == _lastPollError && (now - _lastPollErrorLog).TotalMinutes < 1) return;
            _lastPollError = error;
            _lastPollErrorLog = now;
            App.Log("poll error: " + error);
        }

        /// <summary>
        /// Best-effort PS/Xbox home-button detection: DualSense/DualShock expose the
        /// PS button (and mic mute) as extra raw buttons beyond the standard 14.
        /// Buttons with a label (paddles etc.) are ignored; unlabeled extras count as
        /// Home. Each candidate index is logged once so crash.log shows ground truth.
        /// </summary>
        private static readonly HashSet<string> _loggedExtras = new();
        private readonly Dictionary<Windows.Gaming.Input.RawGameController, RawReadingBuffers> _rawBuffers = new();

        private bool ReadHome(Windows.Gaming.Input.RawGameController raw)
        {
            if (raw.ButtonCount <= 14) return false;
            var buffers = ReadRaw(raw);
            return ReadHome(raw, buffers.Buttons);
        }

        private static bool ReadHome(Windows.Gaming.Input.RawGameController raw, bool[] buttons)
        {
            // one-time dump of extra button labels for this pad (crash.log ground truth)
            if (_loggedExtras.Add(raw.DisplayName + "#labels"))
            {
                var lbls = new List<string>();
                for (int i = 14; i < buttons.Length; i++)
                    lbls.Add(i + "=" + raw.GetButtonLabel(i));
                App.Log("extra buttons on \"" + raw.DisplayName + "\": " + string.Join(",", lbls));
            }
            bool any = false;
            for (int i = 14; i < buttons.Length; i++)
            {
                var label = raw.GetButtonLabel(i);
                if (label != Windows.Gaming.Input.GameControllerButtonLabel.None) continue;
                if (buttons[i])
                {
                    any = true;
                    string key = raw.DisplayName + "#press" + i;
                    if (_loggedExtras.Add(key))
                        App.Log("PS/Xbox (home) candidate: raw button " + i + " on \"" + raw.DisplayName + "\"");
                }
            }
            return any;
        }

        private readonly Dictionary<Windows.Gaming.Input.RawGameController, AxisCalibration> _calibrations = new();
        private readonly Dictionary<Windows.Gaming.Input.RawGameController, RawButtonMap> _buttonMaps = new();

        private (AxisCalibration cal, RawButtonMap map) GetCalibration(
            Windows.Gaming.Input.RawGameController raw,
            double[] axes)
        {
            if (_calibrations.TryGetValue(raw, out var existing))
                return (existing, _buttonMaps[raw]);
            var cal = new AxisCalibration((double[])axes.Clone());
            var map = RawButtonMap.Detect(raw);
            _calibrations[raw] = cal;
            _buttonMaps[raw] = map;
            // one-time ground-truth dump: ALL button labels + axis neutrals
            var lbls = new List<string>();
            for (int i = 0; i < raw.ButtonCount; i++)
                lbls.Add(i + "=" + raw.GetButtonLabel(i));
            App.Log("button labels \"" + raw.DisplayName + "\": " + string.Join(",", lbls));
            App.Log("raw axis calibration \"" + raw.DisplayName + "\": neutral=[" +
                    string.Join(",", System.Linq.Enumerable.Select(axes, a => a.ToString("0.00"))) + "] map=" +
                    (map == RawButtonMap.Sony ? "Sony" : "Generic"));
            return (cal, map);
        }

        private Windows.Gaming.Input.Gamepad? GetPad(Windows.Gaming.Input.RawGameController raw)
        {
            if (_padCache.TryGetValue(raw, out var cached))
                return cached;
            var gp = Windows.Gaming.Input.Gamepad.FromGameController(raw);
            _padCache[raw] = gp; // cache null too; otherwise raw-only pads log and probe at polling frequency
            if (gp == null) App.Log("no Gamepad wrapper for \"" + raw.DisplayName + "\" -> raw reading path");
            return gp;
        }

        private RawReadingBuffers ReadRaw(Windows.Gaming.Input.RawGameController raw)
        {
            if (!_rawBuffers.TryGetValue(raw, out var buffers))
            {
                buffers = new RawReadingBuffers(raw);
                _rawBuffers[raw] = buffers;
            }
            raw.GetCurrentReading(buffers.Buttons, buffers.Switches, buffers.Axes);
            return buffers;
        }

        private void ClearDeviceCaches()
        {
            _padCache.Clear();
            _calibrations.Clear();
            _buttonMaps.Clear();
            _rawBuffers.Clear();
            _legacyDevice = null;
            _lastLegacySnapshot = default;
            _lastLegacyScan = DateTime.MinValue;
            // Device caches are rebuilt after a controller list change or a HidHide
            // claim/release: the pad that comes back may rest anywhere, so measure
            // its center again before trusting the sticks.
            _stickCenter.RequestRecenter("device caches reset");
            _lastDeviceSource = "";
            _lastDeviceName = "";
            // The WGI-vs-XInput source choice is made fresh on every poll tick —
            // device-list churn can never strand a previously chosen source.
        }

        private void ForgetRawController(Windows.Gaming.Input.RawGameController raw)
        {
            _padCache.Remove(raw);
            _calibrations.Remove(raw);
            _buttonMaps.Remove(raw);
            _rawBuffers.Remove(raw);
        }

        /// <summary>Live per-controller readings for the input monitor window.</summary>
        public System.Collections.Generic.List<string> MonitorLines()
        {
            var lines = new System.Collections.Generic.List<string>
            {
                "input path: " + (_lastActivePad.StartsWith("XInput")
                    ? "XINPUT (unfocused fallback)"
                    : _lastActivePad.EndsWith("(legacy)")
                        ? "LEGACY joystick (winmm/DirectInput)"
                        : "WGI"),
                "wgi readings active: " + (IsOwnWindowForeground() ? "yes (our window focused)" : "no (another app focused)"),
                ""
            };
            var raws = Windows.Gaming.Input.RawGameController.RawGameControllers;
            if (raws.Count == 0)
            {
                lines.Add("no WGI controllers");
                return lines;
            }
            foreach (var raw in raws)
            {
                var buttons = new bool[raw.ButtonCount];
                var switches = new Windows.Gaming.Input.GameControllerSwitchPosition[raw.SwitchCount];
                var axes = new double[raw.AxisCount];
                raw.GetCurrentReading(buttons, switches, axes);
                int pressed = 0;
                for (int i = 0; i < buttons.Length; i++) if (buttons[i]) pressed++;
                string axesStr = "";
                for (int i = 0; i < axes.Length; i++)
                    axesStr += (i > 0 ? " " : "") + axes[i].ToString("+0.00;-0.00");
                lines.Add("\"" + raw.DisplayName + "\"");
                lines.Add("  buttons down: " + pressed + "/" + raw.ButtonCount + "   axes: " + axesStr);
            }
            lines.Add("");
            if (_legacyDevice != null)
            {
                lines.Add("legacy joystick: " + _legacyDevice.Describe());
                lines.Add("  raw " + LegacyRawTrace());
            }
            if (Native.XInput.Available)
            {
                for (int i = 0; i < 4; i++)
                {
                    var st = new Native.XInput.XINPUT_STATE();
                    int err = Native.XInput.GetState(i, ref st);
                    if (err != 0) { lines.Add("XInput " + i + ": —"); continue; }
                    lines.Add("XInput " + i + ": packet " + st.dwPacketNumber +
                              "  LX=" + (st.Game.sThumbLX / 32768.0).ToString("+0.00;-0.00") +
                              " LY=" + (st.Game.sThumbLY / 32768.0).ToString("+0.00;-0.00") +
                              " RX=" + (st.Game.sThumbRX / 32768.0).ToString("+0.00;-0.00") +
                              " RY=" + (st.Game.sThumbRY / 32768.0).ToString("+0.00;-0.00") +
                              " btn=0x" + st.Game.wButtons.ToString("X4") +
                              " LT=" + st.Game.bLeftTrigger + " RT=" + st.Game.bRightTrigger);
                }
            }
            else
            {
                lines.Add("XInput: not available");
            }
            return lines;
        }

        /// <summary>One-shot state dump for the tray diagnostics item.</summary>
        public string[] Diagnostics()
        {
            var raws = Windows.Gaming.Input.RawGameController.RawGameControllers;
            var lines = new List<string>
            {
                "RawGameControllers: " + raws.Count,
                "Gamepad wrappers: " + Windows.Gaming.Input.Gamepad.Gamepads.Count,
                "Legacy joysticks: " + Native.LegacyJoystick.Enumerate().Count
            };
            foreach (var r in raws)
            {
                string extras = "";
                if (r.ButtonCount > 14)
                {
                    var lbls = new List<string>();
                    for (uint i = 14; i < r.ButtonCount; i++)
                        lbls.Add(i + "=" + r.GetButtonLabel((int)i));
                    extras = " extras: " + string.Join(",", lbls);
                }
                lines.Add("  - \"" + r.DisplayName + "\" [" + r.ButtonCount + "btn/" + r.AxisCount + "ax]" + extras);
            }
            lines.Add("XInput available: " + Native.XInput.Available +
                      (_lastActivePad.StartsWith("XInput") ? " (IN USE — WGI reads idle)" : ""));
            lines.Add("last snapshot: " + _last.Summary);
            lines.Add(_stickCenter.Describe());
            lines.Add(PacingTrace());
            return lines.ToArray();
        }

        public void Dispose()
        {
            _stop = true;
            try { _pollThread.Join(200); } catch { }
        }

        private sealed class RawReadingBuffers
        {
            public bool[] Buttons { get; }
            public Windows.Gaming.Input.GameControllerSwitchPosition[] Switches { get; }
            public double[] Axes { get; }

            public RawReadingBuffers(Windows.Gaming.Input.RawGameController raw)
            {
                Buttons = new bool[raw.ButtonCount];
                Switches = new Windows.Gaming.Input.GameControllerSwitchPosition[raw.SwitchCount];
                Axes = new double[raw.AxisCount];
            }
        }
    }

    /// <summary>
    /// Per-device raw axis information. Windows.Gaming.Input guarantees raw axis
    /// values in [0..1], so centered axes must use the API-defined 0.5 center rather
    /// than a single startup reading that may still contain transient device data.
    /// The captured values are retained only to distinguish idle trigger axes on
    /// unknown raw-controller layouts.
    /// </summary>
    public sealed class AxisCalibration
    {
        private readonly double[] _neutral;

        public AxisCalibration(double[] neutralAtCapture) => _neutral = neutralAtCapture;

        public double NeutralOf(int axis) => axis < _neutral.Length ? _neutral[axis] : 0;

        public double NormalizeCentered(int axis, double value)
        {
            if (axis >= _neutral.Length) return 0;
            return Math.Clamp((value - 0.5) * 2.0, -1, 1);
        }
    }

    /// <summary>
    /// True raw-button mapping for the DualSense exposed by Windows (Sony order,
    /// NOT XInput order): 0=Square 1=Cross 2=Circle 3=Triangle 4=L1 5=R1 6=L2 7=R2
    /// 8=Create 9=Options 10=L3 11=R3 12=PS 13=Touchpad 14=Mic; dpad = hat switch.
    /// Generic fallback matches the virtual Xbox pad (0=A 1=B 2=X 3=Y 4=LB 5=RB
    /// 6=View 7=Menu 8=LS 9=RS 10-13=dpad).
    /// </summary>
    internal sealed class RawButtonMap
    {
        public int A, B, X, Y, LB, RB, LS, RS, View, Menu;
        public int[] DPad = new int[4];   // Up Down Left Right (button indices)

        // raw axis indices — layouts differ per device family
        public int LX, LY, RX, RY, LTA, RTA;

        public static readonly RawButtonMap Generic = new()
        {
            A = 0, B = 1, X = 2, Y = 3,
            LB = 4, RB = 5,
            View = 6, Menu = 7,
            LS = 8, RS = 9,
            DPad = new[] { 10, 11, 12, 13 },
            // XInput-compatible HID ordering (physical Xbox): sticks 0/1 + 4/5,
            // analog triggers on axes 2/3 (rest at 0, raw passthrough)
            LX = 0, LY = 1, RX = 4, RY = 5, LTA = 2, RTA = 3
        };

        public static readonly RawButtonMap Sony = new()
        {
            A = 1, B = 2, X = 0, Y = 3,          // Cross, Circle, Square, Triangle
            LB = 4, RB = 5,
            LS = 10, RS = 11,
            View = 8, Menu = 9,                  // Create, Options
            DPad = new[] { -1, -1, -1, -1 },     // dpad = hat switch, not buttons
            // DualSense (user-measured): LX=0 LY=1 RX=2 LT=3 RT=4 RY=5
            LX = 0, LY = 1, RX = 2, RY = 5, LTA = 3, RTA = 4
        };

        public static RawButtonMap Detect(Windows.Gaming.Input.RawGameController raw)
        {
            // DualSense/DualShock: raw button 6 = L2-as-button with no WGI label,
            // while Xbox-like pads have label Back/View at index 6
            if (raw.ButtonCount > 6 && raw.GetButtonLabel(6) == Windows.Gaming.Input.GameControllerButtonLabel.None)
                return Sony;
            return Generic;
        }
    }

    /// <summary>Immutable snapshot of one gamepad reading.</summary>
    public readonly struct GamepadSnapshot : IEquatable<GamepadSnapshot>
    {
        public readonly double LX, LY, RX, RY;           // -1..1
        public readonly bool A, B, X, Y;
        public readonly bool LB, RB, LS, RS;
        public readonly bool DUp, DDown, DLeft, DRight;
        public readonly bool View, Menu;
        public readonly bool Home;   // PS/Xbox center button (best-effort detection)

        public readonly double LeftTrigger;   // 0..1
        public readonly double RightTrigger;  // 0..1

        public GamepadSnapshot(
            double lx, double ly, double rx, double ry,
            bool a, bool b, bool x, bool y,
            bool lb, bool rb, bool ls, bool rs,
            bool dUp, bool dDown, bool dLeft, bool dRight,
            bool view, bool menu,
            double lt, double rt,
            bool home = false)
        {
            LX = lx; LY = ly; RX = rx; RY = ry;
            A = a; B = b; X = x; Y = y;
            LB = lb; RB = rb; LS = ls; RS = rs;
            DUp = dUp; DDown = dDown; DLeft = dLeft; DRight = dRight;
            View = view; Menu = menu;
            Home = home;
            LeftTrigger = lt; RightTrigger = rt;
        }

        public bool AnyInput =>
            Math.Abs(LX) > 0.02 || Math.Abs(LY) > 0.02 || Math.Abs(RX) > 0.02 || Math.Abs(RY) > 0.02 ||
            A || B || X || Y || LB || RB || LS || RS ||
            DUp || DDown || DLeft || DRight || View || Menu || Home ||
            LeftTrigger > 0.1 || RightTrigger > 0.1;

        /// <summary>Compact one-line trace of everything currently active (for crash.log).</summary>
        public string Summary
        {
            get
            {
                var parts = new List<string>();
                void AddIf(string n, bool v) { if (v) parts.Add(n); }
                AddIf("A", A); AddIf("B", B); AddIf("X", X); AddIf("Y", Y);
                AddIf("LB", LB); AddIf("RB", RB); AddIf("LS", LS); AddIf("RS", RS);
                AddIf("DUp", DUp); AddIf("DDown", DDown); AddIf("DLeft", DLeft); AddIf("DRight", DRight);
                AddIf("View", View); AddIf("Menu", Menu); AddIf("Home", Home);
                if (LeftTrigger > 0.1) parts.Add("LT=" + LeftTrigger.ToString("0.0"));
                if (RightTrigger > 0.1) parts.Add("RT=" + RightTrigger.ToString("0.0"));
                if (Math.Abs(LX) > 0.05) parts.Add("LX=" + LX.ToString("0.00"));
                if (Math.Abs(LY) > 0.05) parts.Add("LY=" + LY.ToString("0.00"));
                if (Math.Abs(RX) > 0.05) parts.Add("RX=" + RX.ToString("0.00"));
                if (Math.Abs(RY) > 0.05) parts.Add("RY=" + RY.ToString("0.00"));
                return parts.Count == 0 ? "(idle)" : string.Join(" ", parts);
            }
        }

        public static double Deadzone = 0.005;

        /// <summary>
        /// Raw-controller reading for devices the Gamepad wrapper cannot wrap
        /// (DualSense standalone). Sony and generic button/axis layouts are handled
        /// separately, while WGI's normalized [0..1] axis range is mapped here.
        /// </summary>
        internal static GamepadSnapshot FromRaw(
            Windows.Gaming.Input.RawGameController raw,
            bool[] buttons,
            Windows.Gaming.Input.GameControllerSwitchPosition[] switches,
            double[] axes,
            bool home,
            AxisCalibration cal,
            RawButtonMap map)
        {
            double Axis(int i)
            {
                if (i >= axes.Length) return 0;
                double v = cal.NormalizeCentered(i, axes[i]);
                double dz = Deadzone;
                return Math.Abs(v) < dz ? 0 : (v - Math.Sign(v) * dz) / (1.0 - dz);
            }
            double Clamp01(double v) => Math.Clamp(v, 0, 1);
            bool B(int i) => i >= 0 && i < buttons.Length && buttons[i];

            // dpad: buttons on generic/XInput-like pads, hat switch on Sony layout
            bool dUp, dDown, dLeft, dRight;
            if (raw.SwitchCount > 0)
            {
                var pos = switches[0];
                dUp    = pos == Windows.Gaming.Input.GameControllerSwitchPosition.Up ||
                         pos == Windows.Gaming.Input.GameControllerSwitchPosition.UpRight ||
                         pos == Windows.Gaming.Input.GameControllerSwitchPosition.UpLeft;
                dDown  = pos == Windows.Gaming.Input.GameControllerSwitchPosition.Down ||
                         pos == Windows.Gaming.Input.GameControllerSwitchPosition.DownRight ||
                         pos == Windows.Gaming.Input.GameControllerSwitchPosition.DownLeft;
                dLeft  = pos == Windows.Gaming.Input.GameControllerSwitchPosition.Left ||
                         pos == Windows.Gaming.Input.GameControllerSwitchPosition.UpLeft ||
                         pos == Windows.Gaming.Input.GameControllerSwitchPosition.DownLeft;
                dRight = pos == Windows.Gaming.Input.GameControllerSwitchPosition.Right ||
                         pos == Windows.Gaming.Input.GameControllerSwitchPosition.UpRight ||
                         pos == Windows.Gaming.Input.GameControllerSwitchPosition.DownRight;
            }
            else
            {
                dUp    = B(map.DPad[0]);
                dDown  = B(map.DPad[1]);
                dLeft  = B(map.DPad[2]);
                dRight = B(map.DPad[3]);
            }

            // trigger axes come from the device map (rest at 0, raw [0..1]);
            // unknown layouts fall back to a captured-neutral probe
            int ltAxis = map.LTA, rtAxis = map.RTA;
            if (ltAxis < 0 || ltAxis >= axes.Length || rtAxis < 0 || rtAxis >= axes.Length)
            {
                ltAxis = rtAxis = -1;
                for (int i = 0; i < raw.AxisCount && rtAxis < 0; i++)
                {
                    if (cal.NeutralOf(i) < 0.25)
                    {
                        if (ltAxis < 0) ltAxis = i; else rtAxis = i;
                    }
                }
                if (ltAxis < 0 || rtAxis < 0) { ltAxis = 3; rtAxis = 4; }
            }
            double lt = Clamp01(axes[ltAxis]);
            double rt = Clamp01(axes[rtAxis]);
            return new GamepadSnapshot(
                Axis(map.LX), -Axis(map.LY),
                Axis(map.RX), -Axis(map.RY),
                B(map.A), B(map.B), B(map.X), B(map.Y),
                B(map.LB), B(map.RB),
                B(map.LS), B(map.RS),
                dUp, dDown, dLeft, dRight,
                B(map.View), B(map.Menu),
                lt, rt,
                home);
        }

        /// <summary>XInput fallback converter (virtual Xbox pad from DS4Windows/Steam).</summary>
        public static GamepadSnapshot FromXInput(Native.XInput.XINPUT_STATE st)
        {
            double dz = Deadzone;
            // Divide BEFORE any Math.Abs/Math.Sign: Math.Abs(short.MinValue) throws
            // OverflowException ("negating the minimum value"), which killed every
            // read whose stick sat exactly on the full left/down rail (-32768).
            // As double this is just -1.0 and safe for the whole range.
            double Axis(short v)
            {
                double f = v / 32768.0;
                return Math.Abs(f) < dz ? 0 : (f - Math.Sign(f) * dz) / (1.0 - dz);
            }
            ushort b = st.Game.wButtons;
            return new GamepadSnapshot(
                Axis(st.Game.sThumbLX), Axis(st.Game.sThumbLY),
                Axis(st.Game.sThumbRX), Axis(st.Game.sThumbRY),
                (b & Native.XInput.BTN_A) != 0,
                (b & Native.XInput.BTN_B) != 0,
                (b & Native.XInput.BTN_X) != 0,
                (b & Native.XInput.BTN_Y) != 0,
                (b & Native.XInput.LEFT_SHOULDER) != 0,
                (b & Native.XInput.RIGHT_SHOULDER) != 0,
                (b & Native.XInput.LEFT_THUMB) != 0,
                (b & Native.XInput.RIGHT_THUMB) != 0,
                (b & Native.XInput.DPAD_UP) != 0,
                (b & Native.XInput.DPAD_DOWN) != 0,
                (b & Native.XInput.DPAD_LEFT) != 0,
                (b & Native.XInput.DPAD_RIGHT) != 0,
                (b & Native.XInput.BACK) != 0,
                (b & Native.XInput.START) != 0,
                st.Game.bLeftTrigger / 255.0,
                st.Game.bRightTrigger / 255.0,
                home: false);   // Xbox guide button is not exposed by XInput
        }

        public static GamepadSnapshot From(Windows.Gaming.Input.GamepadReading r, bool home = false)
        {
            double dz = Deadzone;
            double Axis(double v) => Math.Abs(v) < dz ? 0 : (v - Math.Sign(v) * dz) / (1.0 - dz);

            return new GamepadSnapshot(
                Axis(r.LeftThumbstickX), Axis(r.LeftThumbstickY),
                Axis(r.RightThumbstickX), Axis(r.RightThumbstickY),
                (r.Buttons & Windows.Gaming.Input.GamepadButtons.A) != 0,
                (r.Buttons & Windows.Gaming.Input.GamepadButtons.B) != 0,
                (r.Buttons & Windows.Gaming.Input.GamepadButtons.X) != 0,
                (r.Buttons & Windows.Gaming.Input.GamepadButtons.Y) != 0,
                (r.Buttons & Windows.Gaming.Input.GamepadButtons.LeftShoulder) != 0,
                (r.Buttons & Windows.Gaming.Input.GamepadButtons.RightShoulder) != 0,
                (r.Buttons & Windows.Gaming.Input.GamepadButtons.LeftThumbstick) != 0,
                (r.Buttons & Windows.Gaming.Input.GamepadButtons.RightThumbstick) != 0,
                (r.Buttons & Windows.Gaming.Input.GamepadButtons.DPadUp) != 0,
                (r.Buttons & Windows.Gaming.Input.GamepadButtons.DPadDown) != 0,
                (r.Buttons & Windows.Gaming.Input.GamepadButtons.DPadLeft) != 0,
                (r.Buttons & Windows.Gaming.Input.GamepadButtons.DPadRight) != 0,
                (r.Buttons & Windows.Gaming.Input.GamepadButtons.View) != 0,
                (r.Buttons & Windows.Gaming.Input.GamepadButtons.Menu) != 0,
                r.LeftTrigger, r.RightTrigger, home);
        }

        /// <summary>
        /// Legacy (winmm/DirectInput) converter — same reading layer as joy.cpl.
        /// Axis roles follow the Windows HID joystick layout: X/Y = left stick,
        /// Z/R = right stick, U/V = triggers/sliders, POV hat = d-pad. Legacy/HID Y
        /// grows DOWNWARD, while every snapshot converter is positive-up, so both
        /// stick Y axes are flipped here (one orientation per button name, always).
        /// Sony pads report HID button order (Square first), Xbox-like pads the
        /// generic order; triggers may arrive as buttons instead of axes.
        /// </summary>
        internal static GamepadSnapshot FromLegacy(
            Native.LegacyJoystick.Reading reading,
            bool sonyButtons,
            bool swapSticks,
            bool swapTriggers)
        {
            double dz = Deadzone;
            double Axis(double v) => Math.Abs(v) < dz ? 0 : (v - Math.Sign(v) * dz) / (1.0 - dz);
            uint buttons = reading.Buttons;
            bool Pressed(uint index) => index < 32 && (buttons & (1u << (int)index)) != 0;

            bool a;
            bool b;
            bool x;
            bool y;
            bool lb;
            bool rb;
            bool ls;
            bool rs;
            bool view;
            bool menu;
            bool home;
            if (sonyButtons)
            {
                // HID order: 0=Square 1=Cross 2=Circle 3=Triangle 4=L1 5=R1
                // 6=L2 7=R2 8=Create 9=Options 10=L3 11=R3 12=PS 13=Touchpad
                x = Pressed(0);
                a = Pressed(1);
                b = Pressed(2);
                y = Pressed(3);
                lb = Pressed(4);
                rb = Pressed(5);
                view = Pressed(8);
                menu = Pressed(9);
                ls = Pressed(10);
                rs = Pressed(11);
                home = Pressed(12);
            }
            else
            {
                // Generic HID/Xbox-ish: 0=A 1=B 2=X 3=Y 4=LB 5=RB 6=View 7=Menu 8=LS 9=RS
                a = Pressed(0);
                b = Pressed(1);
                x = Pressed(2);
                y = Pressed(3);
                lb = Pressed(4);
                rb = Pressed(5);
                view = Pressed(6);
                menu = Pressed(7);
                ls = Pressed(8);
                rs = Pressed(9);
                home = false;
            }

            // Trigger roles: swapTriggers means the device reports U as R2 and V as L2
            // (DualSense default on this layer); the standard order is U = L2, V = R2.
            // Pads that expose no trigger axis use the L2/R2 buttons instead.
            double lt;
            double rt;
            if (reading.HasU && reading.HasV)
            {
                lt = swapTriggers ? reading.UnipolarV : reading.UnipolarU;
                rt = swapTriggers ? reading.UnipolarU : reading.UnipolarV;
            }
            else if (reading.HasU)
            {
                lt = reading.UnipolarU;
                rt = Pressed(7) ? 1.0 : 0.0;
            }
            else
            {
                lt = Pressed(6) ? 1.0 : 0.0;
                rt = Pressed(7) ? 1.0 : 0.0;
            }

            // POV hat in hundredths of a degree, 0 = up, clockwise. A ±4500 window
            // around each cardinal lets diagonals light two directions at once.
            bool dUp = false;
            bool dDown = false;
            bool dLeft = false;
            bool dRight = false;
            if (reading.HasPov && !reading.PovCentered)
            {
                int pov = (int)reading.PovHundredths;
                dUp = pov >= 31500 || pov <= 4500;
                dRight = pov >= 4500 && pov <= 13500;
                dDown = pov >= 13500 && pov <= 22500;
                dLeft = pov >= 22500 && pov <= 31500;
            }

            // Stick roles: the standard order is X/Y = left stick, Z/R = right stick, which
            // is what a DualSense reports on this layer (field-verified); swapSticks exists
            // for pads/drivers that invert the pairs. Both Y axes are negated below because
            // HID/legacy Y grows downward while the snapshot is positive-up.
            double leftX = swapSticks ? reading.AxisZ : reading.AxisX;
            double leftY = swapSticks ? reading.AxisR : reading.AxisY;
            double rightX = swapSticks ? reading.AxisX : (reading.HasZ ? reading.AxisZ : 0);
            double rightY = swapSticks ? reading.AxisY : (reading.HasR ? reading.AxisR : 0);

            return new GamepadSnapshot(
                Axis(leftX), Axis(-leftY),
                Axis(rightX), Axis(-rightY),
                a, b, x, y, lb, rb, ls, rs,
                dUp, dDown, dLeft, dRight,
                view, menu, lt, rt, home);
        }

        /// <summary>Copy of this snapshot with the four stick axes replaced — used by
        /// the stick-center calibration to apply its bias to a reading.</summary>
        internal GamepadSnapshot WithSticks(double lx, double ly, double rx, double ry) =>
            new(lx, ly, rx, ry,
                A, B, X, Y, LB, RB, LS, RS,
                DUp, DDown, DLeft, DRight, View, Menu,
                LeftTrigger, RightTrigger, Home);

        public bool Equals(GamepadSnapshot other) =>
            LX == other.LX && LY == other.LY && RX == other.RX && RY == other.RY &&
            A == other.A && B == other.B && X == other.X && Y == other.Y &&
            LB == other.LB && RB == other.RB && LS == other.LS && RS == other.RS &&
            DUp == other.DUp && DDown == other.DDown && DLeft == other.DLeft && DRight == other.DRight &&
            View == other.View && Menu == other.Menu && Home == other.Home &&
            LeftTrigger == other.LeftTrigger && RightTrigger == other.RightTrigger;
    }
}
