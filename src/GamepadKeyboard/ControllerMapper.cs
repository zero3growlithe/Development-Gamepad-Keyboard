using System;
using System.Collections.Generic;
using System.Diagnostics;
using GamepadKeyboard.Input;
using GamepadKeyboard.Keyboard;
using GamepadKeyboard.Native;
using GamepadKeyboard.Settings;

namespace GamepadKeyboard
{
    /// <summary>
    /// Translates gamepad snapshots into keyboard / mouse actions.
    /// All pad buttons go through an action table resolved from the active
    /// KeyboardProfile or MouseProfile, so every button is remappable.
    /// Owns enable/disable state (mappable) for using the pad inside games.
    /// </summary>
    public sealed class ControllerMapper
    {
        private readonly InputSender _sender = new();
        private readonly KeyboardLayout _layout;
        private readonly Stopwatch _cursorClock = Stopwatch.StartNew();
        private GamepadSnapshot _lastProcessed;                    // last snapshot Process() consumed
        private double _lastMouseDx, _lastMouseDy;                 // last cursor deltas sent (mouse mode)

        // ── Pointer pacing (Mouse mode) ────────────────────────────────────────
        // The per-tick cursor delta used to be moveX * speed, i.e. the pointer
        // speed was the stick deflection times however many ticks the poll loop
        // managed to run. A late tick (GC, a busy CPU, Windows' timer coalescing)
        // therefore *lost* motion and the cursor crawled for a moment. The delta is
        // now normalised by the measured tick interval — the tuned average speed is
        // unchanged, only the stalls are compensated — and the fractional pixel is
        // carried over so slow deflections do not round away to zero.
        private readonly Stopwatch _mouseClock = Stopwatch.StartNew();
        private bool _mouseTickInitialized;
        private double _lastMouseTickSeconds;
        private double _mouseTickIntervalAverage;
        private double _mouseRemainderX, _mouseRemainderY;
        private const double MousePacingMinScale = 0.25;
        private const double MousePacingMaxScale = 3.0;

        /// <summary>One-line mapper state for the unfocused probe: proves whether
        /// analog values reach the mapper and what movement it computed.</summary>
        public string MapperTrace()
        {
            var s2 = _lastProcessed;
            // Invariant + explicit sign: custom signed formats are culture-sensitive
            // (Polish locale rendered "-+0,00" double signs in trace lines).
            string Signed(double v) => (v < 0 ? "-" : "+") + Math.Abs(v).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
            return "mode=" + Mode +
                   " enabled=" + InputEnabled +
                   " snap[LX=" + Signed(s2.LX) +
                   " LY=" + Signed(s2.LY) +
                   " RX=" + Signed(s2.RX) +
                   " RY=" + Signed(s2.RY) + "]" +
                   (MouseMode
                       ? " mouseD=(" + _lastMouseDx.ToString("+0;-0") + "," + _lastMouseDy.ToString("+0;-0") + ")"
                       : " rays[L=" + LeftCursorX.ToString("0") + "," + LeftCursorY.ToString("0") +
                         (LeftHit != null ? " HIT" : " -") +
                         " R=" + RightCursorX.ToString("0") + "," + RightCursorY.ToString("0") +
                         (RightHit != null ? " HIT" : " -") + "]");
        }
        private double _lastCursorTime;
        private bool _cursorInitialized;
        private bool _lastFreeCursor;
        private double _leftTargetX, _leftTargetY, _rightTargetX, _rightTargetY;

        /// <summary>Which profile family the mapper processes. Keyboard = ray
        /// overlay + typing; Mouse = real cursor; DirectInput = raw pad actions
        /// for game bridging (mode plumbing only today — feature lands next).</summary>
        public enum MapperMode { Keyboard, Mouse, DirectInput }

        private MapperMode _mode;

        public MapperMode Mode
        {
            get => _mode;
            set
            {
                if (_mode == value)
                {
                    return;
                }
                _mode = value;
                // The pointer pacing state belongs to one uninterrupted run of
                // Mouse mode: a stale timestamp would turn the first tick after a
                // mode switch into a jump.
                _mouseTickInitialized = false;
                _mouseRemainderX = 0;
                _mouseRemainderY = 0;
            }
        }

        /// <summary>True for every mode that HIDES the keyboard overlay and uses
        /// the mouse-mode deadzone (Mouse and DirectInput both qualify).</summary>
        public bool MouseMode => Mode != MapperMode.Keyboard;

        /// <summary>When disabled the pad is passed through untouched (game use).</summary>
        public bool InputEnabled { get; private set; }   // starts disabled: gamepad free for games until enable combo

        public void SetInputEnabled(bool enabled)
        {
            if (InputEnabled == enabled) return;
            App.Log("input enabled -> " + enabled);
            InputEnabled = enabled;
            _mouseTickInitialized = false;
            _mouseRemainderX = 0;
            _mouseRemainderY = 0;
            if (!enabled) ReleaseAllModifiers();
            InputEnabledChanged?.Invoke(enabled);
            Notification?.Invoke(enabled ? "Input ENABLED — gamepad controls the PC"
                                         : "Input DISABLED — gamepad free for games");
            StateChanged?.Invoke();
        }

        public KeyboardLayout.KeyDef? LeftHit { get; private set; }
        public KeyboardLayout.KeyDef? RightHit { get; private set; }
        public double LeftLen { get; private set; }
        public double RightLen { get; private set; }
        public double LastLeftX { get; private set; }
        public double LastLeftY { get; private set; }
        public double LastRightX { get; private set; }
        public double LastRightY { get; private set; }
        public double LeftCursorX { get; private set; }
        public double LeftCursorY { get; private set; }
        public double RightCursorX { get; private set; }
        public double RightCursorY { get; private set; }
        public double LeftRayX { get; private set; }
        public double LeftRayY { get; private set; }
        public double RightRayX { get; private set; }
        public double RightRayY { get; private set; }
        public bool LeftCursorActive { get; private set; }
        public bool RightCursorActive { get; private set; }

        /// <summary>Profile-defined keyboard move/scale mode.</summary>
        public bool AdjustMoveScaleKeyboard { get; set; }

        /// <summary>Key Maps move mode: active while the user drives the
        /// key-maps overlay position with the sticks (gamepad-driven
        /// alternative to the settings sliders).</summary>
        public bool AdjustKeyMapsPosition { get; set; }

        /// <summary>Static mirror of AdjustKeyMapsPosition read by KeyMapsMapper:
        /// while true, stick-deflection slots must not dispatch app-level
        /// actions (the deflection now drives the board move).</summary>
        internal static volatile bool KeyMapsMoveModeActive;

        /// <summary>Live "Hold Shadow Maps" state (poll-thread write, UI read):
        /// while true the Key Maps overlay shows shadow maps regardless of the
        /// saved toggle.</summary>
        public static volatile bool HoldShadowMapsActive;

        /// <summary>Hold Preview Maps action state (poll-thread write, UI
        /// read): while true the projected keyboard shows ALL maps' prompts.</summary>
        public double KeyMapsMoveDX { get; private set; }
        public double KeyMapsMoveDY { get; private set; }

        /// <summary>Left-stick scale input for the Key Maps adjust mode
        /// (push up = bigger, pull down = smaller); per-tick, like
        /// <see cref="ScaleDelta"/> for the keyboard adjust mode.</summary>
        public double KeyMapsScaleDelta { get; private set; }
        public double MoveDX { get; private set; }
        public double MoveDY { get; private set; }
        public double ScaleDelta { get; private set; }   // per-tick, up/down = +/-


        // currently held virtual modifier keys (toggle or hold)
        private readonly HashSet<ushort> _heldModifiers = new();
        private readonly HashSet<ushort> _toggledModifiers = new();
        private readonly Dictionary<ushort, int> _heldModifierCounts = new();

        // hold-to-type state: key currently held down by the left/right commit activation
        private KeyboardLayout.KeyDef? _heldRayKeyL, _heldRayKeyR;
        private bool _leftModifierSubmit, _rightModifierSubmit;

        /// <summary>Keys currently held via hold-to-type (for UI tint; modifiers only tint).</summary>
        public System.Collections.Generic.IEnumerable<ushort> HeldRayKeyVks
        {
            get
            {
                if (_heldRayKeyL != null) yield return _heldRayKeyL.Vk;
                if (_heldRayKeyR != null) yield return _heldRayKeyR.Vk;
            }
        }

        /// <summary>Virtual modifier keys currently active (toggled on or held) — for UI tint.</summary>
        public IReadOnlyCollection<ushort> HeldModifierVks => _heldModifiers;
        public bool ShiftActive => _heldModifiers.Contains(Vk.LShift) || _heldModifiers.Contains(Vk.RShift);

        // custom combo state and explicit release-only physical modifiers
        private readonly Dictionary<string, ComboRuntimeState> _comboStates = new(StringComparer.Ordinal);
        private readonly HashSet<string> _comboConsumedButtons = new();
        private readonly List<string> _staleComboKeys = new();
        private readonly HashSet<string> _activeComboIds = new(StringComparer.Ordinal);
        private readonly HashSet<string> _activeBindingIds = new(StringComparer.Ordinal);
        private readonly List<string> _releasedComboButtons = new();
        private readonly Dictionary<ushort, int> _heldKeyCounts = new();

        private readonly Dictionary<string, BindingRuntimeState> _bindingStates = new(StringComparer.Ordinal);
        private readonly List<string> _staleBindingKeys = new();
        /// <summary>Raised when disable/enable happens or profile changes (UI toast).</summary>
        public event Action<string>? Notification;
        public event Action? StateChanged;
        public event Action<bool>? InputEnabledChanged;

        public ControllerMapper(KeyboardLayout layout)
        {
            _layout = layout;
            _keyMaps = new KeyMapsMapper(_sender);
            _keyMaps.ActionRequested = action => _pendingKeyMapsAction = action;
            ResetKeyboardCursors();
        }

