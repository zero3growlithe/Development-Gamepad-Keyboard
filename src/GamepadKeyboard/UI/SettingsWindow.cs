using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace GamepadKeyboard.UI
{
    /// <summary>
    /// Simple settings window (non-modal, singleton). Covers the core knobs:
    /// key spacing, ray scales, mouse speed, legend, startup behavior.
    /// </summary>
    public sealed class SettingsWindow : Window
    {
        private static SettingsWindow? _instance;
        public static void ShowSingleton()
        {
            if (_instance == null)
            {
                _instance = new SettingsWindow();
                _instance.Closed += (_, __) => _instance = null;
                _instance.Show();
            }
            else
            {
                _instance.Activate();
            }
        }

        private readonly TextBox _spacing = new() { Text = "" };
        private readonly TextBox _keyboardMoveSpeed = new() { Text = "" };
        private readonly TextBox _mouseSpeed = new() { Text = "" };
        private readonly TextBox _boost = new() { Text = "" };
        private readonly TextBox _scroll = new() { Text = "" };
        private readonly TextBox _deadzone = new() { Text = "" };
        private readonly TextBox _mouseDeadzone = new() { Text = "" };
        private readonly TextBox _curveExponent = new()
        {
            Text = "",
            ToolTip = "Below 1 responds quickly near the center; 1 is linear; above 1 starts gently and rises toward the edge."
        };
        private readonly CheckBox _absoluteMouse = new() { Content = "Use absolute mouse (remote desktop fix)" };
        private readonly CheckBox _keyRepeat = new() { Content = "Simulate key repeat" };
        private readonly CheckBox _interceptionKeys = new()
        {
            Content = "Send keys through the Interception driver (physical input; fixes Parsec host)"
        };
        private readonly TextBlock _interceptionStatus = new()
        {
            Foreground = System.Windows.Media.Brushes.Gray,
            TextWrapping = TextWrapping.Wrap,
        };
        private readonly CheckBox _specialKeys = new() { Content = "Show special keys" };
        private readonly CheckBox _keyboardPrompts = new() { Content = "Show button prompts (Maps Mode style)" };
        private readonly Slider _promptOffsetXSlider = new()
        {
            Minimum = -100.0,
            Maximum = 100.0,
            TickFrequency = 1.0,
            IsSnapToTickEnabled = false,
            Width = 220,
            VerticalAlignment = VerticalAlignment.Center,
        };
        private readonly Slider _promptOffsetYSlider = new()
        {
            Minimum = -60.0,
            Maximum = 60.0,
            TickFrequency = 1.0,
            IsSnapToTickEnabled = false,
            Width = 220,
            VerticalAlignment = VerticalAlignment.Center,
        };
        private readonly Slider _promptIconScaleSlider = new()
        {
            Minimum = 0.3,
            Maximum = 3.0,
            TickFrequency = 0.05,
            IsSnapToTickEnabled = false,
            Width = 220,
            VerticalAlignment = VerticalAlignment.Center,
        };
        private readonly CheckBox _cursorLag = new() { Content = "Enable cursor lag" };
        private readonly TextBox _cursorLagSeconds = new() { Text = "" };
        private readonly CheckBox _hideLagRays = new() { Content = "Hide rays in cursor lag mode" };
        private readonly CheckBox _freeCursor = new() { Content = "Enable free cursor" };
        private readonly TextBox _freeCursorSpeed = new() { Text = "" };
        private readonly CheckBox _hideCentersAndRays = new() { Content = "Hide center points and rays in free cursor mode" };
        private readonly CheckBox _legend = new() { Content = "Show button legend overlay" };
        private readonly CheckBox _showAtCursor = new() { Content = "Always show keyboard at cursor position" };
        private readonly CheckBox _toastPermanent = new() { Content = "Keep profile toast permanently visible" };
        private readonly CheckBox _runAdmin = new() { Content = "Run as Administrator every launch (restarts with UAC when needed)" };
        private readonly CheckBox _startup = new() { Content = "Run on Windows startup" };
        private readonly CheckBox _startMouse = new() { Content = "Start in mouse mode" };
        private readonly CheckBox _hidHideSession = new() { Content = "Reserve selected controllers while input is enabled" };
        private readonly CheckBox _hidHideLegacy = new() { Content = "Allow legacy persistent-list fallback when session claims are unsupported" };
        private readonly TextBlock _hidHideSelection = new() { VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBox _configFolder = new()
        {
            IsReadOnly = true,
            IsReadOnlyCaretVisible = false,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "Folder that holds settings.json, crash.log and the HidHide recovery journal."
        };
        private string _pendingConfigFolder = string.Empty;
        private List<string> _hidHidePaths = new();
        private readonly List<Action> _numericValidators = new();
        private readonly Dictionary<string, Slider> _keyMapsSliders = new();
        private readonly Dictionary<string, CheckBox> _keyMapsToggles = new();
        private readonly Dictionary<string, TextBlock> _keyMapsValueLabels = new();
        private readonly Dictionary<string, object> _keyMapsLayoutBackup = new();
        private bool _keyMapsSettingsSavedExplicitly;
        private bool _suppressKeyMapsLiveApply;   // while programmatically initializing sliders

        public SettingsWindow()
        {
            Title = "Development Gamepad Keyboard — Settings";
            Width = 680;
            Height = 650;
            MinWidth = 620;
            MinHeight = 520;
            ResizeMode = ResizeMode.CanResize;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;

            var s = Settings.AppSettings.Instance;
            _spacing.Text = s.KeySpacing.ToString("0.#");
            _keyboardMoveSpeed.Text = s.OverlayMoveSpeed.ToString("0.#");
            _mouseSpeed.Text = s.MouseSpeed.ToString("0.#");
            _boost.Text = s.MouseSpeedBoostMultiplier.ToString("0.##");
            _scroll.Text = s.ScrollSpeed.ToString("0.#");
            _deadzone.Text = s.StickDeadzone.ToString("0.###");
            _mouseDeadzone.Text = s.MouseStickDeadzone.ToString("0.###");
            _curveExponent.Text = s.AnalogStickCurveExponent.ToString("0.##");
            _absoluteMouse.IsChecked = s.UseAbsoluteMouse;
            _keyRepeat.IsChecked = s.SimulateKeyRepeat;
            _interceptionKeys.IsChecked = s.InterceptionKeyboard;
            RefreshInterceptionStatus();
            _specialKeys.IsChecked = s.ShowSpecialKeys;
            _keyboardPrompts.IsChecked = s.ShowKeyboardButtonPrompts;
            _promptOffsetXSlider.Value = s.KeyboardPromptOffsetX;
            _promptOffsetYSlider.Value = s.KeyboardPromptOffsetY;
            _promptIconScaleSlider.Value = s.KeyboardPromptIconScale;
            _cursorLag.IsChecked = s.CursorLagEnabled;
            _cursorLagSeconds.Text = s.CursorLagSeconds.ToString("0.###");
            _hideLagRays.IsChecked = s.HideRaysInCursorLag;
            _freeCursor.IsChecked = s.FreeCursorEnabled;
            _freeCursorSpeed.Text = s.FreeCursorSpeed.ToString("0.#");
            _hideCentersAndRays.IsChecked = s.HideCenterPointsAndRaysInFreeCursor;
            _legend.IsChecked = s.ShowButtonLegend;
            _showAtCursor.IsChecked = s.AlwaysShowKeyboardAtCursorPosition;
            _toastPermanent.IsChecked = s.ProfileToastPermanent;
            _runAdmin.IsChecked = s.AdminLaunch;
            _startup.IsChecked = s.RunOnStartup;
            _startMouse.IsChecked = s.StartInMouseMode;
            _hidHideSession.IsChecked = s.HidHideSessionEnabled;
            _hidHideLegacy.IsChecked = s.HidHideLegacyFallbackEnabled;
            _hidHidePaths = s.HidHideDeviceInstancePaths.ToList();
            UpdateHidHideSelectionText();
            _pendingConfigFolder = Settings.ConfigLocationService.CurrentFolder;
            _configFolder.Text = _pendingConfigFolder;

            ConfigureNumericValidation(_spacing, value => value >= 0, "0.#");
            ConfigureNumericValidation(_keyboardMoveSpeed, value => value > 0, "0.#");
            ConfigureNumericValidation(_mouseSpeed, value => value > 0, "0.#");
            ConfigureNumericValidation(_boost, value => value >= 1, "0.##");
            ConfigureNumericValidation(_scroll, value => value > 0, "0.#");
            ConfigureNumericValidation(_deadzone, value => value is >= 0 and <= 0.5, "0.###");
            ConfigureNumericValidation(_mouseDeadzone, value => value is >= 0 and <= 0.5, "0.###");
            ConfigureNumericValidation(_curveExponent, value => value is >= 0.1 and <= 5, "0.##");
            ConfigureNumericValidation(_cursorLagSeconds, value => value >= 0, "0.###");
            ConfigureNumericValidation(_freeCursorSpeed, value => value > 0, "0.#");

            // Binding editors stay outside the tabs so they are always visible.
            var editors = new WrapPanel { Margin = new Thickness(12, 10, 12, 8) };
            var kbBtn = new Button { Content = "Gamepad bindings (keyboard mode)…", Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(0, 0, 8, 0) };
            kbBtn.Click += (_, __) => new BindingsEditorWindow(mouse: false).Show();
            var moBtn = new Button { Content = "Gamepad bindings (mouse mode)…", Padding = new Thickness(10, 3, 10, 3) };
            moBtn.Click += (_, __) => new BindingsEditorWindow(mouse: true).Show();
            var mapsBtn = new Button { Content = "Gamepad bindings (maps mode)…", Padding = new Thickness(10, 3, 10, 3) };
            mapsBtn.Click += (_, __) => new KeyMapsBindingsEditorWindow().Show();
            editors.Children.Add(kbBtn);
            editors.Children.Add(moBtn);
            editors.Children.Add(mapsBtn);

            var tabs = new TabControl { Margin = new Thickness(12, 0, 12, 0) };
            tabs.Items.Add(new TabItem
            {
                Header = "Keyboard",
                Content = new ScrollViewer
                {
                    Content = MakeSettingsForm(BuildKeyboardTabRows()),
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto
                }
            });
            tabs.Items.Add(new TabItem
            {
                Header = "Keyboard Maps",
                Content = new ScrollViewer
                {
                    Content = MakeSettingsForm(BuildKeyMapsLayoutRows()),
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto
                }
            });
            tabs.Items.Add(new TabItem
            {
                Header = "Mouse",
                Content = MakeSettingsForm(
                    ("Mouse speed (px per stick unit):", _mouseSpeed),
                    ("Mouse speed boost multiplier:", _boost),
                    ("Scroll speed:", _scroll),
                    ("Stick deadzone (0.000–0.5):", _mouseDeadzone),
                    ("Analog sensitivity curve (0.1–5; 1 = linear):", _curveExponent),
                    ("", _absoluteMouse))
            });
            tabs.Items.Add(new TabItem
            {
                Header = "Keyboard cursor",
                Content = MakeSettingsForm(
                    ("", _cursorLag),
                    ("Cursor lag (seconds; 0 = instant):", _cursorLagSeconds),
                    ("", _hideLagRays),
                    ("", _freeCursor),
                    ("Free cursor speed (px/second):", _freeCursorSpeed),
                    ("", _hideCentersAndRays))
            });
            tabs.Items.Add(new TabItem
            {
                Header = "Interface & startup",
                Content = MakeSettingsForm(
                    ("", _showAtCursor),
                    ("", _legend),
                    ("", _toastPermanent),
                    ("", _startMouse),
                    ("", _runAdmin),
                    ("", _startup),
                    ("Configuration folder:", MakeConfigFolderRow()))
            });
            tabs.Items.Add(new TabItem
            {
                Header = "HidHide",
                Content = new ScrollViewer
                {
                    Content = BuildHidHideSection(),
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto
                }
            });

            BackupKeyMapsLayout(s.KeyMaps.Layout);

            InitializeKeyMapsLayoutEditors(s);

            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 12, 0, 0)
            };
            var ok = new Button { Content = "OK", Padding = new Thickness(16, 4, 16, 4), Margin = new Thickness(0, 0, 8, 0) };
            ok.Click += (_, __) =>
            {
                Save();
                _keyMapsSettingsSavedExplicitly = true;
                if (!ApplyConfigFolderChange())
                {
                    Close();
                }
            };
            var cancel = new Button { Content = "Cancel", Padding = new Thickness(16, 4, 16, 4) };
            cancel.Click += (_, __) => Close();   // OnClosed restores the pre-open layout
            buttons.Children.Add(ok);
            buttons.Children.Add(cancel);

            buttons.Margin = new Thickness(12);
            var outer = new DockPanel();
            DockPanel.SetDock(editors, Dock.Top);
            DockPanel.SetDock(buttons, Dock.Bottom);
            outer.Children.Add(editors);
            outer.Children.Add(buttons);
            outer.Children.Add(tabs);
            Content = outer;
        }

        private static FrameworkElement MakeSettingsForm(params (string label, FrameworkElement editor)[] rows)
        {
            var grid = new Grid { Margin = new Thickness(12) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(300) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (int i = 0; i < rows.Length; i++)
            {
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var label = new TextBlock
                {
                    Text = rows[i].label,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 5, 10, 5)
                };
                if (rows[i].editor == null)
                {
                    label.FontWeight = FontWeights.SemiBold;
                    label.Margin = new Thickness(0, 12, 10, 5);
                    label.TextAlignment = TextAlignment.Center;
                    Grid.SetRow(label, i);
                    Grid.SetColumnSpan(label, 2);
                    grid.Children.Add(label);
                    continue;
                }
                rows[i].editor.Margin = new Thickness(0, 5, 0, 5);
                Grid.SetRow(label, i);
                Grid.SetColumn(rows[i].editor, 1);
                Grid.SetRow(rows[i].editor, i);
                grid.Children.Add(label);
                grid.Children.Add(rows[i].editor);
            }
            return new ScrollViewer
            {
                Content = grid,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
        }

        // ── Configuration folder ──────────────────────────────────────────
        // The location lives in the pointer file (Settings/ConfigLocationService),
        // never in settings.json — that file sits in the folder it would name.
        // A change is applied on OK only: Cancel and closing the window leave
        // the folder untouched.

        /// <summary>Read-only path + "Browse…" — WPF has no folder dialog, so the
        /// picker is WinForms' FolderBrowserDialog (the project already enables
        /// UseWindowsForms).</summary>
        private FrameworkElement MakeConfigFolderRow()
        {
            Button browse = new()
            {
                Content = "Browse…",
                Padding = new Thickness(10, 3, 10, 3),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            browse.Click += (_, __) => BrowseConfigFolder();

            DockPanel panel = new();
            DockPanel.SetDock(browse, Dock.Right);
            panel.Children.Add(browse);
            panel.Children.Add(_configFolder);
            return panel;
        }

        private void BrowseConfigFolder()
        {
            using System.Windows.Forms.FolderBrowserDialog dialog = new()
            {
                Description = "Choose the folder that should hold settings.json and crash.log",
                UseDescriptionForTitle = true,
                ShowNewFolderButton = true,
                SelectedPath = Settings.ConfigLocationService.CurrentFolder
            };
            if (dialog.ShowDialog() != System.Windows.Forms.DialogResult.OK)
            {
                return;
            }
            string folder = dialog.SelectedPath;
            if (string.Equals(
                    Path.TrimEndingDirectorySeparator(folder),
                    Path.TrimEndingDirectorySeparator(_pendingConfigFolder),
                    StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            if (!Settings.ConfigLocationService.TryPrepareFolder(folder, out string problem))
            {
                MessageBox.Show(this,
                    "This folder cannot be used for the configuration:\n\n" + problem,
                    "Configuration folder", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            _pendingConfigFolder = folder;
            _configFolder.Text = folder;
        }

        /// <summary>
        /// Applies a changed configuration folder: Yes = migrate the files and
        /// restart, No = restart with an empty (fresh) folder, Cancel = nothing
        /// at all. Returns true when the window must stay open (the move was
        /// cancelled or refused); a committed move closes the window and exits
        /// this instance through App.RestartForConfigLocation.
        /// </summary>
        private bool ApplyConfigFolderChange()
        {
            string oldFolder = Settings.ConfigLocationService.CurrentFolder;
            string newFolder = _pendingConfigFolder;
            if (string.Equals(
                    Path.TrimEndingDirectorySeparator(oldFolder),
                    Path.TrimEndingDirectorySeparator(newFolder),
                    StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            MessageBoxResult choice = MessageBox.Show(this,
                "Use this folder for the configuration?\n\n" + newFolder + "\n\n" +
                "Yes — copy settings.json and the other files there, then restart.\n" +
                "No — start there with fresh default settings.\n" +
                "Cancel — keep the current folder (" + oldFolder + ").",
                "Configuration folder", MessageBoxButton.YesNoCancel, MessageBoxImage.Question,
                MessageBoxResult.Cancel);
            if (choice == MessageBoxResult.Cancel)
            {
                ResetPendingConfigFolder(oldFolder);
                return true;
            }

            string targetSettingsPath = Path.Combine(newFolder, Settings.ConfigLocationService.SettingsFileName);
            bool migrate = choice == MessageBoxResult.Yes;
            bool overwriteSettings = false;
            if (migrate && File.Exists(targetSettingsPath))
            {
                // Never replace a settings.json that is already there without a
                // second, explicit yes.
                overwriteSettings = MessageBox.Show(this,
                    "The selected folder already contains a settings.json.\n\n" +
                    "Yes — replace it with the settings of the current folder.\n" +
                    "No — keep the file that is already there.",
                    "Configuration folder", MessageBoxButton.YesNo, MessageBoxImage.Warning,
                    MessageBoxResult.No) == MessageBoxResult.Yes;
            }
            if (!migrate && File.Exists(targetSettingsPath))
            {
                // "Fresh settings" is only honest when there is nothing to load.
                MessageBoxResult continueWithExisting = MessageBox.Show(this,
                    "The selected folder already contains a settings.json, so the app will start " +
                    "with THOSE settings instead of fresh defaults.\n\nContinue?",
                    "Configuration folder", MessageBoxButton.YesNo, MessageBoxImage.Information,
                    MessageBoxResult.No);
                if (continueWithExisting != MessageBoxResult.Yes)
                {
                    ResetPendingConfigFolder(oldFolder);
                    return true;
                }
            }

            // Migration copies the FILE — make sure it matches what the window shows.
            Settings.AppSettings.Save();
            App.Log("config location: moving from " + oldFolder + " to " + newFolder +
                (migrate ? " (migrating files)" : " (fresh settings)"));
            string migrationResult = migrate
                ? Settings.ConfigLocationService.CopyFolderContents(oldFolder, newFolder, overwriteSettings)
                : "no files copied (fresh settings requested)";
            if (!Settings.ConfigLocationService.TrySetCurrentFolder(newFolder, out string pointerProblem))
            {
                MessageBox.Show(this,
                    "The new folder could not be remembered as the configuration location:\n\n" +
                    pointerProblem + "\n\nThe app keeps using " + oldFolder + ".",
                    "Configuration folder", MessageBoxButton.OK, MessageBoxImage.Warning);
                ResetPendingConfigFolder(oldFolder);
                return true;
            }
            // Runs after the pointer write, so this line lands in the NEW folder's log.
            App.Log("config location: now " + Settings.ConfigLocationService.CurrentFolder +
                " (" + migrationResult + ")");

            Close();
            if (!App.RestartForConfigLocation(newFolder))
            {
                MessageBox.Show(
                    "The configuration folder is now:\n\n" + newFolder + "\n\n" +
                    "The app could not restart automatically — start Development Gamepad Keyboard " +
                    "again to use it.",
                    "Configuration folder", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            return true;
        }

        private void ResetPendingConfigFolder(string folder)
        {
            _pendingConfigFolder = folder;
            _configFolder.Text = folder;
        }

        /// <summary>Diagnostics line under the Interception toggle: keeps
        /// the user informed whether the driver/dll path will be used or
        /// keystrokes stay on SendInput (which a Parsec host swallows).</summary>
        private void RefreshInterceptionStatus()
        {
            Native.InterceptionKeyboard.Probe();
            string status = Native.InterceptionKeyboard.Status ?? "";
            if (_interceptionKeys.IsChecked != true)
            {
                status += " (toggle is off — SendInput is used)";
            }
            _interceptionStatus.Text = status;
        }

        /// <summary>Keyboard tab rows: the classic keyboard settings.</summary>
        private (string, FrameworkElement)[] BuildKeyboardTabRows()
        {
            Slider keyOpacity = new()
            {
                Minimum = 0.2,
                Maximum = 1.0,
                TickFrequency = 0.01,
                IsSnapToTickEnabled = true,
                Width = 220,
                VerticalAlignment = VerticalAlignment.Center,
            };
            keyOpacity.Value = Math.Clamp(Settings.AppSettings.Instance.KeyboardKeyOpacity, 0.2, 1.0);
            System.Windows.Controls.TextBlock keyOpacityValue = new()
            {
                Foreground = System.Windows.Media.Brushes.Gray,
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            keyOpacity.ValueChanged += (_, __) =>
            {
                Settings.AppSettings.Instance.KeyboardKeyOpacity = keyOpacity.Value;
                Settings.AppSettings.Save();
                keyOpacityValue.Text = keyOpacity.Value.ToString("0.##", CultureInfo.CurrentCulture);
                AppOrchestrator.NotifyMappingsChanged();
                AppOrchestrator.NotifyKeyMapsLayoutChanged();
            };
            keyOpacityValue.Text = keyOpacity.Value.ToString("0.##", CultureInfo.CurrentCulture);
            StackPanel keyOpacityHost = new() { Orientation = Orientation.Horizontal };
            keyOpacityHost.Children.Add(keyOpacity);
            keyOpacityHost.Children.Add(keyOpacityValue);

            return new (string, FrameworkElement)[]
            {
                ("Key spacing (px gap between keys):", _spacing),
                ("Keyboard key opacity:", keyOpacityHost),
                ("Keyboard move speed:", _keyboardMoveSpeed),
                ("Stick deadzone (0.000–0.5):", _deadzone),
                ("", _keyRepeat),
                ("", _interceptionKeys),
                ("", _interceptionStatus),
                ("", _specialKeys),
                ("", _keyboardPrompts),
                ("Prompt icon offset X:", MakeKeyboardPromptSliderHost(
                    _promptOffsetXSlider, "0.#", value =>
                    {
                        Settings.AppSettings.Instance.KeyboardPromptOffsetX = value;
                    })),
                ("Prompt icon offset Y:", MakeKeyboardPromptSliderHost(
                    _promptOffsetYSlider, "0.#", value =>
                    {
                        Settings.AppSettings.Instance.KeyboardPromptOffsetY = value;
                    })),
                ("Prompt icon scale:", MakeKeyboardPromptSliderHost(
                    _promptIconScaleSlider, "0.##", value =>
                    {
                        Settings.AppSettings.Instance.KeyboardPromptIconScale = value;
                    })),
            };
        }

        /// <summary>Keyboard-tab prompt sliders: live value readout + instant
        /// apply (setting write + Save + RefreshUiCore notify), independent of
        /// the Key Maps layout sliders.</summary>
        private StackPanel MakeKeyboardPromptSliderHost(Slider slider, string format, Action<double> apply)
        {
            System.Windows.Controls.TextBlock valueText = new()
            {
                Foreground = System.Windows.Media.Brushes.Gray,
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            slider.ValueChanged += (_, __) =>
            {
                double value = slider.Value;
                apply(value);
                Settings.AppSettings.Save();
                valueText.Text = value.ToString(format, CultureInfo.CurrentCulture);
                AppOrchestrator.NotifyMappingsChanged();
            };
            valueText.Text = slider.Value.ToString(format, CultureInfo.CurrentCulture);
            StackPanel host = new() { Orientation = Orientation.Horizontal };
            host.Children.Add(slider);
            host.Children.Add(valueText);
            return host;
        }

        /// <summary>Key Maps layout editors — every option a slider (circle
        /// positions/atom spreads, atom/quark sizes, quark distance and the
        /// icon offset), all live-applied while dragging.</summary>
        private (string, FrameworkElement)[] BuildKeyMapsLayoutRows()
        {
            List<(string, FrameworkElement)> rows = new()
            {
                MakeKeyMapsSliderRow("Key size", "KeySize", 0.6, 2.0, 0.05),
                ("── Key Maps circles ──", null!),
            };
            (string key, string label)[] circles =
            {
                ("DPad", "D-Pad"),
                ("Face", "Face buttons"),
                ("LeftStick", "Left analog stick"),
                ("RightStick", "Right analog stick"),
            };
            foreach ((string key, string label) in circles)
            {
                rows.Add(("── " + label + " ──", null!));
                rows.Add(MakeKeyMapsSliderRow(label + " position X", key + "OffsetX", -400, 400, 5));
                rows.Add(MakeKeyMapsSliderRow(label + " position Y", key + "OffsetY", -300, 300, 5));
                rows.Add(MakeKeyMapsSliderRow(label + " atom spread X", key + "SpreadX", 0.0, 3.0, 0.05));
                rows.Add(MakeKeyMapsSliderRow(label + " atom spread Y", key + "SpreadY", 0.0, 3.0, 0.05));
            }

            rows.Add(("── Analog sticks layout ──", null!));
            rows.Add(MakeKeyMapsToggleRow("Uniform stick atom spread", "StickUniformSpread"));
            rows.Add(MakeKeyMapsSliderRow("Left stick center atom Y offset (-200-200)", "LeftStickCenterOffsetY", -200.0, 200.0, 1.0));
            rows.Add(MakeKeyMapsSliderRow("Left stick bottom atom Y offset (-200-200)", "LeftStickBottomOffsetY", -200.0, 200.0, 1.0));
            rows.Add(MakeKeyMapsSliderRow("Right stick center atom Y offset (-200-200)", "RightStickCenterOffsetY", -200.0, 200.0, 1.0));
            rows.Add(MakeKeyMapsSliderRow("Right stick bottom atom Y offset (-200-200)", "RightStickBottomOffsetY", -200.0, 200.0, 1.0));

            rows.Add(("── Atom look (all atoms) ──", null!));
            rows.Add(MakeKeyMapsSliderRow("Atom (big prompt) size", "AtomSize", 0.5, 2.0, 0.05));
            rows.Add(MakeKeyMapsSliderRow("Quark (small prompt) size", "QuarkSize", 0.5, 2.0, 0.05));
            rows.Add(MakeKeyMapsSliderRow("Quark distance X (-2–2)", "QuarkDistanceX", -2.0, 2.0, 0.1));
            rows.Add(MakeKeyMapsSliderRow("Quark distance Y (-2–2)", "QuarkDistanceY", -2.0, 2.0, 0.1));
            rows.Add(MakeKeyMapsSliderRow("Button-icon offset X", "IconOffsetX", -200, 200, 5));
            rows.Add(MakeKeyMapsSliderRow("Button-icon offset Y", "IconOffsetY", -200, 200, 5));
            rows.Add(MakeKeyMapsToggleRow("Show shadow maps", "ShowShadowMaps"));
            rows.Add(MakeKeyMapsToggleRow("Show map name label", "ShowMapNameLabel"));
            rows.Add(MakeKeyMapsToggleRow("Project onto a keyboard", "ProjectKeyboard"));
            rows.Add(MakeKeyMapsSliderRow("Prompt offset X", "PromptOffsetX", -200.0, 200.0, 1.0));
            rows.Add(MakeKeyMapsSliderRow("Prompt offset Y", "PromptOffsetY", -200.0, 200.0, 1.0));
            rows.Add(MakeKeyMapsSliderRow("Additional column keys spacing", "ExtraKeySpacing", 0.2, 2.0, 0.05));
            rows.Add(MakeKeyMapsSliderRow("Inactive quarks alpha", "IdleQuarkAlpha", 0.0, 1.0, 0.01));
            rows.Add(MakeKeyMapsSliderRow("Button icons scale", "IconScale", 0.0, 2.0, 0.05));
            rows.Add(MakeKeyMapsSliderRow("Label font scale", "FontScale", 0.2, 3.0, 0.05));
            rows.Add(("── Select & Start ──", null!));
            rows.Add(MakeKeyMapsSliderRow("Select/Start position X", "SelectStartOffsetX", -400, 400, 5));
            rows.Add(MakeKeyMapsSliderRow("Select/Start position Y", "SelectStartOffsetY", -300, 300, 5));
            rows.Add(MakeKeyMapsSliderRow("Select/Start scale", "SelectStartScale", 0.5, 2.0, 0.05));
            rows.Add(MakeKeyMapsSliderRow("Select/Start spread X", "SelectStartSpreadX", 0.5, 3.0, 0.05));
            return rows.ToArray();
        }

        /// <summary>Builds one labeled slider row for a Key Maps layout property
        /// (live-applied on drag; a read-only value caption shows the current
        /// number and updates as the thumb moves).</summary>
        private (string, FrameworkElement) MakeKeyMapsSliderRow(string label, string propertyName, double minimum, double maximum, double step)
        {
            Slider slider = new()
            {
                Minimum = minimum,
                Maximum = maximum,
                TickFrequency = step,
                IsSnapToTickEnabled = false,
                Width = 240,
                VerticalAlignment = VerticalAlignment.Center,
            };
            TextBlock valueLabel = new()
            {
                MinWidth = 58,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(10, 0, 0, 0),
                Text = slider.Value.ToString("0.#"),
            };
            StackPanel host = new() { Orientation = Orientation.Horizontal };
            host.Children.Add(slider);
            host.Children.Add(valueLabel);
            _keyMapsSliders[propertyName] = slider;
            _keyMapsValueLabels[propertyName] = valueLabel;
            string valueFormat = step < 1.0 ? "0.##" : "0.#";
            slider.ValueChanged += (_, e) =>
            {
                valueLabel.Text = e.NewValue.ToString(valueFormat, CultureInfo.CurrentCulture);
                ApplyKeyMapsSliderChange(propertyName, e.NewValue);
            };
            return (label + ":", host);
        }

        /// <summary>Boolean toggle row for the Key Maps tab, live-applied.</summary>
        private (string, FrameworkElement) MakeKeyMapsToggleRow(string label, string propertyName)
        {
            CheckBox toggle = new() { Content = label, VerticalAlignment = VerticalAlignment.Center };
            _keyMapsToggles[propertyName] = toggle;
            toggle.Click += (_, __) => ApplyKeyMapsSliderChange(propertyName, toggle.IsChecked == true ? 1.0 : 0.0);
            return ("", toggle);
        }

        private void InitializeKeyMapsLayoutEditors(Settings.AppSettings s)
        {
            Settings.KeyMapsLayoutSettings layout = s.KeyMaps.Layout;
            _suppressKeyMapsLiveApply = true;
            foreach (KeyValuePair<string, Slider> pair in _keyMapsSliders)
            {
                double value = typeof(Settings.KeyMapsLayoutSettings).GetProperty(pair.Key)!.GetValue(layout) as double? ?? 0.0;
                pair.Value.Value = value;
                if (_keyMapsValueLabels.TryGetValue(pair.Key, out TextBlock? label))
                {
                    label.Text = value.ToString(pair.Value.TickFrequency < 1.0 ? "0.##" : "0.#", CultureInfo.CurrentCulture);
                }
            }
            foreach (KeyValuePair<string, CheckBox> pair in _keyMapsToggles)
            {
                _suppressKeyMapsLiveApply = true;
                bool flagValue = typeof(Settings.KeyMapsLayoutSettings).GetProperty(pair.Key)!.GetValue(layout) as bool? ?? false;
                pair.Value.IsChecked = flagValue;
            }
            _suppressKeyMapsLiveApply = false;
        }

        /// <summary>Writes one slider value into the layout settings live
        /// (drag → board rebuild in the same tick); skipped while the
        /// initializers are seeding values.</summary>
        private void ApplyKeyMapsSliderChange(string propertyName, double value)
        {
            if (_suppressKeyMapsLiveApply)
            {
                return;
            }
            Settings.KeyMapsLayoutSettings layout = Settings.AppSettings.Instance.KeyMaps.Layout;
                        System.Reflection.PropertyInfo property = typeof(Settings.KeyMapsLayoutSettings).GetProperty(propertyName)!;
            if (property.PropertyType == typeof(bool))
            {
                property.SetValue(layout, value >= 0.5);
            }
            else
            {
                property.SetValue(layout, value);
            }
            layout.Normalize();
            Settings.AppSettings.Save();
            AppOrchestrator.NotifyKeyMapsLayoutChanged();
        }

        private void BackupKeyMapsLayout(Settings.KeyMapsLayoutSettings layout)
        {
            _keyMapsLayoutBackup.Clear();
            foreach (System.Reflection.PropertyInfo property in typeof(Settings.KeyMapsLayoutSettings).GetProperties())
            {
                _keyMapsLayoutBackup[property.Name] = property.GetValue(layout)
                    ?? throw new InvalidOperationException("Key Maps layout property read returned null: " + property.Name);
            }
        }

        /// <summary>Restores the pre-opening Key Maps layout after Cancel.</summary>
        private void RestoreKeyMapsLayout()
        {
            if (_keyMapsLayoutBackup.Count == 0)
            {
                return;
            }
            Settings.KeyMapsLayoutSettings layout = Settings.AppSettings.Instance.KeyMaps.Layout;
            _suppressKeyMapsLiveApply = true;
            foreach (KeyValuePair<string, object> pair in _keyMapsLayoutBackup)
            {
                System.Reflection.PropertyInfo property = typeof(Settings.KeyMapsLayoutSettings).GetProperty(pair.Key)!;
                if (property.PropertyType == typeof(bool))
                {
                    // Toggles restore as booleans; sliders never see them.
                    property.SetValue(layout, pair.Value is true);
                    continue;
                }
                double value = Convert.ToDouble(pair.Value);
                property.SetValue(layout, value);
                if (_keyMapsSliders.TryGetValue(pair.Key, out Slider? slider))
                {
                    slider.Value = value;
                }
            }
            _suppressKeyMapsLiveApply = false;
            Settings.AppSettings.Save();
            AppOrchestrator.NotifyKeyMapsLayoutChanged();
            AppOrchestrator.NotifyMappingsChanged();
        }

        private void Save()
        {
            ValidateNumericFields();
            var s = Settings.AppSettings.Instance;
            var selectedHidHidePaths = _hidHidePaths
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            bool hidHideChanged = s.HidHideSessionEnabled != (_hidHideSession.IsChecked == true)
                || s.HidHideLegacyFallbackEnabled != (_hidHideLegacy.IsChecked == true)
                || !new HashSet<string>(s.HidHideDeviceInstancePaths, StringComparer.OrdinalIgnoreCase)
                    .SetEquals(selectedHidHidePaths);

            s.KeySpacing = ReadValidatedNumber(_spacing);
            s.OverlayMoveSpeed = ReadValidatedNumber(_keyboardMoveSpeed);
            s.MouseSpeed = ReadValidatedNumber(_mouseSpeed);
            s.MouseSpeedBoostMultiplier = ReadValidatedNumber(_boost);
            s.ScrollSpeed = ReadValidatedNumber(_scroll);
            s.StickDeadzone = ReadValidatedNumber(_deadzone);
            s.MouseStickDeadzone = ReadValidatedNumber(_mouseDeadzone);
            s.AnalogStickCurveExponent = ReadValidatedNumber(_curveExponent);
            bool specialKeysChanged = s.ShowSpecialKeys != _specialKeys.IsChecked;
            bool keyboardPromptsChanged = s.ShowKeyboardButtonPrompts != _keyboardPrompts.IsChecked;
            s.UseAbsoluteMouse = _absoluteMouse.IsChecked == true;
            s.ShowSpecialKeys = _specialKeys.IsChecked == true;
            s.ShowKeyboardButtonPrompts = _keyboardPrompts.IsChecked == true;
            s.KeyboardPromptOffsetX = _promptOffsetXSlider.Value;
            s.KeyboardPromptOffsetY = _promptOffsetYSlider.Value;
            s.KeyboardPromptIconScale = _promptIconScaleSlider.Value;
            s.SimulateKeyRepeat = _keyRepeat.IsChecked == true;
            s.InterceptionKeyboard = _interceptionKeys.IsChecked == true;
            RefreshInterceptionStatus();
            s.CursorLagEnabled = _cursorLag.IsChecked == true;
            s.CursorLagSeconds = ReadValidatedNumber(_cursorLagSeconds);
            s.HideRaysInCursorLag = _hideLagRays.IsChecked == true;
            s.FreeCursorEnabled = _freeCursor.IsChecked == true;
            s.FreeCursorSpeed = ReadValidatedNumber(_freeCursorSpeed);
            s.HideCenterPointsAndRaysInFreeCursor = _hideCentersAndRays.IsChecked == true;
            SaveKeyMapsLayout(s);
            s.ShowButtonLegend = _legend.IsChecked == true;
            s.AlwaysShowKeyboardAtCursorPosition = _showAtCursor.IsChecked == true;
            s.ProfileToastPermanent = _toastPermanent.IsChecked == true;
            s.StartInMouseMode = _startMouse.IsChecked == true;
            s.HidHideSessionEnabled = _hidHideSession.IsChecked == true;
            s.HidHideLegacyFallbackEnabled = _hidHideLegacy.IsChecked == true;
            s.HidHideDeviceInstancePaths = selectedHidHidePaths;

            bool wantAdmin = _runAdmin.IsChecked == true;
            bool wantStartup = _startup.IsChecked == true;

            s.AdminLaunch = wantAdmin;
            s.RunOnStartup = wantStartup;
            bool canManageAdminTask = Util.LaunchUtil.IsAdmin();
            if (canManageAdminTask)
                Util.LaunchUtil.SetAdminStartup(wantStartup && wantAdmin);
            if (wantStartup && (!wantAdmin || !canManageAdminTask))
                Util.LaunchUtil.CreateStartupShortcut();
            else
                Util.LaunchUtil.RemoveStartupShortcut();

            Settings.AppSettings.Save();
            AppOrchestrator.NotifyStickPointsChanged();
            if (specialKeysChanged || keyboardPromptsChanged)
            {
                AppOrchestrator.NotifyKeyboardLayoutChanged();
                AppOrchestrator.NotifyKeyMapsLayoutChanged();
            }
            if (hidHideChanged)
                AppOrchestrator.NotifyHidHideSettingsChanged();
        }

        /// <summary>Pushes slider values back into the Key Maps layout (the
        /// sliders already live-apply; this is the authoritative write on OK).</summary>
        private void SaveKeyMapsLayout(Settings.AppSettings s)
        {
            Settings.KeyMapsLayoutSettings layout = s.KeyMaps.Layout;
            foreach (KeyValuePair<string, Slider> pair in _keyMapsSliders)
            {
                typeof(Settings.KeyMapsLayoutSettings).GetProperty(pair.Key)!.SetValue(
                    layout, pair.Value.Value);
            }
            foreach (KeyValuePair<string, CheckBox> pair in _keyMapsToggles)
            {
                typeof(Settings.KeyMapsLayoutSettings).GetProperty(pair.Key)!.SetValue(
                    layout, pair.Value.IsChecked == true);
            }
            layout.Normalize();
        }

        private FrameworkElement BuildHidHideSection()
        {
            var select = new Button
            {
                Content = "Select controllers…",
                Padding = new Thickness(10, 3, 10, 3),
                Margin = new Thickness(0, 0, 8, 0)
            };
            select.Click += (_, __) =>
            {
                var dialog = new HidHideDevicesWindow(_hidHidePaths) { Owner = this };
                if (dialog.ShowDialog() == true)
                {
                    _hidHidePaths = dialog.SelectedPaths.ToList();
                    UpdateHidHideSelectionText();
                }
            };

            var configure = new Button
            {
                Content = "Open HidHide configuration…",
                Padding = new Thickness(10, 3, 10, 3)
            };
            configure.Click += (_, __) =>
            {
                if (!Input.HidHideDeviceCatalog.TryOpenConfiguration(out string error))
                    MessageBox.Show(this, error, "HidHide", MessageBoxButton.OK, MessageBoxImage.Warning);
            };

            var controls = new WrapPanel { Margin = new Thickness(0, 6, 0, 4) };
            controls.Children.Add(select);
            controls.Children.Add(configure);
            controls.Children.Add(_hidHideSelection);
            _hidHideSelection.Margin = new Thickness(10, 4, 0, 0);

            var instructions = new TextBlock
            {
                Text = "In HidHide, add this app to Applications, enable device hiding, and leave inverse cloak off. " +
                       "Legacy fallback temporarily edits HidHide's persistent device list. It restores only entries added by this app " +
                       "on DisableInput/exit and retries cleanup on the next app launch after a crash. Run as Administrator so Windows " +
                       "can restart the controller when the list changes; otherwise reconnect it manually.",
                TextWrapping = TextWrapping.Wrap,
                Foreground = Brushes.DimGray,
                Margin = new Thickness(0, 2, 0, 0)
            };

            var panel = new StackPanel { Margin = new Thickness(12, 12, 12, 4) };
            panel.Children.Add(_hidHideSession);
            _hidHideLegacy.Margin = new Thickness(18, 6, 0, 0);
            panel.Children.Add(_hidHideLegacy);
            panel.Children.Add(controls);
            panel.Children.Add(instructions);
            return new GroupBox { Header = "HidHide controller reservation", Content = panel, Margin = new Thickness(12, 10, 12, 0) };
        }

        private void UpdateHidHideSelectionText()
        {
            _hidHideSelection.Text = _hidHidePaths.Count == 0
                ? "No controller selected"
                : $"{_hidHidePaths.Count} device path{(_hidHidePaths.Count == 1 ? "" : "s")} selected";
        }

        private void ConfigureNumericValidation(TextBox input, Func<double, bool> inRange, string format)
        {
            string previousValue = input.Text;

            void Validate()
            {
                if (double.TryParse(input.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var value)
                    && double.IsFinite(value)
                    && inRange(value))
                {
                    previousValue = value.ToString(format, CultureInfo.CurrentCulture);
                }
                input.Text = previousValue;
            }

            input.LostKeyboardFocus += (_, __) => Validate();
            input.KeyDown += (_, e) =>
            {
                if (e.Key != Key.Enter) return;
                Validate();
                e.Handled = true;
            };
            _numericValidators.Add(Validate);
        }

        private void ValidateNumericFields()
        {
            foreach (var validate in _numericValidators)
                validate();
        }

        private static double ReadValidatedNumber(TextBox input) =>
            double.Parse(input.Text, NumberStyles.Float, CultureInfo.CurrentCulture);

        protected override void OnClosed(EventArgs e)
        {
            if (!_keyMapsSettingsSavedExplicitly)
            {
                RestoreKeyMapsLayout();
            }
            base.OnClosed(e);
        }
    }
}
