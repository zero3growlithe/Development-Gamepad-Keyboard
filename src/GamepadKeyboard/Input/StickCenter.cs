using System;
using System.Globalization;

namespace GamepadKeyboard.Input
{
    /// <summary>
    /// Resting-offset ("stick center") calibration for the four analog axes.
    ///
    /// A pad that was just plugged in, woken up, re-enabled or reached through a
    /// different input path often reports its sticks off-center: the raw resting
    /// value is not zero but some small constant. With a deadzone of 0.1 a resting
    /// offset of 0.15-0.3 still reads as input, which in Mouse mode shows up as a
    /// cursor that keeps drifting (and in Keyboard mode as a deflected ray).
    ///
    /// Every reactivation is a chance to measure that offset and store it as the
    /// new center: the GamepadService calls <see cref="RequestRecenter"/> when the
    /// pad appears, when input is enabled again or when the input source changes.
    /// The capture only accepts readings taken while the sticks are actually at
    /// rest (no button down, no axis beyond <see cref="CaptureCeiling"/>, stable
    /// across frames) so a stick held during a reconnect can never become the new
    /// center.
    ///
    /// Bias is applied in the pre-deadzone domain: the deadzone-compressed snapshot
    /// value is expanded back to the raw estimate, the bias is subtracted there and
    /// the deadzone is applied again around the calibrated center. That way the
    /// deadzone keeps its documented width at the new center instead of growing by
    /// the offset. Allocation-free per reading.
    /// </summary>
    internal sealed class StickCenter
    {
        private const int LeftX = 0;
        private const int LeftY = 1;
        private const int RightX = 2;
        private const int RightY = 3;
        private const int AxisCount = 4;

        // Capture tuning (values are raw axis units, -1..1).
        private const double CaptureCeiling = 0.55;   // any axis beyond this = the user is driving the pad
        private const double CaptureSpread = 0.08;    // max-min across the captured frames of one axis
        private const int CaptureMinFrames = 8;       // ~32 ms at 250 Hz
        private const int CaptureMaxFrames = 250;     // ~1 s: adopt what we have (or give up)
        private const double CaptureTriggerLimit = 0.25;   // triggers above this = the user is using the pad

        private readonly double[] _bias = new double[AxisCount];
        private readonly double[] _sum = new double[AxisCount];
        private readonly double[] _min = new double[AxisCount];
        private readonly double[] _max = new double[AxisCount];
        private readonly double[] _axis = new double[AxisCount];
        private int _captureFrames;
        private bool _pending;
        private string _pendingReason = "startup";

        /// <summary>True while a center measurement is pending or running.</summary>
        public bool Pending => _pending;

        /// <summary>Asks for a fresh center measurement on the next readings. The old
        /// bias is dropped at once: after a device or source change it belongs to a
        /// different input path and would be wrong for the new one.</summary>
        public void RequestRecenter(string reason)
        {
            _pending = true;
            _pendingReason = reason;
            _captureFrames = 0;
            for (int i = 0; i < AxisCount; i++)
            {
                _bias[i] = 0;
            }
        }

        /// <summary>Forgets everything (pad absent or input disabled: the next
        /// activation has to measure its own center).</summary>
        public void Reset()
        {
            _pending = false;
            _captureFrames = 0;
            for (int i = 0; i < AxisCount; i++)
            {
                _bias[i] = 0;
            }
        }

        /// <summary>Applies the stored bias to one reading. While a capture is
        /// pending the reading is also fed to the capture window (<paramref name="capture"/>
        /// is false for readings that must not teach the calibration anything).</summary>
        public GamepadSnapshot Apply(in GamepadSnapshot snapshot, bool capture)
        {
            double deadzone = GamepadSnapshot.Deadzone;
            _axis[LeftX] = Undeadzone(snapshot.LX, deadzone);
            _axis[LeftY] = Undeadzone(snapshot.LY, deadzone);
            _axis[RightX] = Undeadzone(snapshot.RX, deadzone);
            _axis[RightY] = Undeadzone(snapshot.RY, deadzone);

            if (capture && _pending)
            {
                FeedCapture(snapshot);
            }

            return snapshot.WithSticks(
                Deadzone(_axis[LeftX] - _bias[LeftX], deadzone),
                Deadzone(_axis[LeftY] - _bias[LeftY], deadzone),
                Deadzone(_axis[RightX] - _bias[RightX], deadzone),
                Deadzone(_axis[RightY] - _bias[RightY], deadzone));
        }

