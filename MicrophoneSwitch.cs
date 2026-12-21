using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Interop;
using System.Windows.Threading;
using System.Media;
using Forms = System.Windows.Forms;

namespace MicrophoneSwitch
{
    static class Program
    {
        [STAThread] public static void Main(string[] args)
        {
            AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs e) {
                if (new System.Reflection.AssemblyName(e.Name).Name != "NAudio") return null;
                using (var stream = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream("NAudio.dll")) {
                    using (var bytes = new MemoryStream()) { stream.CopyTo(bytes); return System.Reflection.Assembly.Load(bytes.ToArray()); }
                }
            };
            RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
            if (args.Length > 0 && args[0] == "--self-test") { try { SelfTest.Run(); } catch (Exception e) { File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "self-test-result.txt"), e.ToString()); Environment.ExitCode = 1; } return; }
            bool first;
            using (var mutex = new System.Threading.Mutex(true, "Local\\MicrophoneSwitch.Portable", out first))
            {
                if (!first) { Forms.MessageBox.Show("Microphone Switch is already running in the system tray."); return; }
                var app = new Application();
                app.Run(new MainWindow(Array.IndexOf(args, "--startup") >= 0));
            }
        }
    }

    class Settings
    {
        public uint Modifiers = 0;
        public uint Key = 5;
        public bool Sound = true;
        public int SoundVolume = 100;
        public string Source = "", Controlled = "";
        static string FilePath { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MicrophoneSwitch", "settings.txt"); } }
        public static Settings Load()
        {
            var s = new Settings();
            try {
                var lines = File.ReadAllLines(FilePath);
                uint m, k; bool sound;
                if (lines.Length >= 3 && uint.TryParse(lines[0], out m) && uint.TryParse(lines[1], out k) && bool.TryParse(lines[2], out sound) && m <= 15 && k > 0 && k <= 254)
                {
                    s.Modifiers = m; s.Key = k; s.Sound = sound;
                    if (lines.Length >= 5) { s.Source = lines[3]; s.Controlled = lines[4]; }
                    int volume;
                    if (lines.Length >= 6 && int.TryParse(lines[5], out volume)) s.SoundVolume = Math.Max(0, Math.Min(100, volume));
                }
            } catch (IOException) {} catch (UnauthorizedAccessException) {}
            return s;
        }
        public void Save()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
            File.WriteAllLines(FilePath, new[] { Modifiers.ToString(), Key.ToString(), Sound.ToString(), Source, Controlled, SoundVolume.ToString() });
        }
        public bool IsMouse { get { return Key == 5 || Key == 6; } }
        public bool MatchesMouse(uint key, uint modifiers)
        { return IsMouse && Key == key && (Modifiers == 0 || Modifiers == modifiers); }
        public bool MatchesKeyboard(uint key, uint modifiers)
        { return !IsMouse && Key == key && (Modifiers == 0 || Modifiers == modifiers); }
        public string Label { get { return ((Modifiers & 2) != 0 ? "Ctrl + " : "") + ((Modifiers & 1) != 0 ? "Alt + " : "") + ((Modifiers & 4) != 0 ? "Shift + " : "") + ((Modifiers & 8) != 0 ? "Win + " : "") + (Key == 5 ? "侧键 1" : Key == 6 ? "侧键 2" : KeyInterop.KeyFromVirtualKey((int)Key).ToString()); } }
    }

    static class AutoStart
    {
        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string ValueName = "MicrophoneSwitch";
        internal static string Command { get { return "\"" + System.Reflection.Assembly.GetExecutingAssembly().Location + "\" --startup"; } }
        public static bool Enabled
        {
            get { using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey)) return key != null && string.Equals(key.GetValue(ValueName) as string, Command, StringComparison.OrdinalIgnoreCase); }
        }
        public static void SetEnabled(bool enabled)
        {
            if (enabled) {
                using (var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey)) {
                    if (key == null) throw new IOException("无法打开启动项设置");
                    key.SetValue(ValueName, Command, Microsoft.Win32.RegistryValueKind.String);
                }
            } else {
                using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey, true)) if (key != null) key.DeleteValue(ValueName, false);
            }
        }
    }

    class MainWindow : Window
    {
        [DllImport("user32.dll", SetLastError = true)] static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr window, int id);
        readonly Settings settings = Settings.Load();
        readonly TextBlock state = new TextBlock();
        readonly TextBlock device = new TextBlock();
        readonly TextBlock notice = new TextBlock();
        readonly Button toggle = new Button();
        readonly Button binding = new Button();
        readonly CheckBox sound = new CheckBox();
        readonly Slider soundVolume = new Slider();
        readonly TextBlock soundVolumeLabel = new TextBlock();
        readonly CheckBox autoStart = new CheckBox();
        readonly ComboBox sourceChoice = new ComboBox(), controlledChoice = new ComboBox();
        readonly TextBlock bypassState = new TextBlock();
        readonly bool testMode;
        AudioRouter router;
        bool fillingDevices;
        DateTime retryAt = DateTime.MinValue;
        readonly DispatcherTimer timer = new DispatcherTimer();
        readonly Forms.NotifyIcon tray = new Forms.NotifyIcon();
        IntPtr handle;
        bool muted, available, capturing, quitting;
        string lastError = "";
        System.Drawing.Icon liveIcon, mutedIcon;
        HwndSource source;
        SideButtonHook mouseHook;
        KeyboardButtonHook keyboardHook;

        public MainWindow(bool startup = false, bool testMode = false)
        {
            this.testMode = testMode;
            Title = "Microphone Switch";
            Width = 420; Height = 640; ResizeMode = ResizeMode.NoResize; UseLayoutRounding = true;
            if (startup) {
                ShowActivated = false; ShowInTaskbar = false; WindowState = WindowState.Minimized;
                Loaded += delegate { Hide(); WindowState = WindowState.Normal; ShowInTaskbar = true; };
            }
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = Brush("#F8FAF9"); FontFamily = new FontFamily("Microsoft YaHei UI"); FontSize = 14;
            var root = new Grid { Margin = new Thickness(28, 24, 28, 20), Background = Background };
            for (int i = 0; i < 8; i++) root.RowDefinitions.Add(new RowDefinition { Height = i == 1 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
            Content = root;
            var heading = new TextBlock { Text = "麦克风", FontSize = 22, FontWeight = FontWeights.SemiBold, Foreground = Brush("#202724") };
            Add(root, heading, 0);
            var center = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
            toggle.Width = 104; toggle.Height = 104; toggle.Background = Brush("#D8EEE2"); toggle.BorderThickness = new Thickness(0); toggle.Cursor = Cursors.Hand;
            toggle.Template = RoundTemplate(52); toggle.Click += delegate { Toggle(); }; toggle.ToolTip = "切换普通线路静音";
            toggle.Content = Icons.View(Icons.MicOff, 48, "#626B66");
            center.Children.Add(toggle);
            state.FontSize = 20; state.FontWeight = FontWeights.SemiBold; state.HorizontalAlignment = HorizontalAlignment.Center; state.Margin = new Thickness(0, 14, 0, 6);
            center.Children.Add(state);
            device.MaxWidth = 290; device.FontSize = 12; device.Foreground = Brush("#626B66"); device.TextTrimming = TextTrimming.CharacterEllipsis; device.HorizontalAlignment = HorizontalAlignment.Center;
            center.Children.Add(device); Add(root, center, 1);
            var routes = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
            AddChoice(routes, "真实麦克风", sourceChoice);
            AddChoice(routes, "普通线路 · 可静音", controlledChoice);
            bypassState.FontSize = 11; bypassState.Foreground = Brush("#626B66"); bypassState.TextWrapping = TextWrapping.Wrap; bypassState.Margin = new Thickness(0, 6, 0, 0); routes.Children.Add(bypassState);
            var routeCommands = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
            var refreshDevices = new Button { Content = "刷新设备", Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 8, 0) };
            refreshDevices.Click += delegate { RestartRoute(); }; routeCommands.Children.Add(refreshDevices);
            var install = new Button { Content = "获取虚拟驱动", Padding = new Thickness(10, 5, 10, 5) };
            install.Click += delegate { System.Diagnostics.Process.Start("https://vb-audio.com/Cable/"); }; routeCommands.Children.Add(install);
            routes.Children.Add(routeCommands); Add(root, routes, 2);
            var divider = new Border { Height = 1, Background = Brush("#DBE2DD"), Margin = new Thickness(0, 0, 0, 16) }; routes.Children.Add(divider);
            var hotkeyRow = new Grid { Margin = new Thickness(0, 0, 0, 14) };
            hotkeyRow.ColumnDefinitions.Add(new ColumnDefinition()); hotkeyRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var hotkeyLabel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            hotkeyLabel.Children.Add(Icons.View(Icons.Keyboard, 22, "#59665E")); hotkeyLabel.Children.Add(new TextBlock { Text = "快捷键", Margin = new Thickness(10, 0, 0, 0) });
            hotkeyRow.Children.Add(hotkeyLabel);
            binding.Content = settings.Label; binding.MinWidth = 88; binding.Padding = new Thickness(12, 8, 12, 8); binding.Background = Brush("#E9EEEB"); binding.BorderThickness = new Thickness(0); binding.Template = RoundTemplate(6); binding.Cursor = Cursors.Hand; binding.ToolTip = "重新绑定快捷键";
            binding.Click += delegate { BeginCapture(); }; Grid.SetColumn(binding, 1); hotkeyRow.Children.Add(binding); Add(root, hotkeyRow, 4);
            var soundRow = new Grid();
            soundRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); soundRow.ColumnDefinitions.Add(new ColumnDefinition()); soundRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
            var soundLabel = new StackPanel { Orientation = Orientation.Horizontal }; soundLabel.Children.Add(Icons.View(Icons.Volume, 22, "#59665E"));
            sound.Content = "开关音效"; sound.Margin = new Thickness(10, 0, 0, 0); sound.VerticalAlignment = VerticalAlignment.Center; sound.IsChecked = settings.Sound;
            sound.Click += delegate { settings.Sound = sound.IsChecked == true; soundVolume.IsEnabled = settings.Sound; Save(); }; soundLabel.Children.Add(sound); soundRow.Children.Add(soundLabel);
            soundVolume.Minimum = 0; soundVolume.Maximum = 100; soundVolume.TickFrequency = 1; soundVolume.IsSnapToTickEnabled = true; soundVolume.IsMoveToPointEnabled = true;
            soundVolume.Value = settings.SoundVolume; soundVolume.IsEnabled = settings.Sound; soundVolume.VerticalAlignment = VerticalAlignment.Center; soundVolume.Margin = new Thickness(14, 0, 8, 0); soundVolume.ToolTip = "开关音效音量";
            soundVolumeLabel.Text = settings.SoundVolume + "%"; soundVolumeLabel.FontSize = 12; soundVolumeLabel.Foreground = Brush("#626B66"); soundVolumeLabel.VerticalAlignment = VerticalAlignment.Center; soundVolumeLabel.HorizontalAlignment = HorizontalAlignment.Right;
            soundVolume.ValueChanged += delegate { settings.SoundVolume = (int)soundVolume.Value; soundVolumeLabel.Text = settings.SoundVolume + "%"; Save(); };
            Grid.SetColumn(soundVolume, 1); soundRow.Children.Add(soundVolume); Grid.SetColumn(soundVolumeLabel, 2); soundRow.Children.Add(soundVolumeLabel); Add(root, soundRow, 5);
            autoStart.Content = "开机自启动"; autoStart.Margin = new Thickness(32, 14, 0, 0);
            try { autoStart.IsChecked = AutoStart.Enabled; } catch (Exception) { autoStart.IsEnabled = false; autoStart.ToolTip = "无法读取 Windows 启动项设置"; }
            autoStart.Click += delegate {
                try { AutoStart.SetEnabled(autoStart.IsChecked == true); notice.Text = autoStart.IsChecked == true ? "登录 Windows 时自动启动到托盘" : "已关闭开机自启动"; }
                catch (Exception e) { autoStart.IsChecked = !(autoStart.IsChecked == true); notice.Text = "启动项设置失败：" + e.Message; }
            };
            Add(root, autoStart, 6);
            notice.FontSize = 11; notice.Foreground = Brush("#6B746F"); notice.TextWrapping = TextWrapping.Wrap; notice.MinHeight = 30; notice.Margin = new Thickness(0, 16, 0, 0); Add(root, notice, 7);
            sourceChoice.SelectionChanged += RouteChanged; controlledChoice.SelectionChanged += RouteChanged;
            PreviewKeyDown += CaptureKey;
            Deactivated += delegate { if (capturing) CancelCapture(); };
            SourceInitialized += delegate {
                handle = new WindowInteropHelper(this).Handle; source = HwndSource.FromHwnd(handle); source.AddHook(Hook);
                mouseHook = new SideButtonHook(MousePressed);
                keyboardHook = new KeyboardButtonHook(KeyboardPressed);
                if (!RegisterBinding(settings.Modifiers, settings.Key)) notice.Text = "快捷键不可用，请重新绑定。";
                else notice.Text = "关闭窗口后继续在托盘运行";
            };
            Closing += delegate(object sender, System.ComponentModel.CancelEventArgs e) { if (!quitting) { e.Cancel = true; CancelCapture(); Hide(); } };
            Closed += delegate { timer.Stop(); if (router != null) router.Dispose(); UnregisterHotKey(handle, 1); if (mouseHook != null) mouseHook.Dispose(); if (keyboardHook != null) keyboardHook.Dispose(); if (source != null) source.RemoveHook(Hook); tray.Dispose(); if (liveIcon != null) liveIcon.Dispose(); if (mutedIcon != null) mutedIcon.Dispose(); };
            SetupTray(); RestartRoute();
            timer.Interval = TimeSpan.FromMilliseconds(750); timer.Tick += delegate { Refresh(); }; timer.Start();
        }
        static Brush Brush(string color) { return new SolidColorBrush((Color)ColorConverter.ConvertFromString(color)); }
        static void Add(Grid grid, UIElement child, int row) { Grid.SetRow(child, row); grid.Children.Add(child); }
        static void AddChoice(StackPanel panel, string title, ComboBox choice)
        {
            var row = new Grid { Margin = new Thickness(0, 8, 0, 0) }; row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(126) }); row.ColumnDefinitions.Add(new ColumnDefinition());
            row.Children.Add(new TextBlock { Text = title, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Foreground = Brush("#59665E") });
            choice.Height = 30; choice.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            var text = new FrameworkElementFactory(typeof(TextBlock)); text.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("Name")); text.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
            text.SetBinding(FrameworkElement.ToolTipProperty, new System.Windows.Data.Binding("Name")); text.SetValue(FrameworkElement.MaxWidthProperty, 360.0);
            choice.ItemTemplate = new DataTemplate { VisualTree = text }; Grid.SetColumn(choice, 1); row.Children.Add(choice); panel.Children.Add(row);
        }
        static void Choose(ComboBox choice, System.Collections.Generic.List<RouteDevice> devices, string id)
        {
            choice.ItemsSource = devices; choice.SelectedIndex = -1;
            for (int i = 0; i < devices.Count; i++) if (devices[i].Id == id) { choice.SelectedIndex = i; return; }
            if (id == "" && devices.Count > 0) choice.SelectedIndex = 0;
        }
        void FillDevices()
        {
            fillingDevices = true;
            try {
                Choose(sourceChoice, AudioRouter.Devices(NAudio.CoreAudioApi.DataFlow.Capture, false), settings.Source);
                var outputs = AudioRouter.Devices(NAudio.CoreAudioApi.DataFlow.Render, true);
                Choose(controlledChoice, outputs, settings.Controlled);
            } finally { fillingDevices = false; }
        }
        void RouteChanged(object sender, SelectionChangedEventArgs e)
        {
            if (fillingDevices) return;
            var mic = sourceChoice.SelectedItem as RouteDevice; var normal = controlledChoice.SelectedItem as RouteDevice;
            settings.Source = mic == null ? settings.Source : mic.Id; settings.Controlled = normal == null ? settings.Controlled : normal.Id;
            Save(); RestartRoute();
        }
        void RestartRoute()
        {
            if (router != null) { router.Dispose(); router = null; }
            retryAt = DateTime.UtcNow.AddSeconds(10);
            try {
                FillDevices();
                var mic = sourceChoice.SelectedItem as RouteDevice; var normal = controlledChoice.SelectedItem as RouteDevice;
                if (mic == null) throw new InvalidOperationException("未找到所选真实麦克风");
                if (normal == null) throw new InvalidOperationException("未找到虚拟线路，请安装 VB-CABLE 驱动");
                if (!testMode) router = new AudioRouter(mic.Id, normal.Id, muted);
                lastError = "";
                bypassState.Text = "Oopz 输入：" + mic.Name;
                device.Text = "普通软件输入：" + normal.Name.Replace("Input", "Output"); device.ToolTip = device.Text;
            } catch (Exception e) { lastError = e.Message; }
            UpdateRouteState();
        }
        void UpdateRouteState()
        {
            available = router != null && router.Running;
            toggle.IsEnabled = available;
            toggle.Content = Icons.View(muted ? Icons.MicOff : Icons.Mic, 48, available ? (muted ? "#A33D43" : "#1B6547") : "#626B66");
            toggle.Background = Brush(muted ? "#F7DEE0" : "#D8EEE2"); tray.Icon = muted ? mutedIcon : liveIcon;
            state.Text = available ? (muted ? "普通线路已关闭" : "普通线路已开启") : "线路未连接";
            state.Foreground = Brush(available ? (muted ? "#A33D43" : "#1B6547") : "#626B66");
            tray.Text = available ? state.Text + " · " + settings.Label : "虚拟线路未连接";
            if (!available) { device.Text = lastError; device.ToolTip = lastError; bypassState.Text = "Oopz 仍可直接使用真实麦克风"; }
        }
        static ControlTemplate RoundTemplate(double radius)
        {
            var border = new FrameworkElementFactory(typeof(Border)); border.SetValue(Border.CornerRadiusProperty, new CornerRadius(radius)); border.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding("Background") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
            var presenter = new FrameworkElementFactory(typeof(ContentPresenter)); presenter.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center); presenter.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center); presenter.SetBinding(FrameworkElement.MarginProperty, new System.Windows.Data.Binding("Padding") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent }); border.AppendChild(presenter);
            var template = new ControlTemplate(typeof(Button)) { VisualTree = border };
            var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true }; hover.Setters.Add(new Setter(UIElement.OpacityProperty, .8)); template.Triggers.Add(hover);
            var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false }; disabled.Setters.Add(new Setter(UIElement.OpacityProperty, .45)); template.Triggers.Add(disabled); return template;
        }
        void SetupTray()
        {
            liveIcon = Icons.Tray(false); mutedIcon = Icons.Tray(true); tray.Icon = liveIcon; tray.Text = "Microphone Switch";
            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("切换麦克风", null, delegate { Toggle(); });
            menu.Items.Add("打开", null, delegate { Show(); Activate(); });
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add("退出", null, delegate { quitting = true; Close(); });
            tray.ContextMenuStrip = menu; tray.DoubleClick += delegate { Show(); Activate(); }; tray.Visible = true;
        }
        internal void FinishTest() { quitting = true; Close(); }
        internal bool TestHotkey() { bool success = RegisterHotKey(handle, 99, 0x4003, 135); if (success) UnregisterHotKey(handle, 99); return success; }
        internal void TestDeviceLabels()
        {
            if (!testMode) throw new InvalidOperationException("Preview requires test mode");
            var sample = new RouteDevice { Id = "test-mic", Name = "耳机式麦克风 (USB Audio Device)" };
            var cable = new RouteDevice { Id = "test-cable", Name = "CABLE Input (VB-Audio Virtual Cable)" };
            fillingDevices = true;
            try {
                Choose(sourceChoice, new System.Collections.Generic.List<RouteDevice> { sample }, sample.Id);
                Choose(controlledChoice, new System.Collections.Generic.List<RouteDevice> { cable }, cable.Id);
            } finally { fillingDevices = false; }
            UpdateLayout();
            Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(delegate {}));
            if (!ContainsText(sourceChoice, sample.Name) || !ContainsText(controlledChoice, cable.Name)) throw new Exception("Selected device text binding is empty");
            sourceChoice.IsDropDownOpen = true;
            Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(delegate {}));
            var item = sourceChoice.ItemContainerGenerator.ContainerFromIndex(0) as DependencyObject;
            if (item == null || !ContainsText(item, sample.Name)) throw new Exception("Dropdown device text binding is empty");
            sourceChoice.IsDropDownOpen = false;
            bypassState.Text = "Oopz 输入：" + sample.Name;
        }
        static bool ContainsText(DependencyObject parent, string expected)
        {
            var label = parent as TextBlock;
            if (label != null && label.Text == expected) return true;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++) if (ContainsText(VisualTreeHelper.GetChild(parent, i), expected)) return true;
            return false;
        }
        void Save() { try { settings.Save(); } catch (Exception e) { notice.Text = "设置保存失败：" + e.Message; } }
        void Refresh()
        {
            if (testMode) return;
            if (router == null || !router.Running) {
                if (router != null) lastError = router.Error;
                if (DateTime.UtcNow >= retryAt) RestartRoute(); else UpdateRouteState();
            } else {
                try { if (router.SourceMuted) notice.Text = "真实麦克风被系统静音，所有线路均无声音"; else if (notice.Text == "真实麦克风被系统静音，所有线路均无声音") notice.Text = "关闭窗口后继续在托盘运行"; }
                catch (Exception e) { lastError = e.Message; router.Dispose(); router = null; UpdateRouteState(); }
            }
        }
        void Toggle()
        {
            if (capturing || router == null || !router.Running) return;
            try {
                muted = !muted; router.Muted = muted; UpdateRouteState(); if (settings.Sound) Sounds.Play(muted, settings.SoundVolume);
            } catch (Exception e) { notice.Text = "切换失败：" + e.Message; Refresh(); }
        }
        IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        { if (msg == 0x312 && wParam.ToInt32() == 1) { Toggle(); handled = true; } return IntPtr.Zero; }
        void BeginCapture()
        {
            capturing = true; UnregisterHotKey(handle, 1); binding.Content = "按下按键…"; notice.Text = "按下键盘键或鼠标侧键，Esc 取消"; binding.Focus();
        }
        void CancelCapture()
        {
            if (!capturing) return; capturing = false; binding.Content = settings.Label;
            notice.Text = RegisterBinding(settings.Modifiers, settings.Key) ? "关闭窗口后继续在托盘运行" : "快捷键不可用，请重新绑定。";
        }
        bool RegisterBinding(uint mods, uint key)
        {
            if (key == 5 || key == 6) return mouseHook != null && mouseHook.Available;
            if (mods == 0) return keyboardHook != null && keyboardHook.Available;
            return RegisterHotKey(handle, 1, mods | 0x4000, key);
        }
        bool KeyboardPressed(uint key)
        {
            if (!capturing && settings.Modifiers == 0 && settings.MatchesKeyboard(key, 0)) {
                Dispatcher.BeginInvoke(new Action(Toggle)); return true;
            }
            return false;
        }
        bool MousePressed(uint key, uint mods)
        {
            if (capturing) {
                // Keep the hook callback short; settings and audio work run after it returns.
                Dispatcher.BeginInvoke(new Action(delegate { if (capturing) CompleteBinding(mods, key); }));
                return true;
            }
            if (settings.MatchesMouse(key, mods)) {
                Dispatcher.BeginInvoke(new Action(Toggle)); return true;
            }
            return false;
        }
        void CompleteBinding(uint mods, uint vk)
        {
            if (vk == 0 || !RegisterBinding(mods, vk)) { notice.Text = "该快捷键不可用，请换一个按键，或 Esc 取消。"; return; }
            settings.Modifiers = mods; settings.Key = vk; capturing = false; binding.Content = settings.Label; notice.Text = "关闭窗口后继续在托盘运行"; Save();
        }
        void CaptureKey(object sender, KeyEventArgs e)
        {
            if (!capturing) return;
            e.Handled = true; Key key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key == Key.Escape) { CancelCapture(); return; }
            if (key == Key.LeftCtrl || key == Key.RightCtrl || key == Key.LeftAlt || key == Key.RightAlt || key == Key.LeftShift || key == Key.RightShift || key == Key.LWin || key == Key.RWin) return;
            uint mods = 0; var current = Keyboard.Modifiers;
            if ((current & ModifierKeys.Alt) != 0) mods |= 1; if ((current & ModifierKeys.Control) != 0) mods |= 2; if ((current & ModifierKeys.Shift) != 0) mods |= 4; if ((current & ModifierKeys.Windows) != 0) mods |= 8;
            uint vk = (uint)KeyInterop.VirtualKeyFromKey(key);
            CompleteBinding(mods, vk);
        }
    }

    sealed class KeyboardButtonHook : IDisposable
    {
        delegate IntPtr HookProc(int code, IntPtr message, IntPtr data);
        [StructLayout(LayoutKind.Sequential)] struct KeyData { public uint Key, Scan, Flags, Time; public UIntPtr ExtraInfo; }
        [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetWindowsHookEx(int type, HookProc callback, IntPtr module, uint thread);
        [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string name);
        readonly HookProc callback;
        readonly Func<uint, bool> pressed;
        readonly bool[] down = new bool[256], consumed = new bool[256];
        IntPtr hook;
        public bool Available { get { return hook != IntPtr.Zero; } }
        public KeyboardButtonHook(Func<uint, bool> pressed) : this(pressed, true) {}
        internal KeyboardButtonHook(Func<uint, bool> pressed, bool install)
        { this.pressed = pressed; callback = Callback; if (install) hook = SetWindowsHookEx(13, callback, GetModuleHandle(null), 0); }
        internal bool Process(uint key, bool isDown)
        {
            if (key >= down.Length) return false;
            int index = (int)key;
            if (isDown) {
                if (!down[index]) { down[index] = true; consumed[index] = pressed(key); }
                return consumed[index];
            }
            bool result = consumed[index]; down[index] = false; consumed[index] = false; return result;
        }
        IntPtr Callback(int code, IntPtr message, IntPtr data)
        {
            int msg = message.ToInt32();
            if (code >= 0 && (msg == 0x100 || msg == 0x101 || msg == 0x104 || msg == 0x105)) {
                var key = (KeyData)Marshal.PtrToStructure(data, typeof(KeyData));
                if (Process(key.Key, msg == 0x100 || msg == 0x104)) return new IntPtr(1);
            }
            return CallNextHookEx(hook, code, message, data);
        }
        public void Dispose() { if (hook != IntPtr.Zero) { UnhookWindowsHookEx(hook); hook = IntPtr.Zero; } }
    }

    sealed class SideButtonHook : IDisposable
    {
        delegate IntPtr HookProc(int code, IntPtr message, IntPtr data);
        [StructLayout(LayoutKind.Sequential)] struct MouseData { public int X, Y; public uint Data, Flags, Time; public UIntPtr ExtraInfo; }
        [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetWindowsHookEx(int type, HookProc callback, IntPtr module, uint thread);
        [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
        [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string name);
        readonly HookProc callback;
        readonly Func<uint, uint, bool> pressed;
        readonly bool[] down = new bool[2], consumed = new bool[2];
        IntPtr hook;
        public bool Available { get { return hook != IntPtr.Zero; } }
        public SideButtonHook(Func<uint, uint, bool> pressed) : this(pressed, true) {}
        internal SideButtonHook(Func<uint, uint, bool> pressed, bool install)
        { this.pressed = pressed; callback = Callback; if (install) hook = SetWindowsHookEx(14, callback, GetModuleHandle(null), 0); }
        static uint Modifiers()
        {
            uint mods = 0;
            if (GetAsyncKeyState(0x12) < 0) mods |= 1; if (GetAsyncKeyState(0x11) < 0) mods |= 2;
            if (GetAsyncKeyState(0x10) < 0) mods |= 4; if (GetAsyncKeyState(0x5B) < 0 || GetAsyncKeyState(0x5C) < 0) mods |= 8;
            return mods;
        }
        internal bool Process(uint button, bool isDown, uint mods)
        {
            if (button != 1 && button != 2) return false;
            int index = (int)button - 1;
            if (isDown) {
                if (!down[index]) { down[index] = true; consumed[index] = pressed(button == 1 ? 5u : 6u, mods); }
                return consumed[index];
            }
            bool result = consumed[index]; down[index] = false; consumed[index] = false; return result;
        }
        IntPtr Callback(int code, IntPtr message, IntPtr data)
        {
            if (code >= 0 && (message.ToInt32() == 0x20B || message.ToInt32() == 0x20C)) {
                var mouse = (MouseData)Marshal.PtrToStructure(data, typeof(MouseData));
                if (Process(mouse.Data >> 16, message.ToInt32() == 0x20B, Modifiers())) return new IntPtr(1);
            }
            return CallNextHookEx(hook, code, message, data);
        }
        public void Dispose() { if (hook != IntPtr.Zero) { UnhookWindowsHookEx(hook); hook = IntPtr.Zero; } }
    }

    static class Sounds
    {
        static SoundPlayer on, off;
        static MemoryStream onStream, offStream;
        static int cachedVolume = -1;
        public static void Play(bool muted, int volume)
        {
            volume = Math.Max(0, Math.Min(100, volume));
            if (volume == 0) return;
            try {
                if (cachedVolume != volume) {
                    if (on != null) on.Dispose(); if (off != null) off.Dispose();
                    if (onStream != null) onStream.Dispose(); if (offStream != null) offStream.Dispose();
                    onStream = Create(false, volume); offStream = Create(true, volume);
                    on = new SoundPlayer(onStream); off = new SoundPlayer(offStream); cachedVolume = volume;
                }
                (muted ? off : on).Play();
            } catch (Exception) { cachedVolume = -1; }
        }
        static MemoryStream Create(bool muted, int volume)
        {
            const int rate = 22050;
            // Distinguish state by register, note count and rhythm, not only pitch direction.
            double[] frequencies = muted ? new[] { 392.0, 196.0 } : new[] { 660.0, 990.0, 1320.0 };
            double[] lengths = muted ? new[] { .10, .22 } : new[] { .065, .065, .13 };
            double gap = muted ? .065 : .025;
            int count = 0;
            for (int note = 0; note < lengths.Length; note++) count += (int)(lengths[note] * rate) + (note == lengths.Length - 1 ? 0 : (int)(gap * rate));
            var stream = new MemoryStream(); var w = new BinaryWriter(stream);
            w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(36 + count * 2); w.Write(Encoding.ASCII.GetBytes("WAVEfmt ")); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16); w.Write(Encoding.ASCII.GetBytes("data")); w.Write(count * 2);
            for (int note = 0; note < lengths.Length; note++) {
                int samples = (int)(lengths[note] * rate);
                for (int i = 0; i < samples; i++) {
                    double phase = 2 * Math.PI * frequencies[note] * i / rate;
                    double tone = muted ? Math.Sin(phase) : .85 * Math.Sin(phase) + .15 * Math.Sin(2 * phase);
                    double envelope = Math.Min(1, i / (rate * .008)) * Math.Min(1, (samples - 1 - i) / (rate * .025));
                    w.Write((short)(tone * envelope * 3800 * volume / 100.0));
                }
                if (note < lengths.Length - 1) for (int i = 0; i < (int)(gap * rate); i++) w.Write((short)0);
            }
            stream.Position = 0; return stream;
        }
        internal static void VerifyWaveData()
        {
            foreach (bool muted in new[] { false, true }) using (var stream = Create(muted, 100)) {
                byte[] bytes = stream.ToArray(); int peak = 0;
                if (BitConverter.ToInt32(bytes, 40) != bytes.Length - 44) throw new Exception("Invalid sound WAV length");
                for (int i = 44; i < bytes.Length; i += 2) peak = Math.Max(peak, Math.Abs((int)BitConverter.ToInt16(bytes, i)));
                if (peak == 0 || peak > 3800) throw new Exception("Invalid sound amplitude");
            }
        }
    }

    // Core Audio vtables must retain their native method order.
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class Enumerator {}
    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] interface IDeviceEnumerator
    {
        void EnumAudioEndpoints(int flow, int mask, out IntPtr devices);
        void GetDefaultAudioEndpoint(int flow, int role, out IDevice device);
        void GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IDevice device);
        void RegisterEndpointNotificationCallback(IntPtr callback);
        void UnregisterEndpointNotificationCallback(IntPtr callback);
    }
    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] interface IDevice
    {
        void Activate(ref Guid iid, int context, IntPtr parameters, [MarshalAs(UnmanagedType.IUnknown)] out object result);
        void OpenPropertyStore(int access, out IPropertyStore store);
        void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        void GetState(out int state);
    }
    [StructLayout(LayoutKind.Sequential)] struct PropertyKey { public Guid Format; public uint Id; }
    [StructLayout(LayoutKind.Explicit, Size = 24)] struct PropVariant { [FieldOffset(0)] public ushort Type; [FieldOffset(8)] public IntPtr Pointer; }
    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] interface IPropertyStore
    {
        void GetCount(out uint count); void GetAt(uint index, out PropertyKey key); void GetValue(ref PropertyKey key, out PropVariant value); void SetValue(ref PropertyKey key, ref PropVariant value); void Commit();
    }
    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)] interface IEndpointVolume
    {
        void RegisterControlChangeNotify(IntPtr callback); void UnregisterControlChangeNotify(IntPtr callback); void GetChannelCount(out uint count);
        void SetMasterVolumeLevel(float level, ref Guid context); void SetMasterVolumeLevelScalar(float level, ref Guid context); void GetMasterVolumeLevel(out float level); void GetMasterVolumeLevelScalar(out float level);
        void SetChannelVolumeLevel(uint channel, float level, ref Guid context); void SetChannelVolumeLevelScalar(uint channel, float level, ref Guid context); void GetChannelVolumeLevel(uint channel, out float level); void GetChannelVolumeLevelScalar(uint channel, out float level);
        void SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid context); void GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
        void GetVolumeStepInfo(out uint step, out uint count); void VolumeStepUp(ref Guid context); void VolumeStepDown(ref Guid context); void QueryHardwareSupport(out uint mask); void GetVolumeRange(out float min, out float max, out float increment);
    }
    class AudioEndpoint : IDisposable
    {
        [DllImport("ole32.dll")] static extern int PropVariantClear(ref PropVariant value);
        IDeviceEnumerator enumerator; IDevice device; IEndpointVolume volume;
        public AudioEndpoint()
        {
            try {
                enumerator = (IDeviceEnumerator)new Enumerator(); enumerator.GetDefaultAudioEndpoint(1, 0, out device);
                var iid = typeof(IEndpointVolume).GUID; object obj; device.Activate(ref iid, 23, IntPtr.Zero, out obj); volume = (IEndpointVolume)obj;
            } catch { Dispose(); throw; }
        }
        public bool Muted { get { bool value; volume.GetMute(out value); return value; } }
        public string Name
        {
            get {
                IPropertyStore store = null; PropVariant value = new PropVariant();
                try { device.OpenPropertyStore(0, out store); var key = new PropertyKey { Format = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), Id = 14 }; store.GetValue(ref key, out value); return value.Type == 31 ? Marshal.PtrToStringUni(value.Pointer) : "默认麦克风"; }
                catch { return "默认麦克风"; }
                finally { PropVariantClear(ref value); if (store != null) Marshal.ReleaseComObject(store); }
            }
        }
        public void Dispose() { if (volume != null) { Marshal.ReleaseComObject(volume); volume = null; } if (device != null) { Marshal.ReleaseComObject(device); device = null; } if (enumerator != null) { Marshal.ReleaseComObject(enumerator); enumerator = null; } }
    }

    static class Icons
    {
        public const string Mic = "M480-400q-50 0-85-35t-35-85v-240q0-50 35-85t85-35q50 0 85 35t35 85v240q0 50-35 85t-85 35Zm0-240Zm-40 520v-123q-104-14-172-93t-68-184h80q0 83 58.5 141.5T480-320q83 0 141.5-58.5T680-520h80q0 105-68 184t-172 93v123h-80Zm40-360q17 0 28.5-11.5T520-520v-240q0-17-11.5-28.5T480-800q-17 0-28.5 11.5T440-760v240q0 17 11.5 28.5T480-480Z";
        public const string MicOff = "m710-362-58-58q14-23 21-48t7-52h80q0 44-13 83.5T710-362ZM480-594Zm112 112-72-72v-206q0-17-11.5-28.5T480-800q-17 0-28.5 11.5T440-760v126l-80-80v-46q0-50 35-85t85-35q50 0 85 35t35 85v240q0 11-2.5 20t-5.5 18ZM440-120v-123q-104-14-172-93t-68-184h80q0 83 57.5 141.5T480-320q34 0 64.5-10.5T600-360l57 57q-29 23-63.5 39T520-243v123h-80Zm352 64L56-792l56-56 736 736-56 56Z";
        public const string Keyboard = "M160-200q-33 0-56.5-23.5T80-280v-400q0-33 23.5-56.5T160-760h640q33 0 56.5 23.5T880-680v400q0 33-23.5 56.5T800-200H160Zm0-80h640v-400H160v400Zm160-40h320v-80H320v80ZM200-440h80v-80h-80v80Zm120 0h80v-80h-80v80Zm120 0h80v-80h-80v80Zm120 0h80v-80h-80v80Zm120 0h80v-80h-80v80ZM200-560h80v-80h-80v80Zm120 0h80v-80h-80v80Zm120 0h80v-80h-80v80Zm120 0h80v-80h-80v80Zm120 0h80v-80h-80v80ZM160-280v-400 400Z";
        public const string Volume = "M560-131v-82q90-26 145-100t55-168q0-94-55-168T560-749v-82q124 28 202 125.5T840-481q0 127-78 224.5T560-131ZM120-360v-240h160l200-200v640L280-360H120Zm440 40v-322q47 22 73.5 66t26.5 96q0 51-26.5 94.5T560-320ZM400-606l-86 86H200v80h114l86 86v-252ZM300-480Z";
        public static FrameworkElement View(string data, double size, string color)
        {
            var canvas = new Canvas { Width = 960, Height = 960 };
            var path = new System.Windows.Shapes.Path { Data = Parse(data), Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color)) }; canvas.Children.Add(path);
            return new Viewbox { Width = size, Height = size, Child = canvas };
        }
        // Convert the official SVG relative and smooth quadratic commands to WPF geometry.
        public static Geometry Parse(string data)
        {
            var tokens = Regex.Matches(data, @"[A-Za-z]|[-+]?(?:\d*\.\d+|\d+)"); int i = 0; char command = 'M'; Point p = new Point(), start = new Point(), control = new Point(); bool quadratic = false;
            var geometry = new StreamGeometry { FillRule = FillRule.Nonzero };
            using (var ctx = geometry.Open()) {
                while (i < tokens.Count) {
                    if (char.IsLetter(tokens[i].Value[0])) command = tokens[i++].Value[0];
                    bool relative = char.IsLower(command); char op = char.ToUpperInvariant(command);
                    if (op == 'Z') { ctx.LineTo(start, true, false); p = start; quadratic = false; continue; }
                    Func<double> number = delegate { return double.Parse(tokens[i++].Value, CultureInfo.InvariantCulture); };
                    if (op == 'M' || op == 'L') { double x = number(), y = number(); p = new Point(x + (relative ? p.X : 0), y + (relative ? p.Y : 0)); if (op == 'M') { ctx.BeginFigure(p + new Vector(0, 960), true, true); start = p; command = relative ? 'l' : 'L'; } else ctx.LineTo(p + new Vector(0, 960), true, false); quadratic = false; }
                    else if (op == 'H' || op == 'V') { double n = number(); p = op == 'H' ? new Point(n + (relative ? p.X : 0), p.Y) : new Point(p.X, n + (relative ? p.Y : 0)); ctx.LineTo(p + new Vector(0, 960), true, false); quadratic = false; }
                    else if (op == 'Q' || op == 'T') {
                        Point c;
                        if (op == 'Q') { double x = number(), y = number(); c = new Point(x + (relative ? p.X : 0), y + (relative ? p.Y : 0)); } else c = quadratic ? new Point(2 * p.X - control.X, 2 * p.Y - control.Y) : p;
                        double ex = number(), ey = number(); var end = new Point(ex + (relative ? p.X : 0), ey + (relative ? p.Y : 0)); ctx.QuadraticBezierTo(c + new Vector(0, 960), end + new Vector(0, 960), true, false); p = end; control = c; quadratic = true;
                    } else throw new FormatException("Unsupported SVG command: " + command);
                }
            }
            geometry.Freeze(); return geometry;
        }
        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr handle);
        public static System.Drawing.Icon Tray(bool muted)
        {
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen()) { dc.PushTransform(new ScaleTransform(32.0 / 960, 32.0 / 960)); dc.DrawGeometry(new SolidColorBrush(muted ? Color.FromRgb(200, 67, 76) : Color.FromRgb(36, 153, 99)), null, Parse(muted ? MicOff : Mic)); }
            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(32, 32, 96, 96, PixelFormats.Pbgra32); bitmap.Render(visual);
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder(); encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            using (var stream = new MemoryStream()) { encoder.Save(stream); stream.Position = 0; using (var image = new System.Drawing.Bitmap(stream)) { IntPtr h = image.GetHicon(); try { using (var original = System.Drawing.Icon.FromHandle(h)) return (System.Drawing.Icon)original.Clone(); } finally { DestroyIcon(h); } } }
        }
    }
    static class SelfTest
    {
        public static void Run()
        {
            var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            AudioRouter.TestBuffers();
            Sounds.VerifyWaveData();
            int physicalCount = AudioRouter.Devices(NAudio.CoreAudioApi.DataFlow.Capture, false).Count;
            int virtualCount = AudioRouter.Devices(NAudio.CoreAudioApi.DataFlow.Render, true).Count;
            if (!AutoStart.Command.StartsWith("\"") || !AutoStart.Command.EndsWith("\" --startup")) throw new Exception("Startup path quoting failed");
            bool autoStartReadable = AutoStart.Enabled;
            var startupWindow = new MainWindow(true, true);
            try {
                startupWindow.Show(); startupWindow.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(delegate {}));
                if (startupWindow.IsVisible) throw new Exception("Startup window did not hide to tray");
            } finally { startupWindow.FinishTest(); }
            int presses = 0;
            var plainKeyboard = new Settings { Key = 119, Modifiers = 0 };
            foreach (uint mods in new uint[] { 0, 2, 4, 6, 15 }) if (!plainKeyboard.MatchesKeyboard(119, mods)) throw new Exception("Keyboard modifier compatibility failed");
            var comboKeyboard = new Settings { Key = 119, Modifiers = 2 };
            if (!comboKeyboard.MatchesKeyboard(119, 2) || comboKeyboard.MatchesKeyboard(119, 0) || comboKeyboard.MatchesKeyboard(119, 6)) throw new Exception("Explicit keyboard combination changed");
            int keyPresses = 0;
            using (var keyboard = new KeyboardButtonHook(delegate(uint key) { if (plainKeyboard.MatchesKeyboard(key, 0)) { keyPresses++; return true; } return false; }, false)) {
                if (!keyboard.Process(119, true) || !keyboard.Process(119, true) || keyPresses != 1 || !keyboard.Process(119, false)) throw new Exception("Keyboard repeat or release failed");
                if (keyboard.Process(120, true) || keyboard.Process(120, false)) throw new Exception("Unbound keyboard input was consumed");
                if (!keyboard.Process(119, true) || keyPresses != 2 || !keyboard.Process(119, false)) throw new Exception("Keyboard second press failed");
            }
            using (var keyboard = new KeyboardButtonHook(delegate(uint key) { return false; })) if (!keyboard.Available) throw new Exception("Global keyboard hook installation failed");
            var plainMouse = new Settings { Key = 5, Modifiers = 0 };
            using (var mouse = new SideButtonHook(delegate(uint key, uint mods) { return plainMouse.MatchesMouse(key, mods); }, false)) {
                foreach (uint mods in new uint[] { 0, 2, 4, 6, 15 }) {
                    if (!mouse.Process(1, true, mods) || !mouse.Process(1, false, 0)) throw new Exception("Plain side button failed while modifiers held");
                }
                if (mouse.Process(2, true, 2) || mouse.Process(2, false, 0)) throw new Exception("Wrong side button matched");
            }
            var combination = new Settings { Key = 5, Modifiers = 2 };
            if (!combination.MatchesMouse(5, 2) || combination.MatchesMouse(5, 0) || combination.MatchesMouse(5, 4) || combination.MatchesMouse(5, 6)) throw new Exception("Explicit modifier binding changed");
            using (var mouse = new SideButtonHook(delegate(uint key, uint mods) { if (key == 5 && mods == 2) { presses++; return true; } return false; }, false)) {
                if (!mouse.Process(1, true, 2) || !mouse.Process(1, true, 2) || presses != 1 || !mouse.Process(1, false, 0)) throw new Exception("Side button repeat/release failed");
                if (mouse.Process(2, true, 2) || mouse.Process(2, false, 2) || mouse.Process(1, true, 0) || mouse.Process(1, false, 0)) throw new Exception("Unbound mouse input was consumed");
                if (!mouse.Process(1, true, 2) || presses != 2 || !mouse.Process(1, false, 2)) throw new Exception("Second side button press failed");
            }
            using (var mouse = new SideButtonHook(delegate(uint key, uint mods) { return key == 6 && mods == 0; })) { if (!mouse.Available || !mouse.Process(2, true, 0) || !mouse.Process(2, false, 0)) throw new Exception("Global mouse hook/XButton2 failed"); }
            if (new Settings { Key = 5 }.Label != "侧键 1" || new Settings { Key = 6, Modifiers = 2 }.Label != "Ctrl + 侧键 2") throw new Exception("Mouse binding label failed");
            foreach (string data in new[] { Icons.Mic, Icons.MicOff, Icons.Keyboard, Icons.Volume }) { if (Icons.Parse(data).Bounds.IsEmpty) throw new Exception("Empty icon geometry"); }
            using (var icon = Icons.Tray(false)) { if (icon.Width != 32) throw new Exception("Invalid tray icon"); }
            string endpoint = "PASS: default microphone access";
            try { using (var audio = new AudioEndpoint()) { bool current = audio.Muted; string name = audio.Name; if (string.IsNullOrEmpty(name)) throw new Exception("Missing endpoint name"); } }
            catch (COMException e) { if (e.ErrorCode != unchecked((int)0x80070490)) throw; endpoint = "SKIP: no default capture endpoint is connected"; }
            var window = new MainWindow(false, true) { ShowInTaskbar = false };
            try {
                window.Show(); window.UpdateLayout(); window.Opacity = 1;
                bool hotkey = window.TestHotkey();
                window.TestDeviceLabels();
                var root = (FrameworkElement)window.Content;
                window.Content = null;
                root.Margin = new Thickness(0);
                root.Measure(new Size(364, 553)); root.Arrange(new Rect(0, 0, 364, 553)); root.UpdateLayout();
                var layout = (Grid)root;
                foreach (UIElement child in layout.Children) {
                    var element = child as FrameworkElement;
                    if (element != null && element.DesiredSize.Height > layout.RowDefinitions[Grid.GetRow(child)].ActualHeight + 1) throw new Exception("A UI row overlaps adjacent controls");
                }
                root.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(delegate {}));
                var image = new System.Windows.Media.Imaging.RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth), (int)Math.Ceiling(root.ActualHeight), 96, 96, PixelFormats.Pbgra32); image.Render(root);
                var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder(); encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(image));
                using (var file = File.Create(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ui-preview.png"))) encoder.Save(file);
                byte[] pixels = new byte[image.PixelWidth * image.PixelHeight * 4]; image.CopyPixels(pixels, image.PixelWidth * 4, 0);
                bool visible = false; for (int i = 3; i < pixels.Length; i += 4) if (pixels[i] != 0) { visible = true; break; }
                File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "self-test-result.txt"), "PASS: virtual route silence, stale audio discard, resume and underrun silence.\r\nPASS: selected device and expanded dropdown display nonempty Chinese device names.\r\nDEVICES: physical microphones=" + physicalCount + ", virtual outputs=" + virtualCount + "\r\nSKIP: live recording/playback requires one installed virtual driver and a physical microphone.\r\nPASS: startup command quoting, read-only startup registry access, startup window hides to tray.\r\nPASS: mouse hook installation, both side buttons, modifiers, repeat prevention, paired release and unbound input passthrough.\r\nPASS: four official icon geometries, window initialization and layout.\r\n" + (hotkey ? "PASS: global hotkey registration and release" : "FAIL: test global hotkey unavailable") + "\r\n" + endpoint + "\r\n" + (visible ? "PASS: UI snapshot pixels" : "SKIP: this session returned a transparent WPF snapshot; visual appearance not verified") + "\r\nNo recording, mute state or startup registration changed.");
            } finally { window.FinishTest(); }
        }
    }
}