        public void ResetKeyboardCursors()
        {
            var p = AppSettings.Instance.StickPointsProfile;
            double width = KeyboardWidth();
            double height = KeyboardHeight();
            LeftCursorX = _leftTargetX = 4 + p.LeftX * width;
            LeftCursorY = _leftTargetY = 4 + p.LeftY * height;
            RightCursorX = _rightTargetX = 4 + p.RightX * width;
            RightCursorY = _rightTargetY = 4 + p.RightY * height;
            LeftRayX = LeftCursorX;
            LeftRayY = LeftCursorY;
            RightRayX = RightCursorX;
            RightRayY = RightCursorY;
            LeftCursorActive = RightCursorActive = AppSettings.Instance.FreeCursorEnabled;
            LeftHit = RightHit = null;
            _cursorInitialized = true;
            _lastFreeCursor = AppSettings.Instance.FreeCursorEnabled;
            _lastCursorTime = _cursorClock.Elapsed.TotalSeconds;
        }

        /// <summary>Most recent gamepad state (the overlay reads it per tick
        /// to highlight pressed atoms).</summary>
        public GamepadSnapshot LatestSnapshot => _lastProcessed;

        public void Process(in GamepadSnapshot s)
        {
            _lastProcessed = s;
            if (!InputEnabled)
            {
                var bindings = ActiveBindings();
                if (TryEnableFromProfile(s, bindings))
                {
                    CaptureBindingEdges(s, bindings);
                    return;
                }

                // pass-through: app injects nothing, game sees the pad natively
                AdjustMoveScaleKeyboard = false;
                AdjustKeyMapsPosition = false;
                KeyMapsMoveModeActive = false;
                MoveDX = MoveDY = ScaleDelta = 0;
                CaptureBindingEdges(s, bindings);
                CleanupRuntimeBindings(bindings);
                FinishComboFrame(s);
                return;
            }

            switch (Mode)
            {
                case MapperMode.Mouse: ProcessMouse(s); break;
                case MapperMode.DirectInput: ProcessKeyMaps(s); break;
                default: ProcessKeyboardMode(s); break;
            }

            _sender.PumpKeyRepeats();
            CleanupRuntimeBindings(ActiveBindings());
        }

        // ── Keyboard mode ─────────────────────────────────────────────────────

        /// <summary>Binding list of the ACTIVE mode (DirectInput shares the mouse
        /// profile until its own profile type lands).</summary>
        private List<ProfileBinding> ActiveBindings() =>
            Mode == MapperMode.Keyboard
                ? AppSettings.Instance.Profile.Bindings
                : AppSettings.Instance.MouseProfile.Bindings;

        private void ProcessKeyboardMode(in GamepadSnapshot s)
        {
            var p = AppSettings.Instance.Profile;
            EvaluateCombos(s, p.Bindings);
            if (!InputEnabled || MouseMode) { FinishComboFrame(s); return; }

            MoveDX = MoveDY = ScaleDelta = 0;
            double leftX = 0, leftY = 0, rightX = 0, rightY = 0;
            AccumulateContinuousActions(p.Bindings, s,
                ref leftX, ref leftY, ref rightX, ref rightY,
                out _, out _, out _, out _);
            if (AdjustMoveScaleKeyboard)
            {
                // Left stick scales and right stick moves the keyboard.
                ApplyRadialStickCurve(s.RX, s.RY, out double curvedMoveX, out double curvedMoveY);
                MoveDX = curvedMoveX;
                MoveDY = curvedMoveY;
                ScaleDelta = ApplyStickCurve(s.LY);
            }
            else
            {
                UpdateKeyboardCursors(s, leftX, leftY, rightX, rightY);
            }

            DispatchSingleBindings(p.Bindings, s, keyboardMode: true);
            FinishComboFrame(s);
        }

        // ── Mouse mode ────────────────────────────────────────────────────────

        private void ProcessMouse(in GamepadSnapshot s)
        {
            var profile = AppSettings.Instance.MouseProfile;
            var st = AppSettings.Instance;

            bool boost = IsActionHeld(profile.Bindings, "SpeedBoost", s);
            double speed = st.MouseSpeed * (boost ? st.MouseSpeedBoostMultiplier : 1.0);
            double leftX = 0, leftY = 0, rightX = 0, rightY = 0;
            AccumulateContinuousActions(profile.Bindings, s,
                ref leftX, ref leftY, ref rightX, ref rightY,
                out double moveX, out double moveY, out double scrollX, out double scrollY);

            // ── pointer pacing ────────────────────────────────────────────────
            // Normalise the delta by the tick interval measured against its own
            // running average: a steady loop keeps exactly the tuned speed, a late
            // tick (GC, busy CPU, Windows' timer coalescing) gets proportionally
            // more motion instead of dropping it, and the fractional pixel is
            // carried over so slow deflections still move the cursor.
            double scale = UpdateMousePacing();
            double scaleSpeed = speed * scale;
            _mouseRemainderX += moveX * scaleSpeed;
            _mouseRemainderY += moveY * scaleSpeed;
            int dx = (int)Math.Round(_mouseRemainderX);
            int dy = (int)Math.Round(_mouseRemainderY);
            _mouseRemainderX -= dx;
            _mouseRemainderY -= dy;
            _lastMouseDx = dx; _lastMouseDy = dy;
            if (dx != 0 || dy != 0)
            {
                _sender.MouseMove(dx, dy);
            }

            int vertical = (int)Math.Round(scrollY * 120 * st.ScrollSpeed / 3.0);
            int horizontal = (int)Math.Round(scrollX * 120 * st.ScrollSpeed / 3.0);
            if (vertical != 0) SendVerticalScroll(vertical);
            if (horizontal != 0) SendHorizontalScroll(horizontal);

            EvaluateCombos(s, profile.Bindings);
            if (!InputEnabled || !MouseMode) { FinishComboFrame(s); return; }
            DispatchSingleBindings(profile.Bindings, s, keyboardMode: false);
            FinishComboFrame(s);
        }

        /// <summary>
        /// Returns the factor the pointer delta is scaled by: the measured tick
        /// interval divided by its own running average, clamped so a long stall
        /// cannot fling the cursor across the screen. Steady state = 1.0, so the
        /// configured MouseSpeed keeps the exact speed the user tuned.
        /// </summary>
        private double UpdateMousePacing()
        {
            double now = _mouseClock.Elapsed.TotalSeconds;
            if (!_mouseTickInitialized)
            {
                _mouseTickInitialized = true;
                _lastMouseTickSeconds = now;
                return 1.0;
            }

            double delta = Math.Clamp(now - _lastMouseTickSeconds, 0, 0.25);
            _lastMouseTickSeconds = now;
            if (delta <= 0)
            {
                return 1.0;
            }
            _mouseTickIntervalAverage = _mouseTickIntervalAverage <= 0
                ? delta
                : _mouseTickIntervalAverage + (delta - _mouseTickIntervalAverage) * 0.02;
            if (_mouseTickIntervalAverage <= 0)
            {
                return 1.0;
            }
            return Math.Clamp(delta / _mouseTickIntervalAverage, MousePacingMinScale, MousePacingMaxScale);
        }

        // ── Key Maps mode (DirectInput) ───────────────────────────────────────

        private readonly KeyMapsMapper _keyMaps;

        private void ProcessKeyMaps(in GamepadSnapshot s)
        {
            // The mapper swallows + rate-limits its own errors; the app-level
            // action (Start = MouseMode) runs after the tick so it cannot be
            // interrupted mid-dispatch.
            if (AdjustKeyMapsPosition)
            {
                // Right stick moves the board, left stick scales it (same
                // roles as the keyboard adjust mode); the key-maps tick still
                // runs so R2-based feedback (hubs/chips) keeps updating while
                // adjusting.
                ApplyRadialStickCurve(s.RX, s.RY, out double curvedMoveX, out double curvedMoveY);
                KeyMapsMoveDX = curvedMoveX;
                KeyMapsMoveDY = curvedMoveY;
                KeyMapsScaleDelta = ApplyStickCurve(s.LY);
            }
            else
            {
                KeyMapsMoveDX = 0;
                KeyMapsMoveDY = 0;
                KeyMapsScaleDelta = 0;
            }

            DispatchKeyMapsAppActions(s);
            _keyMaps.Process(s);
            string? requestedAction = _pendingKeyMapsAction;
            _pendingKeyMapsAction = null;
            if (requestedAction != null)
            {
                RunActionOnce(requestedAction);
            }
        }

        /// <summary>In Key Maps mode the wheel slots are the primary dispatch,
        /// but the active (mouse) profile's bindings should still honor pure
        /// app-level actions — e.g. ToggleKeyMapsMoveMode — so the action works
        /// no matter which editor it was bound in. Keys/clicks are ignored on
        /// purpose: slots own the keyboard in this mode.</summary>
        private void DispatchKeyMapsAppActions(in GamepadSnapshot s)
        {
            List<ProfileBinding> bindings = AppSettings.Instance.MouseProfile.Bindings;
            foreach (ProfileBinding binding in bindings)
            {
                string action = NormalizeAction(binding.Action);
                if (binding.Modifier || !IsAppLevelAction(action))
                {
                    continue;
                }
                if (binding.Buttons.Count == 1)
                {
                    BindingRuntimeState state = GetBindingState(binding.Id);
                    if (state.Action != action)
                    {
                        ReleaseBindingState(state);
                        state.Action = action;
                        state.Previous = false;
                    }
                    bool held = HeldWithHysteresis(s, binding.Buttons[0], state.Previous);
                    if (ControllerMapper.KeyMapsMoveModeActive
                        && !string.Equals(NormalizeAction(binding.Action), "ToggleMoveScale", StringComparison.Ordinal))
                    {
                        // Board owns the input: only the move toggle passes.
                        if (held || state.Previous)
                        {
                            state.Previous = held;
                        }
                        continue;
                    }
                    DispatchButton(binding.Action, held, ref state.Previous);
                    continue;
                }
                if (binding.Buttons.Count < 2)
                {
                    // Degenerate 0-button binding: matches EvaluateCombos'
                    // recipe, which never treats such a list as a combo.
                    continue;
                }
                // Combo binding (2+ buttons): same prefix/last recipe as
                // EvaluateCombos, restricted to app-level actions so Key
                // Maps mode can trigger e.g. ToggleKeyMapsMoveMode from a
                // chord without dispatching the combo's keys/clicks.
                DispatchKeyMapsAppCombo(s, binding, GetComboState(binding.Id));
            }
        }