        /// <summary>One-line state for crash.log / the tray diagnostics.</summary>
        public string Describe()
        {
            return "stick center bias[LX=" + Signed(_bias[LeftX]) +
                   " LY=" + Signed(_bias[LeftY]) +
                   " RX=" + Signed(_bias[RightX]) +
                   " RY=" + Signed(_bias[RightY]) + "]" +
                   (_pending ? " (measuring: " + _pendingReason + ")" : "");
        }

        private static string Signed(double value) =>
            (value < 0 ? "-" : "+") + Math.Abs(value).ToString("0.000", CultureInfo.InvariantCulture);

        // ── Capture window ────────────────────────────────────────────────────

        private void FeedCapture(in GamepadSnapshot snapshot)
        {
            bool userIsDriving = snapshot.A || snapshot.B || snapshot.X || snapshot.Y ||
                                 snapshot.LB || snapshot.RB || snapshot.LS || snapshot.RS ||
                                 snapshot.DUp || snapshot.DDown || snapshot.DLeft || snapshot.DRight ||
                                 snapshot.View || snapshot.Menu || snapshot.Home ||
                                 snapshot.LeftTrigger > CaptureTriggerLimit ||
                                 snapshot.RightTrigger > CaptureTriggerLimit;
            for (int i = 0; i < AxisCount && !userIsDriving; i++)
            {
                if (Math.Abs(_axis[i]) > CaptureCeiling)
                {
                    userIsDriving = true;
                }
            }

            if (userIsDriving)
            {
                // Restart the window: a capture must be made of consecutive
                // at-rest readings, never a mix of pressed and released ones.
                _captureFrames = 0;
                return;
            }

            if (_captureFrames == 0)
            {
                for (int i = 0; i < AxisCount; i++)
                {
                    _sum[i] = _axis[i];
                    _min[i] = _axis[i];
                    _max[i] = _axis[i];
                }
            }
            else
            {
                for (int i = 0; i < AxisCount; i++)
                {
                    _sum[i] += _axis[i];
                    _min[i] = Math.Min(_min[i], _axis[i]);
                    _max[i] = Math.Max(_max[i], _axis[i]);
                }
            }
            _captureFrames++;

            bool stable = true;
            for (int i = 0; i < AxisCount && stable; i++)
            {
                if (_max[i] - _min[i] > CaptureSpread)
                {
                    stable = false;
                }
            }

            if (_captureFrames >= CaptureMinFrames && stable)
            {
                Adopt();
            }
            else if (_captureFrames >= CaptureMaxFrames)
            {
                if (stable)
                {
                    Adopt();
                }
                else
                {
                    // The sticks never held still long enough (or the pad is noisy):
                    // drop the request instead of latching a moving value.
                    App.Log("stick center: gave up measuring after " + _captureFrames +
                            " unstable frames (" + _pendingReason + ") — keeping bias[" +
                            Describe() + "]");
                    _pending = false;
                    _captureFrames = 0;
                }
            }
        }

        private void Adopt()
        {
            for (int i = 0; i < AxisCount; i++)
            {
                _bias[i] = _sum[i] / _captureFrames;
            }
            _pending = false;
            App.Log("stick center: recalibrated (" + _pendingReason + ") from " +
                    _captureFrames + " frames -> " + Describe());
            _captureFrames = 0;
        }

        // ── Deadzone round trip ───────────────────────────────────────────────

        /// <summary>Expands a deadzone-compressed snapshot value back to the raw
        /// axis estimate. A value of exactly 0 means "inside the deadzone", whose
        /// raw value is unknown and irrelevant — it stays 0 and lands back inside
        /// the deadzone after the bias is subtracted.</summary>
        private static double Undeadzone(double value, double deadzone)
        {
            if (value == 0 || deadzone <= 0 || deadzone >= 1)
            {
                return value;
            }
            return Math.Sign(value) * (Math.Abs(value) * (1.0 - deadzone) + deadzone);
        }

        private static double Deadzone(double value, double deadzone)
        {
            double clamped = Math.Clamp(value, -1, 1);
            if (deadzone <= 0 || deadzone >= 1)
            {
                return clamped;
            }
            if (Math.Abs(clamped) < deadzone)
            {
                return 0;
            }
            return Math.Clamp((clamped - Math.Sign(clamped) * deadzone) / (1.0 - deadzone), -1, 1);
        }
    }
}