        private void DispatchKeyMapsAppCombo(
            in GamepadSnapshot s, ProfileBinding binding, ComboRuntimeState state)
        {
            List<string> parts = binding.Buttons;
            bool prefixHeld = true;
            for (int index = 0; index < parts.Count - 1; index++)
            {
                if (InputValue(s, parts[index]) < 0.5)
                {
                    prefixHeld = false;
                    break;
                }
            }
            string last = parts[^1];
            bool lastHeld = InputValue(s, last) >= 0.5;

            bool moveMutes = ControllerMapper.KeyMapsMoveModeActive
                && !string.Equals(NormalizeAction(binding.Action), "ToggleMoveScale", StringComparison.Ordinal);
            if (moveMutes)
            {
                // Silence the combo — but an active HoldLast hold must be
                // RELEASED first (DispatchButton with held=false), exactly as
                // the !prefixHeld branch does: dropping the state flags alone
                // strands the held key (a maps-modifier hold would latch the
                // maps key until ReleaseAll).
                if (state.ActionHeld)
                {
                    DispatchButton(state.Action, false, ref state.ActionPrevious);
                    state.ActionHeld = false;
                }
                if (state.Active)
                {
                    ReleaseComboModifiers(state);
                    state.Active = false;
                }
                state.LastButtonHeld = false;
                return;
            }
            if (state.ActionHeld && !lastHeld)
            {
                // The held "last" button was released while the prefix stays
                // held — release the hold NOW (EvaluateCombos' first block);
                // waiting for the prefix release would strand the held key.
                DispatchButton(state.Action, false, ref state.ActionPrevious);
                state.ActionHeld = false;
            }
            if (state.Active && !prefixHeld)
            {
                if (state.ActionHeld)
                {
                    DispatchButton(state.Action, false, ref state.ActionPrevious);
                    state.ActionHeld = false;
                }
                ReleaseComboModifiers(state);
                state.Active = false;
            }
            if (prefixHeld && lastHeld && !state.LastButtonHeld)
            {
                if (!state.Active)
                {
                    AcquireComboModifiers(binding, state);
                    state.Active = true;
                }
                if (binding.HoldLast)
                {
                    state.Action = binding.Action;
                    DispatchButton(binding.Action, true, ref state.ActionPrevious);
                    state.ActionHeld = true;
                }
                else
                {
                    RunActionOnce(binding.Action);
                }
            }
            state.LastButtonHeld = lastHeld;
        }

        private string? _pendingKeyMapsAction;

        /// <summary>Overlay state of the Key Maps mode (null outside it — the
        /// overlay hides on null). Poll-thread written, UI-thread read; the
        /// bools are single writes, races degrade gracefully.</summary>
        public Input.KeyMapsMapper? KeyMaps => Mode == MapperMode.DirectInput ? _keyMaps : null;

        private static bool IsActionHeld(List<ProfileBinding> bindings, string action, in GamepadSnapshot s)
        {
            foreach (var binding in bindings)
            {
                if (binding.Buttons.Count == 1 && !binding.Modifier
                    && binding.Action == action && InputValue(s, binding.Buttons[0]) >= 0.5)
                    return true;
            }
            return false;
        }

        private void AccumulateContinuousActions(
            List<ProfileBinding> bindings,
            in GamepadSnapshot s,
            ref double leftX,
            ref double leftY,
            ref double rightX,
            ref double rightY,
            out double moveX,
            out double moveY,
            out double scrollX,
            out double scrollY)
        {
            moveX = moveY = scrollX = scrollY = 0;
            foreach (var binding in bindings)
            {
                if (binding.Buttons.Count != 1) continue;
                double value = InputValue(s, binding.Buttons[0]);
                if (value <= 0) continue;
                switch (binding.Action)
                {
                    case "MoveLeftCursorUp": leftY += value; break;
                    case "MoveLeftCursorDown": leftY -= value; break;
                    case "MoveLeftCursorLeft": leftX -= value; break;
                    case "MoveLeftCursorRight": leftX += value; break;
                    case "MoveRightCursorUp": rightY += value; break;
                    case "MoveRightCursorDown": rightY -= value; break;
                    case "MoveRightCursorLeft": rightX -= value; break;
                    case "MoveRightCursorRight": rightX += value; break;
                    case "MouseMoveUp": moveY -= value; break;
                    case "MouseMoveDown": moveY += value; break;
                    case "MouseMoveLeft": moveX -= value; break;
                    case "MouseMoveRight": moveX += value; break;
                    case "AnalogScrollUp": scrollY += value; break;
                    case "AnalogScrollDown": scrollY -= value; break;
                    case "AnalogScrollLeft": scrollX -= value; break;
                    case "AnalogScrollRight": scrollX += value; break;
                }
            }
            NormalizeVector(ref leftX, ref leftY);
            NormalizeVector(ref rightX, ref rightY);
            NormalizeVector(ref moveX, ref moveY);
        }

        private static void NormalizeVector(ref double x, ref double y)
        {
            double magnitude = Math.Sqrt(x * x + y * y);
            if (magnitude <= 1) return;
            x /= magnitude;
            y /= magnitude;
        }

        // ── Held-scroll throttle (DPad scroll taps, 25 notches/s) ───────────────

        private const double HeldScrollIntervalSeconds = 0.04;
        private readonly double[] _heldScrollDueTimes = new double[4];
        private readonly bool[] _heldScrollActive = new bool[4];

        /// <summary>Sends wheel notches for a held scroll action, throttled
        /// to 25 notches/second. The first tick of the hold fires once
        /// immediately (a real wheel push feels instant), then re-arms with
        /// the interval. Alloc-free: no closures, fixed 4-slot arrays reused
        /// across ticks; the `held=false` tick clears its slot so the next
        /// hold starts fresh.</summary>
        private void HeldScroll(HeldScrollKind kind, bool held)
        {
            int slot = (int)kind;
            if (!held)
            {
                _heldScrollActive[slot] = false;
                return;
            }
            double now = _cursorClock.Elapsed.TotalSeconds;
            if (!_heldScrollActive[slot])
            {
                _heldScrollActive[slot] = true;
                _heldScrollDueTimes[slot] = now + HeldScrollIntervalSeconds;
                SendNotch(kind);
                return;
            }
            if (now < _heldScrollDueTimes[slot])
            {
                return;
            }
            _heldScrollDueTimes[slot] = now + HeldScrollIntervalSeconds;
            SendNotch(kind);
        }

        private void SendNotch(HeldScrollKind kind)
        {
            switch (kind)
            {
                case HeldScrollKind.Up: SendVerticalScroll(120); break;
                case HeldScrollKind.Down: SendVerticalScroll(-120); break;
                case HeldScrollKind.Left: SendHorizontalScroll(-120); break;
                case HeldScrollKind.Right: SendHorizontalScroll(120); break;
            }
        }


        private void SendVerticalScroll(int delta) => _sender.MouseWheel(delta);

        private void SendHorizontalScroll(int delta) => _sender.MouseHWheel(delta);

        // ── Ordered profile bindings ──────────────────────────────────────────

        private bool TryEnableFromProfile(
            in GamepadSnapshot s,
            List<ProfileBinding> bindings)
        {
            foreach (var binding in bindings)
            {
                if (binding.Action != "EnableInput" && binding.Action != "ToggleInput")
                    continue;

                var parts = binding.Buttons;
                if (parts.Count == 1)
                {
                    string button = parts[0];
                    bool singleHeld = InputValue(s, button) >= 0.5;
                    var singleState = GetBindingState(binding.Id);
                    bool singleWasHeld = singleState.Previous;
                    if (binding.Modifier)
                    {
                        if (singleHeld && AnyOtherPhysicalButtonHeld(button, s))
                            singleState.UsedAsModifier = true;
                        bool used = singleState.UsedAsModifier;
                        if (!singleHeld) singleState.UsedAsModifier = false;
                        if (singleHeld || !singleWasHeld || used
                            || AnyOtherPhysicalButtonHeld(button, s)) continue;
                    }
                    else if (!singleHeld || singleWasHeld)
                    {
                        continue;
                    }
                    SetInputEnabled(true);
                    return true;
                }
                if (parts.Count < 2) continue;
                var state = GetComboState(binding.Id);

                bool modifiersHeld = true;
                for (int i = 0; i < parts.Count - 1; i++)
                {
                    if (InputValue(s, parts[i]) < 0.5)
                    {
                        modifiersHeld = false;
                        break;
                    }
                }

                string last = parts[^1];
                bool lastHeld = InputValue(s, last) >= 0.5;
                bool held = modifiersHeld && lastHeld;
                bool previous = state.LastButtonHeld;
                state.LastButtonHeld = lastHeld;
                if (held && !previous)
                {
                    foreach (var part in parts)
                    {
                        _comboConsumedButtons.Add(part);
                    }
                    App.Log("input enabled by profile binding: " + string.Join("+", parts));
                    SetInputEnabled(true);
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Evaluates custom combos. Earlier gamepad buttons gate the final trigger;
        /// optional keyboard modifiers remain held until that gate is released.
        /// </summary>
        private void EvaluateCombos(
            in GamepadSnapshot s,
            List<ProfileBinding> bindings)
        {
            _activeComboIds.Clear();
            foreach (var binding in bindings)
            {
                var parts = binding.Buttons;
                if (parts.Count < 2) continue;
                _activeComboIds.Add(binding.Id);
                var state = GetComboState(binding.Id);

                bool prefixHeld = true;
                for (int i = 0; i < parts.Count - 1; i++)
                    if (InputValue(s, parts[i]) < 0.55) { prefixHeld = false; break; }

                string last = parts[^1];
                bool lastHeld = HeldWithHysteresis(s, last, state.LastButtonHeld);

                if (state.ActionHeld && !lastHeld)
                {
                    DispatchButton(state.Action, false, ref state.ActionPrevious);
                    state.ActionHeld = false;
                }

                if (state.Active && !prefixHeld)
                {
                    if (state.ActionHeld)
                    {
                        DispatchButton(state.Action, false, ref state.ActionPrevious);
                        state.ActionHeld = false;
                    }
                    ReleaseComboModifiers(state);
                    state.Active = false;
                }

                if (prefixHeld && lastHeld && !state.LastButtonHeld)
                {
                    foreach (var part in parts)
                    {
                        _comboConsumedButtons.Add(part);
                    }
                    if (!state.Active)
                    {
                        AcquireComboModifiers(binding, state);
                        state.Active = true;
                    }
                    if (binding.HoldLast)
                    {
                        state.Action = binding.Action;
                        DispatchButton(binding.Action, true, ref state.ActionPrevious);
                        state.ActionHeld = true;
                    }
                    else
                    {
                        RunActionOnce(binding.Action);
                    }
                }
                state.LastButtonHeld = lastHeld;
            }

            _staleComboKeys.Clear();
            foreach (var key in _comboStates.Keys)
                if (!_activeComboIds.Contains(key)) _staleComboKeys.Add(key);
            foreach (var key in _staleComboKeys)
            {
                ReleaseComboState(_comboStates[key]);
                _comboStates.Remove(key);
            }
        }

        private ComboRuntimeState GetComboState(string id)
        {
            if (_comboStates.TryGetValue(id, out var state)) return state;
            state = new ComboRuntimeState();
            _comboStates[id] = state;
            return state;
        }

        private void AcquireComboModifiers(ProfileBinding binding, ComboRuntimeState state)
        {
            if (binding.Ctrl) AcquireComboModifier(Vk.LControl, state);
            if (binding.Shift) AcquireComboModifier(Vk.LShift, state);
            if (binding.Alt) AcquireComboModifier(Vk.LMenu, state);
        }

        private void AcquireComboModifier(ushort vk, ComboRuntimeState state)
        {
            if (state.Modifiers.Contains(vk)) return;
            state.Modifiers.Add(vk);
            int count = _heldModifierCounts.TryGetValue(vk, out int current) ? current + 1 : 1;
            _heldModifierCounts[vk] = count;
            if (_heldModifiers.Add(vk)) _sender.KeyDown(vk);
            StateChanged?.Invoke();
        }

        private void ReleaseComboModifiers(ComboRuntimeState state)
        {
            foreach (ushort vk in state.Modifiers)
            {
                int count = _heldModifierCounts.TryGetValue(vk, out int current)
                    ? Math.Max(0, current - 1)
                    : 0;
                if (count == 0) _heldModifierCounts.Remove(vk);
                else _heldModifierCounts[vk] = count;
                if (count == 0 && !_toggledModifiers.Contains(vk) && _heldModifiers.Remove(vk))
                    _sender.KeyUp(vk);
            }
            state.Modifiers.Clear();
            StateChanged?.Invoke();
        }

        private void ReleaseComboState(ComboRuntimeState state)
        {
            if (state.ActionHeld)
            {
                DispatchButton(state.Action, false, ref state.ActionPrevious);
                state.ActionHeld = false;
            }
            ReleaseComboModifiers(state);
            state.Active = false;
        }

        /// <summary>Runs a complete press/release pulse for a combo or deferred single action.</summary>
        private void RunActionOnce(string action)
        {
            bool previous = false;
            DispatchButton(action, true, ref previous);
            previous = true;
            DispatchButton(action, false, ref previous);
        }

        /// <summary>Held-edge decision with analog hysteresis: analog inputs
        /// (triggers, stick directions) drift around the 0.5 line while a user
        /// holds them lightly, and raw flapping around the threshold injects
        /// key-down/key-up pairs at poll rate — perceived as instant, insanely
        /// fast "key repeat". Enter the held state at ≥ 0.55, leave below 0.45;
        /// digital buttons report exact 0/1 and are unaffected.</summary>
        private bool HeldWithHysteresis(in GamepadSnapshot snapshot, string button, bool previousHeld)
        {
            double value = InputValue(snapshot, button);
            return previousHeld ? value >= 0.45 : value >= 0.55;
        }

        private void DispatchSingleBindings(
            List<ProfileBinding> bindings,
            in GamepadSnapshot snapshot,
            bool keyboardMode)
        {
            foreach (var binding in bindings)
            {
                if (binding.Buttons.Count != 1) continue;
                var state = GetBindingState(binding.Id);
                bool continuous = IsContinuousAction(binding.Action);
                if (!string.Equals(state.Action, binding.Action, StringComparison.Ordinal)
                    || state.Modifier != binding.Modifier
                    || state.Continuous != continuous)
                {
                    ReleaseBindingState(state);
                    state.Action = binding.Action;
                }

                if (continuous)
                {
                    state.Previous = false;
                    state.Modifier = false;
                    state.Continuous = true;
                    continue;
                }

                state.Continuous = false;
                string button = binding.Buttons[0];

                // An ACTIVE combo (prefix held + last pressed) consumes its
                // buttons this frame: the last button's own single binding
                // stays silent — otherwise ScrollUp/Down on the same pad
                // button fires at poll rate BESIDE the combo's action, and a
                // key keeps its previous held-state tracked without dispatch
                // (no phantom release edge after the combo ends).
                if (_comboConsumedButtons.Contains(button))
                {
                    bool heldWhileConsumed = HeldWithHysteresis(snapshot, button, state.Previous);
                    state.Previous = heldWhileConsumed;
                    bool modeChangedWhileConsumed = keyboardMode ? MouseMode : !MouseMode;
                    if (modeChangedWhileConsumed) break;
                    continue;
                }

                bool held = HeldWithHysteresis(snapshot, button, state.Previous);
                DispatchProfileBinding(binding, held, state, snapshot);
                bool modeChanged = keyboardMode ? MouseMode : !MouseMode;
                if (!InputEnabled || modeChanged) break;
            }
        }

        private void DispatchProfileBinding(
            ProfileBinding binding,
            bool held,
            BindingRuntimeState state,
            in GamepadSnapshot snapshot)
        {
            string button = binding.Buttons[0];
            bool previous = state.Previous;
            state.Modifier = binding.Modifier;
            state.Action = binding.Action;
            if (!binding.Modifier)
            {
                DispatchButton(binding.Action, held, ref state.Previous);
                return;
            }

            if (held && !previous)
                state.UsedAsModifier = false;
            if (held && AnyOtherPhysicalButtonHeld(button, snapshot))
                state.UsedAsModifier = true;
            if (!held && previous)
            {
                bool used = state.UsedAsModifier
                    || _comboConsumedButtons.Contains(button)
                    || AnyOtherPhysicalButtonHeld(button, snapshot);
                state.UsedAsModifier = false;
                if (!used) RunActionOnce(binding.Action);
            }
            state.Previous = held;
        }

        private static readonly string[] PhysicalButtons =
        {
            "A", "B", "X", "Y", "LB", "RB", "LT", "RT", "LS", "RS",
            "View", "Menu", "Home", "DUp", "DDown", "DLeft", "DRight",
            "LUp", "LDown", "LLeft", "LRight", "RUp", "RDown", "RLeft", "RRight"
        };

        private static bool AnyOtherPhysicalButtonHeld(string button, in GamepadSnapshot snapshot)
        {
            // 0.55 = the hysteresis enter line — same rationales as dispatch.
            foreach (string candidate in PhysicalButtons)
                if (candidate != button && InputValue(snapshot, candidate) >= 0.55) return true;
            return false;
        }

        private static double InputValue(in GamepadSnapshot s, string button)
        {
            return button switch
            {
                "A" => s.A ? 1 : 0, "B" => s.B ? 1 : 0,
                "X" => s.X ? 1 : 0, "Y" => s.Y ? 1 : 0,
                "LB" => s.LB ? 1 : 0, "RB" => s.RB ? 1 : 0,
                "LT" => s.LeftTrigger, "RT" => s.RightTrigger,
                "LS" => s.LS ? 1 : 0, "RS" => s.RS ? 1 : 0,
                "View" => s.View ? 1 : 0, "Menu" => s.Menu ? 1 : 0,
                "Home" => s.Home ? 1 : 0,
                "DUp" => s.DUp ? 1 : 0, "DDown" => s.DDown ? 1 : 0,
                "DLeft" => s.DLeft ? 1 : 0, "DRight" => s.DRight ? 1 : 0,
                "LUp" => Math.Max(0, ApplyStickCurve(s.LY)),
                "LDown" => Math.Max(0, -ApplyStickCurve(s.LY)),
                "LLeft" => Math.Max(0, -ApplyStickCurve(s.LX)),
                "LRight" => Math.Max(0, ApplyStickCurve(s.LX)),
                "RUp" => Math.Max(0, ApplyStickCurve(s.RY)),
                "RDown" => Math.Max(0, -ApplyStickCurve(s.RY)),
                "RLeft" => Math.Max(0, -ApplyStickCurve(s.RX)),
                "RRight" => Math.Max(0, ApplyStickCurve(s.RX)),
                _ => 0
            };
        }

        private static bool IsContinuousAction(string action) => action is
            "MoveLeftCursorUp" or "MoveLeftCursorDown" or "MoveLeftCursorLeft" or "MoveLeftCursorRight"
            or "MoveRightCursorUp" or "MoveRightCursorDown" or "MoveRightCursorLeft" or "MoveRightCursorRight"
            or "MouseMoveUp" or "MouseMoveDown" or "MouseMoveLeft" or "MouseMoveRight"
            or "AnalogScrollUp" or "AnalogScrollDown" or "AnalogScrollLeft" or "AnalogScrollRight";

        private BindingRuntimeState GetBindingState(string id)
        {
            if (_bindingStates.TryGetValue(id, out var state)) return state;
            state = new BindingRuntimeState();
            _bindingStates[id] = state;
            return state;
        }

        private void ReleaseBindingState(BindingRuntimeState state)
        {
            if (state.Previous && !state.Modifier && !state.Continuous)
                DispatchButton(state.Action, false, ref state.Previous);
            state.Previous = false;
            state.Modifier = false;
            state.Continuous = false;
            state.UsedAsModifier = false;
        }

        private void CaptureBindingEdges(in GamepadSnapshot snapshot, List<ProfileBinding> bindings)
        {
            foreach (var binding in bindings)
            {
                if (binding.Buttons.Count == 1)
                {
                    var state = GetBindingState(binding.Id);
                    state.Action = binding.Action;
                    state.Modifier = binding.Modifier;
                    state.Continuous = IsContinuousAction(binding.Action);
                    state.Previous = InputValue(snapshot, binding.Buttons[0]) >= 0.5;
                    if (!state.Previous) state.UsedAsModifier = false;
                    else if (binding.Modifier && AnyOtherPhysicalButtonHeld(binding.Buttons[0], snapshot))
                        state.UsedAsModifier = true;
                }
                else if (binding.Buttons.Count > 1)
                {
                    GetComboState(binding.Id).LastButtonHeld =
                        InputValue(snapshot, binding.Buttons[^1]) >= 0.5;
                }
            }
        }

        private void CleanupRuntimeBindings(List<ProfileBinding> bindings)
        {
            _activeBindingIds.Clear();
            foreach (var binding in bindings)
                if (binding.Buttons.Count == 1) _activeBindingIds.Add(binding.Id);
            _staleBindingKeys.Clear();
            foreach (string id in _bindingStates.Keys)
                if (!_activeBindingIds.Contains(id)) _staleBindingKeys.Add(id);
            foreach (string id in _staleBindingKeys)
            {
                ReleaseBindingState(_bindingStates[id]);
                _bindingStates.Remove(id);
            }
        }

        private void FinishComboFrame(in GamepadSnapshot s)
        {
            // An in parameter cannot be captured by RemoveWhere's predicate.
            // Collect released buttons first, then mutate the set separately.
            _releasedComboButtons.Clear();
            // 0.45 = the hysteresis release line: an analog prefix (triggers)
            // drifting near 0.5 must not flash the button back to "free" and
            // un-suppress its single binding for a tick.
            foreach (var button in _comboConsumedButtons)
                if (InputValue(s, button) < 0.45) _releasedComboButtons.Add(button);
            foreach (var button in _releasedComboButtons)
                _comboConsumedButtons.Remove(button);
        }

        // ── Action dispatch ───────────────────────────────────────────────────

        /// <summary>
        /// Runs a mapped action. Keyboard keys and mouse buttons preserve their
        /// down/up state; application commands use the press edge.
        /// </summary>
        private readonly Dictionary<string, int> _heldClickCounts = new();

        private void ReleaseHeldClicks()
        {
            foreach (string action in _heldClickCounts.Keys)
            {
                (uint up, uint data) = ClickRelease(action);
                if (up != 0) _sender.MouseButtonRelease(up, data);
            }
            _heldClickCounts.Clear();
        }

        private void HandleClickHold(string action, bool held, bool previous)
        {
            (uint down, uint up, uint data) = action switch
            {
                "Left Mouse Click" => (NativeMethods.MOUSEEVENTF_LEFTDOWN, NativeMethods.MOUSEEVENTF_LEFTUP, 0u),
                "Right Mouse Click" => (NativeMethods.MOUSEEVENTF_RIGHTDOWN, NativeMethods.MOUSEEVENTF_RIGHTUP, 0u),
                "Middle Mouse Click" => (NativeMethods.MOUSEEVENTF_MIDDLEDOWN, NativeMethods.MOUSEEVENTF_MIDDLEUP, 0u),
                "XButton1" => (NativeMethods.MOUSEEVENTF_XDOWN, NativeMethods.MOUSEEVENTF_XUP, 1u),
                "XButton2" => (NativeMethods.MOUSEEVENTF_XDOWN, NativeMethods.MOUSEEVENTF_XUP, 2u),
                _ => (0u, 0u, 0u)
            };
            if (down == 0) return;

            if (held && !previous)
            {
                int count = _heldClickCounts.TryGetValue(action, out var current) ? current + 1 : 1;
                _heldClickCounts[action] = count;
                if (count == 1) _sender.MouseButtonPress(down, data);
            }
            else if (!held && previous)
            {
                int count = _heldClickCounts.TryGetValue(action, out var current)
                    ? Math.Max(0, current - 1)
                    : 0;
                if (count == 0)
                {
                    _heldClickCounts.Remove(action);
                    _sender.MouseButtonRelease(up, data);
                }
                else
                {
                    _heldClickCounts[action] = count;
                }
            }
        }

        private static (uint up, uint data) ClickRelease(string action) => action switch
        {
            "Left Mouse Click" => (NativeMethods.MOUSEEVENTF_LEFTUP, 0u),
            "Right Mouse Click" => (NativeMethods.MOUSEEVENTF_RIGHTUP, 0u),
            "Middle Mouse Click" => (NativeMethods.MOUSEEVENTF_MIDDLEUP, 0u),
            "XButton1" => (NativeMethods.MOUSEEVENTF_XUP, 1u),
            "XButton2" => (NativeMethods.MOUSEEVENTF_XUP, 2u),
            _ => (0u, 0u)
        };

        /// <summary>
        /// Hold-to-type: activation held = KeyDown on the ray's current key; moving the ray to
        /// another key sends KeyUp(old)+KeyDown(new); releasing activation sends KeyUp.
        /// </summary>
        private void UpdateHeldRayKey(
            ref KeyboardLayout.KeyDef? heldKey,
            ref bool modifierSubmit,
            bool activationHeld,
            bool activationWasHeld,
            KeyboardLayout.KeyDef? hit)
        {
            if (!activationHeld)
            {
                if (heldKey != null) { _sender.KeyUp(heldKey.Vk, heldKey.Extended); heldKey = null; }
                modifierSubmit = false;
                return;
            }

            // Submitting a virtual modifier latches it instead of treating it as a
            // normal hold-to-type key. It stays down until the modifier is submitted
            // again or its mapped Hold/Toggle action takes ownership of the state.
            if (!activationWasHeld && hit != null && IsModifierVk(hit.Vk))
            {
                if (heldKey != null) { _sender.KeyUp(heldKey.Vk, heldKey.Extended); heldKey = null; }
                modifierSubmit = true;
                ToggleModifier(hit.Vk);
                return;
            }
            if (modifierSubmit) return;

            if (hit == null)
            {
                if (heldKey != null) { _sender.KeyUp(heldKey.Vk, heldKey.Extended); heldKey = null; }
                return;
            }
            if (IsModifierVk(hit.Vk))
            {
                // Moving onto a modifier while submit is already held must not
                // toggle it; only a fresh submit on that key changes its latch.
                if (heldKey != null) { _sender.KeyUp(heldKey.Vk, heldKey.Extended); heldKey = null; }
                return;
            }
            if (!ReferenceEquals(heldKey, hit))
            {
                if (heldKey != null) _sender.KeyUp(heldKey.Vk, heldKey.Extended);
                _sender.KeyDown(hit.Vk, hit.Extended);
                heldKey = hit;
            }
        }

        private void ReleaseHeldRayKeys()
        {
            if (_heldRayKeyL != null) { _sender.KeyUp(_heldRayKeyL.Vk, _heldRayKeyL.Extended); _heldRayKeyL = null; }
            if (_heldRayKeyR != null) { _sender.KeyUp(_heldRayKeyR.Vk, _heldRayKeyR.Extended); _heldRayKeyR = null; }
            _leftModifierSubmit = _rightModifierSubmit = false;
        }

        private void DispatchButton(string action, bool held, ref bool prev)
        {
            action = NormalizeAction(action);
            bool previous = prev;
            bool edge = held && !previous;
            prev = held;
            switch (action)
            {
                case "HoldShift":
                case "HoldCtrl":
                case "HoldAlt":
                case "HoldWin":
                    ApplyHeld(action, held, previous);
                    return;
                case "ToggleShift":
                case "ToggleCtrl":
                case "ToggleAlt":
                case "ToggleWin":
                    if (edge) ToggleModifier(ActionToVk(action));
                    return;
                case "None":
                    return;
            }

            // hold-to-type: commit buttons hold the ray-highlighted key down (LB/R1 style)
            switch (action)
            {
                case "Keyboard Submit Left":
                case "SubmitLeft":   // legacy saved profiles
                case "CommitLeft":   // pre-rename legacy
                    UpdateHeldRayKey(ref _heldRayKeyL, ref _leftModifierSubmit, held, previous, LeftHit);
                    return;
                case "Keyboard Submit Right":
                case "SubmitRight":   // legacy saved profiles
                case "CommitRight":   // pre-rename legacy
                    UpdateHeldRayKey(ref _heldRayKeyR, ref _rightModifierSubmit, held, previous, RightHit);
                    return;
            }

            // mouse buttons support HOLD (drag & drop): down on press, up on release
            switch (action)
            {
                case "Left Mouse Click":
                case "Right Mouse Click":
                case "Middle Mouse Click":
                case "XButton1":
                case "XButton2":
                    HandleClickHold(action, held, previous);
                    return;
            }

            if (TryResolveKeyAction(action, out ushort key, out bool extended))
            {
                HandleKeyHold(key, extended, held, previous);
                return;
            }

            // Held scroll taps fire at poll rate otherwise — one notch
            // per 40 ms (25/s) feels like a briskly spun physical wheel
            // instead of 250 WM_MOUSEWHEEL events per second. The released
            // tick also passes through (HeldScroll clears its slot then).
            switch (action)
            {
                case "ScrollUp":
                    HeldScroll(HeldScrollKind.Up, held);
                    return;
                case "ScrollDown":
                    HeldScroll(HeldScrollKind.Down, held);
                    return;
                case "ScrollLeft":
                    HeldScroll(HeldScrollKind.Left, held);
                    return;
                case "ScrollRight":
                    HeldScroll(HeldScrollKind.Right, held);
                    return;
            }

            // Maps-modifier relays must see BOTH levels: the hold's release
            // arrives as held=false, which the `!edge` gate below never
            // reaches — a level relayed from behind that gate would latch on
            // forever. So these cases live ABOVE the gate.
            switch (action)
            {
                case "MapsModifierHold":
                    // Hold semantics via DispatchButton: held=true on the press
                    // "edge", the release comes as held=false (prev tracked by
                    // the caller) — relay as a level to the Key Maps mapper.
                    // Bound outside Key Maps mode → no-op (no mapper to feed).
                    if (KeyMaps != null)
                    {
                        KeyMaps.MapsModifierRequested = held;
                    }
                    return;
                case "MapsModifierToggle":
                    if (edge && KeyMaps != null)
                    {
                        KeyMaps.MapsModifierToggleRequested = true;
                    }
                    return;
            }

            if (!edge) return;

            switch (action)
            {
                case "DisableInput":
                    App.Log("input disabled by profile action");
                    SetInputEnabled(false);
                    break;

                case "EnableInput":
                    SetInputEnabled(true);
                    break;

                case "ToggleInput":
                    SetInputEnabled(!InputEnabled);
                    break;

                case "SwitchBetweenKeyboardMouse":   // renamed ToggleKeyboardMouseMode
                case "ToggleKeyboardMouseMode":      // legacy saved profiles
                    ReleaseAllModifiers();
                    Mode = Mode == MapperMode.Keyboard ? MapperMode.Mouse : MapperMode.Keyboard;
                    StateChanged?.Invoke();
                    break;
                case "SwitchToKeyboardMode":         // renamed KeyboardMode
                case "KeyboardMode":                 // legacy saved profiles
                    if (Mode != MapperMode.Keyboard) ReleaseAllModifiers();
                    Mode = MapperMode.Keyboard;
                    StateChanged?.Invoke();
                    break;
                case "SwitchToMouseMode":            // renamed MouseMode
                case "MouseMode":                    // legacy saved profiles
                    if (Mode == MapperMode.Keyboard) ReleaseAllModifiers();
                    Mode = MapperMode.Mouse;
                    StateChanged?.Invoke();
                    break;
                case "SwitchToKeyMapsMode":          // renamed KeyMapsMode
                case "KeyMapsMode":                  // legacy saved profiles
                case "DirectInputMode":              // pre-rename legacy
                    if (Mode == MapperMode.Keyboard) ReleaseAllModifiers();
                    Mode = MapperMode.DirectInput;
                    StateChanged?.Invoke();
                    App.Log("key maps mode: entered");
                    Notification?.Invoke("mode: Key Maps");
                    break;
                case "SwitchBetweenKeyMapMouseMode":
                    ReleaseAllModifiers();
                    Mode = Mode == MapperMode.DirectInput ? MapperMode.Mouse : MapperMode.DirectInput;
                    StateChanged?.Invoke();
                    Notification?.Invoke("mode: "
                        + (Mode == MapperMode.DirectInput ? "Key Maps" : "Mouse"));
                    break;

                case "ToggleShadowMaps":
                    AppSettings.Instance.KeyMaps.Layout.ShowShadowMaps =
                        !AppSettings.Instance.KeyMaps.Layout.ShowShadowMaps;
                    AppSettings.Save();
                    Notification?.Invoke("Shadow maps: "
                        + (AppSettings.Instance.KeyMaps.Layout.ShowShadowMaps ? "ON" : "OFF"));
                    break;
                case "HoldShadowMaps":
                    HoldShadowMapsActive = held;
                    break;

                case "ToggleMoveScale":
                    // Context switch: Keyboard Mode adjusts the keyboard board;
                    // Key Maps mode adjusts the maps board (atoms or projected).
                    if (Mode == MapperMode.DirectInput)
                    {
                        AdjustKeyMapsPosition = !AdjustKeyMapsPosition;
                        KeyMapsMoveModeActive = AdjustKeyMapsPosition;
                        KeyMapsMoveDX = KeyMapsMoveDY = 0;
                        Notification?.Invoke(AdjustKeyMapsPosition
                            ? "Key Maps move/scale ON — right stick moves, left stick scales the board"
                            : "Key Maps move/scale OFF");
                    }
                    else
                    {
                        AdjustMoveScaleKeyboard = !AdjustMoveScaleKeyboard;
                        MoveDX = MoveDY = 0;
                        ScaleDelta = 0;
                        if (AdjustMoveScaleKeyboard)
                        {
                            LeftCursorActive = RightCursorActive = false;
                            LeftHit = RightHit = null;
                            ReleaseHeldRayKeys();
                        }
                        Notification?.Invoke(AdjustMoveScaleKeyboard
                            ? "Keyboard move/scale ON — right stick moves, left stick scales"
                            : "Keyboard move/scale OFF");
                    }
                    break;

                case "SwitchKeyboardProfile":
                    SwitchProfile(+1);
                    break;
                case "SwitchStickPointsProfile":
                    SwitchStickPointsProfile(+1);
                    break;
                case "SwitchMouseProfile":
                    SwitchMouseProfile(+1);
                    break;

                case "ToggleLegend":
                    AppSettings.Instance.ShowButtonLegend = !AppSettings.Instance.ShowButtonLegend;
                    AppSettings.Save();
                    StateChanged?.Invoke();
                    break;

                case "ToggleOverlay":
                    var ovs = AppSettings.Instance;
                    ovs.ShowOverlay = !ovs.ShowOverlay;
                    AppSettings.Save();
                    StateChanged?.Invoke();
                    break;

                case "Cursor Speed Up":
                case "SpeedBoost":     // legacy saved profiles
                case "PointerMode":    // pre-rename legacy
                case "MouseMoveUp":
                case "MouseMoveDown":
                case "MouseMoveLeft":
                case "MouseMoveRight":
                case "AnalogScrollUp":
                case "AnalogScrollDown":
                case "AnalogScrollLeft":
                case "AnalogScrollRight":
                case "MoveLeftCursorUp":
                case "MoveLeftCursorDown":
                case "MoveLeftCursorLeft":
                case "MoveLeftCursorRight":
                case "MoveRightCursorUp":
                case "MoveRightCursorDown":
                case "MoveRightCursorLeft":
                case "MoveRightCursorRight":
                    break; // handled elsewhere / no-op

                default:
                    if (action.StartsWith("Combo:", StringComparison.Ordinal))
                    {
                        SendNamedCombo(action[6..]);
                    }
                    break;
            }
        }

        private void ApplyHeld(string action, bool held, bool previous)
        {
            ushort vk = ActionToVk(action);
            if (held && !previous)
            {
                // A mapped Hold action supersedes any sticky virtual/toggle state
                // in the same modifier family. Keep this exact key down while the
                // hold source takes ownership, avoiding an artificial up/down pulse.
                ClearToggledModifierFamily(vk, vk);
                int count = _heldModifierCounts.TryGetValue(vk, out var current) ? current + 1 : 1;
                _heldModifierCounts[vk] = count;
                if (_heldModifiers.Add(vk)) _sender.KeyDown(vk);
                StateChanged?.Invoke();
            }
            else if (!held && previous)
            {
                int count = _heldModifierCounts.TryGetValue(vk, out var current) ? Math.Max(0, current - 1) : 0;
                if (count == 0) _heldModifierCounts.Remove(vk);
                else _heldModifierCounts[vk] = count;

                if (count == 0 && !_toggledModifiers.Contains(vk) && _heldModifiers.Remove(vk))
                    _sender.KeyUp(vk);
                StateChanged?.Invoke();
            }
        }

        private void HandleKeyHold(ushort vk, bool extended, bool held, bool previous)
        {
            if (held && !previous)
            {
                int count = _heldKeyCounts.TryGetValue(vk, out int current) ? current + 1 : 1;
                _heldKeyCounts[vk] = count;
                if (count == 1)
                {
                    // Repeat bookkeeping lives in InputSender's registered-hold
                    // map ("Simulate key repeat" toggle owns the schedule).
                    _sender.KeyDown(vk, extended);
                }
            }
            else if (!held && previous)
            {
                int count = _heldKeyCounts.TryGetValue(vk, out int current)
                    ? Math.Max(0, current - 1)
                    : 0;
                if (count == 0)
                {
                    _heldKeyCounts.Remove(vk);
                    _sender.KeyUp(vk, extended);
                }
                else
                {
                    _heldKeyCounts[vk] = count;
                }
            }
        }

        private static bool TryResolveKeyAction(string action, out ushort vk, out bool extended)
        {
            string name = (action.StartsWith("Key:", StringComparison.Ordinal) ? action[4..] : action).Trim();
            vk = NamedVk(name);
            extended = IsExtendedKey(vk);
            return vk != Vk.None;
        }

        private void ToggleModifier(ushort vk)
        {
            var activeFamily = new List<ushort>();
            foreach (var active in _toggledModifiers)
                if (SameModifierFamily(active, vk)) activeFamily.Add(active);

            if (activeFamily.Count > 0)
            {
                foreach (var active in activeFamily)
                {
                    _toggledModifiers.Remove(active);
                    if (!_heldModifierCounts.ContainsKey(active) && _heldModifiers.Remove(active))
                        _sender.KeyUp(active);
                }
            }
            else
            {
                _toggledModifiers.Add(vk);
                if (_heldModifiers.Add(vk)) _sender.KeyDown(vk);
            }
            StateChanged?.Invoke();   // refresh toggle tint immediately (both modes)
        }

        private void ClearToggledModifierFamily(ushort vk, ushort preserveDownVk)
        {
            var activeFamily = new List<ushort>();
            foreach (var active in _toggledModifiers)
                if (SameModifierFamily(active, vk)) activeFamily.Add(active);

            foreach (var active in activeFamily)
            {
                _toggledModifiers.Remove(active);
                if (active != preserveDownVk
                    && !_heldModifierCounts.ContainsKey(active)
                    && _heldModifiers.Remove(active))
                {
                    _sender.KeyUp(active);
                }
            }
        }

        private static bool SameModifierFamily(ushort left, ushort right) =>
            ModifierFamily(left) != 0 && ModifierFamily(left) == ModifierFamily(right);

        private static int ModifierFamily(ushort vk) => vk switch
        {
            Vk.LShift or Vk.RShift => 1,
            Vk.LControl or Vk.RControl => 2,
            Vk.LMenu or Vk.RMenu => 3,
            Vk.LWin or Vk.RWin => 4,
            _ => 0
        };

        private static bool IsModifierVk(ushort vk) => ModifierFamily(vk) != 0;

        private void ReleaseAllModifiers()
        {
            AdjustKeyMapsPosition = false;
            KeyMapsMoveModeActive = false;
            foreach (var pair in _heldKeyCounts)
                _sender.KeyUp(pair.Key, IsExtendedKey(pair.Key));
            _heldKeyCounts.Clear();
            foreach (var vk in _heldModifiers)
                _sender.KeyUp(vk);
            _heldModifiers.Clear();
            _toggledModifiers.Clear();
            _heldModifierCounts.Clear();
            foreach (var state in _comboStates.Values)
            {
                state.Active = false;
                state.ActionHeld = false;
                state.ActionPrevious = false;
                state.Modifiers.Clear();
            }
            foreach (var state in _bindingStates.Values)
            {
                state.Previous = false;
                state.Modifier = false;
                state.UsedAsModifier = false;
            }
            ReleaseHeldClicks();  // no stuck mouse buttons on disable / mode switch
            ReleaseHeldRayKeys(); // no stuck held-typed keys
            _sender.ClearKeyRepeats(); // nothing repeats stray across the mode switch
            _keyMaps.ReleaseAll(); // no stuck Side-mouse/modifiers from Key Maps taps
            RelatchHeldBindingEdges();
        }

        /// <summary>After the mode-switch wipe, a STILL-HELD app-level button
        /// (e.g. Start mapped to "SwitchBetweenKeyMapMouseMode" in both modes)
        /// must not fire again from the other mode's dispatch — its edge state
        /// re-latches to "held" so the repeat only happens after a real
        /// release. This is the rapid mode ping-pong fix.</summary>
        private void RelatchHeldBindingEdges()
        {
            GamepadSnapshot snapshot = LatestSnapshot;
            List<List<ProfileBinding>> bindingLists = new()
            {
                AppSettings.Instance.Profile.Bindings,
                AppSettings.Instance.MouseProfile.Bindings,
            };
            foreach (List<ProfileBinding> bindings in bindingLists)
            {
                foreach (ProfileBinding binding in bindings)
                {
                    if (!binding.Modifier && binding.Buttons.Count == 1
                        && HeldWithHysteresis(snapshot, binding.Buttons[0], previousHeld: false)
                        && _bindingStates.TryGetValue(binding.Id, out BindingRuntimeState state))
                    {
                        state.Previous = true;
                    }
                }
            }
        }

        internal static bool IsExtendedKey(ushort vk) => vk is
            Vk.Delete or Vk.Insert or Vk.Up or Vk.Down or Vk.Left or Vk.Right
            or Vk.PageUp or Vk.PageDown or Vk.Home or Vk.End or Vk.Print;

        private static ushort ActionToVk(string action) => action switch
        {
            "HoldShift" or "ToggleShift" => Vk.LShift,
            "HoldCtrl" or "ToggleCtrl" => Vk.LControl,
            "HoldAlt" or "ToggleAlt" => Vk.LMenu,
            "HoldWin" or "ToggleWin" => Vk.LWin,
            _ => Vk.None
        };

        private void SendNamedCombo(string combo)
        {
            // "Combo:Ctrl+Shift+T"
            var parts = combo.Split('+');
            var mods = new List<ushort>();
            ushort? main = null;
            foreach (var raw in parts)
            {
                var part = raw.Trim();
                ushort m = part.ToLowerInvariant() switch
                {
                    "ctrl" => Vk.LControl,
                    "shift" => Vk.LShift,
                    "alt" => Vk.LMenu,
                    "win" => Vk.LWin,
                    _ => Vk.None
                };
                if (m != Vk.None) { mods.Add(m); continue; }
                main = NamedVk(part);
            }
            foreach (var m in mods) _sender.KeyDown(m);
            if (main != null) _sender.TapKey(main.Value);
            for (int i = mods.Count - 1; i >= 0; i--) _sender.KeyUp(mods[i]);
        }

        internal static ushort NamedVk(string name)
        {
            if (name.Length == 1)
            {
                char c = char.ToUpperInvariant(name[0]);
                if (c >= 'A' && c <= 'Z') return (ushort)c;
                if (c >= '0' && c <= '9') return (ushort)c;
                ushort oem = Keyboard.KeyboardLayout.KeyDef.CharVk(c);
                if (oem != c) return oem;   // punctuation: proper VK_OEM_*
            }
            return name switch
            {
                "Space" => Vk.Space,
                "Enter" => Vk.Return,
                "Backspace" => Vk.Back,
                "Tab" => Vk.Tab,
                "Escape" => Vk.Escape,
                "Delete" => Vk.Delete,
                "Insert" => Vk.Insert,
                "CapsLock" => Vk.Capital,
                "NumLock" => Vk.NumLock,
                "F1" => Vk.F1, "F2" => Vk.F2, "F3" => Vk.F3, "F4" => Vk.F4,
                "F5" => Vk.F5, "F6" => Vk.F6, "F7" => Vk.F7, "F8" => Vk.F8,
                "F9" => Vk.F9, "F10" => Vk.F10, "F11" => Vk.F11, "F12" => Vk.F12,
                "PageUp" => Vk.PageUp, "PageDown" => Vk.PageDown,
                "Home" => Vk.Home, "End" => Vk.End,
                "Up" or "ArrowUp" => Vk.Up,
                "Down" or "ArrowDown" => Vk.Down,
                "Left" or "ArrowLeft" => Vk.Left,
                "Right" or "ArrowRight" => Vk.Right,
                "VolumeUp" => Vk.VolumeUp, "VolumeDown" => Vk.VolumeDown,
                "VolumeMute" => Vk.VolumeMute, "MediaPlayPause" => Vk.MediaPlayPause,
                "MediaNext" => Vk.MediaNext, "MediaPrev" => Vk.MediaPrev,
                "NumPad0" => Vk.NumPad0, "NumPad1" => 0x61, "NumPad2" => 0x62, "NumPad3" => 0x63,
                "NumPad4" => 0x64, "NumPad5" => 0x65, "NumPad6" => 0x66, "NumPad7" => 0x67,
                "NumPad8" => 0x68, "NumPad9" => Vk.NumPad9,
                "Windows" or "LeftWindows" => Vk.LWin,
                "RightWindows" => Vk.RWin,
                "ScrollLock" or "ScrlLock" => Vk.Scroll,
                "PauseBreak" => Vk.Pause,
                "PrintScreen" or "PrntScrn" => Vk.Print,
                // No VK_BROWSER_STOP in the app's Vk table; the closest existing
                // media action is the stop transport key (VK_MEDIA_PLAY_PAUSE's
                // sibling) — the spec asks "if present, else closest existing".
                "BrowserStop" => Vk.MediaStop,
                "MediaStop" => Vk.MediaStop,
                _ => Vk.None
            };
        }

        /// <summary>Renames (2026-10): canonical action identifiers shown in the
        /// editors; legacy saved-profile identifiers normalize at dispatch.</summary>
        internal static string NormalizeAction(string action) => action switch
        {
            "LeftClick" => "Left Mouse Click",              // legacy saved profiles
            "RightClick" => "Right Mouse Click",
            "MiddleClick" => "Middle Mouse Click",
            "SpeedBoost" or "PointerMode" => "Cursor Speed Up",
            "CommitLeft" or "SubmitLeft" => "Keyboard Submit Left",   // Commit*: pre-rename
            "CommitRight" or "SubmitRight" => "Keyboard Submit Right",
            "ToggleKeyboardMouseMode" => "SwitchBetweenKeyboardMouse",
            "KeyboardMode" => "SwitchToKeyboardMode",
            "MouseMode" => "SwitchToMouseMode",
            "KeyMapsMode" or "DirectInputMode" => "SwitchToKeyMapsMode",
            // Removed actions keep dispatching to their closest surviving behavior:
            "ToggleKeyMapsMoveMode" or "ToggleMoveScaleKeyboard"
                or "ToggleMoveMode" or "ToggleScaleMode" => "ToggleMoveScale",
            _ => action
        };

        /// <summary>True for actions that are app-level commands, not key taps or
        /// mouse buttons — a Key Maps slot can request them (Mode switch,
        /// profiles), and every consumer treats them as tap edges.</summary>
        internal static bool IsAppLevelAction(string action) => NormalizeAction(action) is
            "SwitchToKeyboardMode" or "SwitchToMouseMode" or "SwitchToKeyMapsMode"
            or "SwitchBetweenKeyboardMouse" or "SwitchBetweenKeyMapMouseMode"
            or "EnableInput" or "DisableInput" or "ToggleInput"
            or "SwitchKeyboardProfile" or "SwitchMouseProfile" or "SwitchStickPointsProfile"
            or "ToggleOverlay" or "ToggleLegend" or "ToggleMoveScale"
            or "MapsModifierHold" or "MapsModifierToggle"
            // legacy saved-profile identifiers (normalize covers them, keep the set honest)
            or "CycleInputMode";   // removed actions: legacy ids stay dispatch-safe no-ops

        private void SwitchProfile(int dir)
        {
            var st = AppSettings.Instance;
            int count = Math.Max(1, st.KeyboardProfiles.Count);
            st.ActiveProfile = (st.ActiveProfile + dir + count) % count;
            AppSettings.Save();
            Notification?.Invoke("Keyboard profile: " + st.Profile.Name);
            StateChanged?.Invoke();
        }

        private void SwitchMouseProfile(int dir)
        {
            var st = AppSettings.Instance;
            int count = Math.Max(1, st.MouseProfiles.Count);
            st.ActiveMouseProfile = (st.ActiveMouseProfile + dir + count) % count;
            AppSettings.Save();
            Notification?.Invoke("Mouse profile: " + st.MouseProfile.Name);
            StateChanged?.Invoke();
        }

        private void SwitchStickPointsProfile(int dir)
        {
            var st = AppSettings.Instance;
            int count = Math.Max(1, st.StickPointsProfiles.Count);
            st.ActiveStickPointsProfile = (st.ActiveStickPointsProfile + dir + count) % count;
            ResetKeyboardCursors();
            AppSettings.Save();
            Notification?.Invoke("Stick points profile: " + st.StickPointsProfile.Name);
            StateChanged?.Invoke();
        }

        // ── Ray and cursor geometry ───────────────────────────────────────────

        private void UpdateKeyboardCursors(
            in GamepadSnapshot s,
            double mappedLeftX,
            double mappedLeftY,
            double mappedRightX,
            double mappedRightY)
        {
            var settings = AppSettings.Instance;
            var points = settings.StickPointsProfile;
            double now = _cursorClock.Elapsed.TotalSeconds;
            double dt = Math.Clamp(now - _lastCursorTime, 0, 0.05);
            _lastCursorTime = now;

            if (!_cursorInitialized || _lastFreeCursor != settings.FreeCursorEnabled)
                ResetKeyboardCursors();
            _lastFreeCursor = settings.FreeCursorEnabled;

            double leftOriginX = 4 + points.LeftX * KeyboardWidth();
            double leftOriginY = 4 + points.LeftY * KeyboardHeight();
            double rightOriginX = 4 + points.RightX * KeyboardWidth();
            double rightOriginY = 4 + points.RightY * KeyboardHeight();

            LastLeftX = s.LX;
            LastLeftY = s.LY;
            LastRightX = s.RX;
            LastRightY = s.RY;

            if (settings.FreeCursorEnabled)
            {
                double speed = Math.Max(0, settings.FreeCursorSpeed);
                _leftTargetX = Math.Clamp(_leftTargetX + mappedLeftX * speed * dt, 4, 4 + KeyboardWidth());
                _leftTargetY = Math.Clamp(_leftTargetY - mappedLeftY * speed * dt, 4, 4 + KeyboardHeight());
                _rightTargetX = Math.Clamp(_rightTargetX + mappedRightX * speed * dt, 4, 4 + KeyboardWidth());
                _rightTargetY = Math.Clamp(_rightTargetY - mappedRightY * speed * dt, 4, 4 + KeyboardHeight());
                LeftCursorActive = RightCursorActive = true;
            }
            else
            {
                double leftMagnitude = Math.Sqrt(mappedLeftX * mappedLeftX + mappedLeftY * mappedLeftY);
                double rightMagnitude = Math.Sqrt(mappedRightX * mappedRightX + mappedRightY * mappedRightY);
                double maxRay = MaxRayLength();
                _leftTargetX = leftOriginX + mappedLeftX * maxRay * points.LeftRayLength;
                _leftTargetY = leftOriginY - mappedLeftY * maxRay * points.LeftRayLength;
                _rightTargetX = rightOriginX + mappedRightX * maxRay * points.RightRayLength;
                _rightTargetY = rightOriginY - mappedRightY * maxRay * points.RightRayLength;
                LeftCursorActive = settings.CursorLagEnabled || leftMagnitude >= 0.08;
                RightCursorActive = settings.CursorLagEnabled || rightMagnitude >= 0.08;
            }

            LeftRayX = _leftTargetX;
            LeftRayY = _leftTargetY;
            RightRayX = _rightTargetX;
            RightRayY = _rightTargetY;

            if (!settings.CursorLagEnabled || settings.CursorLagSeconds <= 0)
            {
                LeftCursorX = _leftTargetX;
                LeftCursorY = _leftTargetY;
                RightCursorX = _rightTargetX;
                RightCursorY = _rightTargetY;
            }
            else
            {
                double alpha = Math.Clamp(dt / settings.CursorLagSeconds, 0, 1);
                LeftCursorX += (_leftTargetX - LeftCursorX) * alpha;
                LeftCursorY += (_leftTargetY - LeftCursorY) * alpha;
                RightCursorX += (_rightTargetX - RightCursorX) * alpha;
                RightCursorY += (_rightTargetY - RightCursorY) * alpha;
            }

            LeftLen = Distance(leftOriginX, leftOriginY, LeftCursorX, LeftCursorY);
            RightLen = Distance(rightOriginX, rightOriginY, RightCursorX, RightCursorY);
            LeftHit = LeftCursorActive ? HitAt(LeftCursorX, LeftCursorY) : null;
            RightHit = RightCursorActive ? HitAt(RightCursorX, RightCursorY) : null;
        }

        private KeyboardLayout.KeyDef? HitAt(double x, double y)
        {
            foreach (var k in _layout.Keys)
            {
                if (KeyboardLayout.KeyRect(k, AppSettings.Instance.KeySpacing).Contains(x - 4, y - 4))
                    return k;
            }
            return null;
        }

        private static double Distance(double x1, double y1, double x2, double y2)
        {
            double dx = x2 - x1;
            double dy = y2 - y1;
            return Math.Sqrt(dx * dx + dy * dy);
        }

        private double Pitch() => 48 + AppSettings.Instance.KeySpacing;
        private double KeyboardWidth() => _layout.GridW * Pitch();
        private double KeyboardHeight() => _layout.GridH * Pitch();

        /// <summary>Max ray length = key-center distance LeftCtrl -> Backspace in pixels.</summary>
        private double MaxRayLength()
        {
            var a = _layout.FindByVk(Vk.LControl);
            var b = _layout.FindByVk(Vk.Back);
            if (a == null || b == null) return _layout.GridH * Pitch();
            double dx = b.X - a.X, dy = b.Y - a.Y;
            return Math.Sqrt(dx * dx + dy * dy) * Pitch();
        }

        private static double ApplyStickCurve(double value)
        {
            double exponent = AppSettings.Instance.AnalogStickCurveExponent;
            return Math.Sign(value) * Math.Pow(Math.Abs(value), exponent);
        }

        private static void ApplyRadialStickCurve(double x, double y, out double curvedX, out double curvedY)
        {
            double magnitude = Math.Min(1.0, Math.Sqrt(x * x + y * y));
            if (magnitude <= double.Epsilon)
            {
                curvedX = curvedY = 0;
                return;
            }

            double curvedMagnitude = Math.Pow(magnitude, AppSettings.Instance.AnalogStickCurveExponent);
            double scale = curvedMagnitude / magnitude;
            curvedX = x * scale;
            curvedY = y * scale;
        }

        private sealed class BindingRuntimeState
        {
            public bool Previous;
            public bool Modifier;
            public bool Continuous;
            public bool UsedAsModifier;
            public string Action = "None";
        }

        private sealed class ComboRuntimeState
        {
            public bool LastButtonHeld;
            public bool Active;
            public bool ActionHeld;
            public bool ActionPrevious;
            public string Action = "None";
            public List<ushort> Modifiers { get; } = new();
        }


        private enum HeldScrollKind { Up, Down, Left, Right }
        /// <summary>Keyboard-mode button prompts: walks the ACTIVE keyboard
        /// profile bindings and classifies each action for the overlay — key
        /// VKs found on the layout (badge pinned to that key), VKs missing
        /// from the layout (extra virtual keys right of the grid, e.g.
        /// volume/media) and app-level commands (bottom prompt list). Combo
        /// bindings badge every button id they involve; single bindings badge
        /// their one button. Modifiers resolve to their family VK so
        /// "RT = HoldCtrl" pins R2 onto Ctrl. App actions also get their
        /// canonical display label (camel-case split with spaces).</summary>
        internal static void CollectKeyboardPrompts(
            List<ProfileBinding> bindings,
            Func<ushort, bool> isOnLayout,
            Dictionary<ushort, List<string>> keyPrompts,
            List<ushort> extraKeyVks,
            List<(string IconSlot, string Label)> appPrompts)
        {
            foreach (ProfileBinding binding in bindings)
            {
                string action = NormalizeAction(binding.Action);
                if (action == "None" || string.IsNullOrWhiteSpace(action))
                {
                    continue;
                }
                List<string>? buttons = binding.Buttons;
                if (buttons == null || buttons.Count == 0)
                {
                    continue;
                }
                if (IsAppLevelAction(action))
                {
                    string display = System.Text.RegularExpressions.Regex.Replace(
                        action, "(?<=[a-z])(?=[A-Z])", " ");
                    bool alreadyListed = false;
                    foreach ((string IconSlot, string Label) existing in appPrompts)
                    {
                        if (existing.Label == display)
                        {
                            alreadyListed = true;
                            break;
                        }
                    }
                    if (!alreadyListed)
                    {
                        appPrompts.Add((buttons[buttons.Count - 1], display));
                    }
                    continue;
                }
                ushort modifierVk = ModifierForPrompt(action);
                ushort vk = modifierVk;
                if (vk == Vk.None
                    && !TryResolveKeyAction(action, out vk, out bool _))
                {
                    continue;   // mouse-only / cursor-relay actions — no key to pin anywhere
                }
                // "Just like Maps Mode": keys missing from the layout (volume,
                // media transport, NumPad) become extra virtual keys instead
                // of being dropped.
                if (!isOnLayout(vk) && !extraKeyVks.Contains(vk))
                {
                    extraKeyVks.Add(vk);
                }
                if (!keyPrompts.TryGetValue(vk, out List<string>? slots))
                {
                    slots = new List<string>();
                    keyPrompts[vk] = slots;
                }
                foreach (string button in buttons)
                {
                    if (!slots.Contains(button))
                    {
                        slots.Add(button);
                    }
                }
            }
        }

        /// <summary>Modifier-family VK for Hold*/Toggle* actions; 0 when the
        /// action is not a modifier command.</summary>
        private static ushort ModifierForPrompt(string action) => action switch
        {
            "HoldShift" or "ToggleShift" => Vk.LShift,
            "HoldCtrl" or "ToggleCtrl" => Vk.LControl,
            "HoldAlt" or "ToggleAlt" => Vk.LMenu,
            "HoldWin" or "ToggleWin" => Vk.LWin,
            _ => 0
        };

    }
}
