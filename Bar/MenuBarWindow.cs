using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Shft.Core;
using Shft.Dock;
using Shft.Native;
using Shft.Ui;

namespace Shft.Bar;

/// <summary>The top bar of one monitor. Shared data and timers live in <see cref="MenuBars"/>.</summary>
public sealed class MenuBarWindow : Window
{
    /// <summary>One end of the bar. Each end has its own text colour, so a bar over a half-dark wallpaper stays readable.</summary>
    sealed class Zone
    {
        public readonly SolidColorBrush Text = new(Colors.White);
        public readonly StackPanel Items = new() { Orientation = Orientation.Horizontal };
        public readonly Border Host = new() { CornerRadius = new CornerRadius(10), Padding = new Thickness(4, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center, BorderThickness = new Thickness(0) };
        public readonly SolidColorBrush Scrim = new(Colors.Transparent);
        public bool? Dark;

        public Zone()
        {
            Host.Child = Items;
            Host.Background = Scrim;
        }

        public void Paint(bool darkText, bool scrim, bool animate)
        {
            var c = darkText ? Color.FromRgb(0x10, 0x10, 0x14) : Colors.White;
            var back = darkText ? Colors.White : Colors.Black;
            var hover = Color.FromArgb(0x28, c.R, c.G, c.B);
            var layer = scrim ? Color.FromArgb(0x48, back.R, back.G, back.B) : Colors.Transparent;
            if (animate)
            {
                Motion.Tint(Text, c);
                Motion.Tint(Scrim, layer);
            }
            else
            {
                Text.BeginAnimation(SolidColorBrush.ColorProperty, null);
                Scrim.BeginAnimation(SolidColorBrush.ColorProperty, null);
                Text.Color = c;
                Scrim.Color = layer;
            }
            // Replaced, never changed: WPF freezes a brush once a template trigger has used it.
            Items.Resources["MenuHoverBrush"] = Theme.Brush(hover);
            Dark = darkText;
        }
    }

    readonly MenuBars _hub;
    readonly MonitorInfo _monitor;
    readonly Grid _root = new();
    readonly Border _fill = new();
    readonly Zone _left = new(), _right = new();
    readonly BackdropWindow _backdrop = new();
    AppBar? _appBar;
    IntPtr _hwnd;
    RECT _rect;

    TextBlock _user = null!, _app = null!, _memory = null!, _clock = null!;
    GlyphView _bell = null!, _volume = null!, _net = null!, _bt = null!;
    Border _bellDot = null!;
    Button _userButton = null!, _appButton = null!, _memoryButton = null!, _btButton = null!;
    StackPanel _appMenus = null!;
    FrameworkElement _logo = null!;
    Button _controls = null!, _hmeButton = null!;

    public MonitorInfo Monitor => _monitor;
    public IntPtr Handle => _hwnd;

    public MenuBarWindow(MenuBars hub, MonitorInfo monitor)
    {
        _hub = hub;
        _monitor = monitor;
        Title = "shft. bar";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        Left = -32000;
        Top = -32000;
        Width = 10;
        Height = 10;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        FontSize = 13;
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.ClearType);

        _left.Host.HorizontalAlignment = HorizontalAlignment.Left;
        _left.Host.Margin = new Thickness(6, 0, 0, 0);
        _right.Host.HorizontalAlignment = HorizontalAlignment.Right;
        _right.Host.Margin = new Thickness(0, 0, 6, 0);
        BuildLeft();
        BuildRight();
        _root.Children.Add(_fill);
        _root.Children.Add(_left.Host);
        _root.Children.Add(_right.Host);
        Content = _root;
        MouseRightButtonUp += (_, e) =>
        {
            if (e.OriginalSource == _fill || e.OriginalSource == _root) OpenBarMenu();
        };
    }

    Button Item(Zone zone, object content, string name, Action click)
    {
        var b = FlyoutWindow.FlatButton(content, click, 7);
        b.Focusable = false;
        b.Foreground = zone.Text;
        b.Padding = new Thickness(7, 3, 7, 3);
        b.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(b, name);
        zone.Items.Children.Add(b);
        return b;
    }

    void BuildLeft()
    {
        _user = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        _logo = new Border();
        var who = new StackPanel { Orientation = Orientation.Horizontal };
        who.Children.Add(_logo);
        who.Children.Add(_user);
        _userButton = Item(_left, who, "Menu do usuário", OpenUserMenu);
        _userButton.MouseRightButtonUp += (_, e) => { e.Handled = true; LogoPicker.Choose(); };
        _userButton.ToolTip = "Botão direito: trocar a logo";

        _lights = WindowLights();
        _left.Items.Children.Add(_lights);
        _app = new TextBlock { FontWeight = FontWeights.SemiBold, MaxWidth = 260, TextTrimming = TextTrimming.CharacterEllipsis };
        _appButton = Item(_left, _app, "App em foco", OpenAppMenu);
        _appMenus = new StackPanel { Orientation = Orientation.Horizontal };
        _left.Items.Children.Add(_appMenus);
    }

    /// <summary>Left to right: what is running, then connections, then panels, then the time, as on macOS.</summary>
    void BuildRight()
    {
        _memory = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontSize = 12.5, FontWeight = FontWeights.SemiBold };
        var ram = new StackPanel { Orientation = Orientation.Horizontal };
        var chip = Glyph.Text(Glyph.Memory, 13);
        chip.Margin = new Thickness(0, 0, 5, 0);
        ram.Children.Add(chip);
        ram.Children.Add(_memory);
        _memoryButton = Item(_right, ram, "Memória", () => _ = _hub.PurgeMemory());
        _memoryButton.ToolTip = "Clique para liberar a RAM ociosa";

        Button? trayButton = null;
        trayButton = PanelItem(Glyph.Text(Glyph.Down, 11), "Apps em segundo plano", () => Panel("tray", () => new TrayPanel(), trayButton!));

        _net = Glyph.Text(Glyph.Ethernet, 14);
        var network = PanelItem(_net, "Rede", () => Panel("network", () => new ControlCenterWindow("network"), _controls));
        _bt = Glyph.Text(Glyph.Bluetooth, 14);
        _btButton = PanelItem(_bt, "Bluetooth", () => Panel("bluetooth", () => new ControlCenterWindow("bluetooth"), _controls));
        _volume = Glyph.Text(Glyph.Volume, 14);
        var volume = PanelItem(_volume, "Volume", () => Panel("output", () => new ControlCenterWindow("output"), _controls));
        volume.MouseWheel += (_, e) =>
        {
            var audio = AudioService.Instance;
            audio.SetLevel(AudioFlow.Output, audio.Level(AudioFlow.Output) + Math.Sign(e.Delta) * 0.04);
        };
        volume.ToolTip = "A roda do mouse muda o volume";

        _bell = Glyph.Text(Glyph.Bell, 14);
        _bellDot = new Border { Width = 7, Height = 7, CornerRadius = new CornerRadius(4), Background = new SolidColorBrush(Color.FromRgb(0xFF, 0x45, 0x3A)), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, -1, -2, 0), Visibility = Visibility.Collapsed };
        var bell = new Grid();
        bell.Children.Add(_bell);
        bell.Children.Add(_bellDot);
        Button? bellButton = null;
        bellButton = PanelItem(bell, "Notificações", () => Panel("bell", () => new NotificationsPanel(), bellButton!));
        _controls = PanelItem(Glyph.Text(Glyph.Controls, 15), "Central de Controle", ToggleControlCenter);
        _hmeButton = PanelItem(Glyph.Text(Glyph.Home, 15), "hme.", ToggleHme);
        _clock = new TextBlock { FontWeight = FontWeights.SemiBold, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
        Button? clock = null;
        clock = PanelItem(_clock, "Calendário", () => Panel("clock", () => new CalendarPanel(), clock!));

        _slots = new Dictionary<string, FrameworkElement>
        {
            ["memory"] = _memoryButton, ["tray"] = trayButton, ["network"] = network, ["bluetooth"] = _btButton,
            ["volume"] = volume, ["bell"] = bellButton, ["hme"] = _hmeButton, ["controls"] = _controls, ["clock"] = clock,
        };
        _drag = new BarDrag(_right.Items);
        foreach (var slot in _slots.Values) _drag.Attach(slot, slot);
        _drag.Started += () =>
        {
            _keyAtPress = null;
            _open?.SafeClose();
            _open = null;
        };
        _drag.Moved += SaveOrder;
        _drag.Ended += () =>
        {
            if (!_trayChanged) return;
            _trayChanged = false;
            OnTray();
            OnBatteries();
        };
    }

    void SaveOrder()
    {
        var s = SettingsStore.Current;
        var shown = _right.Items.Children.OfType<FrameworkElement>().Select(c => _slots.First(x => x.Value == c).Key).ToList();
        // A pinned app that is closed right now keeps its place in the list for when it comes back.
        s.TopBarOrder = shown.Concat(s.TopBarOrder.Where(k => IsExtra(k) && !shown.Contains(k))).ToList();
        SettingsStore.Save();
    }

    /// <summary>Items that come and go (pinned tray icons, devices): absent ones keep their saved place.</summary>
    static bool IsExtra(string key) => key.StartsWith("pin:", StringComparison.Ordinal) || key.StartsWith("battery:", StringComparison.Ordinal);

    /// <summary>One item per wireless device: its kind, the level, a bolt while charging; red when low, dimmed while asleep.</summary>
    public void OnBatteries()
    {
        if (_drag.IsDragging)
        {
            _trayChanged = true;
            return;
        }
        foreach (var key in _slots.Keys.Where(k => k.StartsWith("battery:", StringComparison.Ordinal)).ToList()) _slots.Remove(key);
        if (SettingsStore.Current.TopBarShowBatteries)
        {
            foreach (var d in DeviceBatteries.Instance.Items)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal };
                row.Children.Add(Glyph.Text(d.Kind switch { DeviceKind.Headset => Glyph.Headset, DeviceKind.Keyboard => Glyph.Keyboard, _ => Glyph.Mouse }, 14));
                bool low = d.Percent <= 15 && !d.Charging;
                var level = new TextBlock { Text = $"{d.Percent}%", FontSize = 12.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0) };
                if (low) level.Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0x45, 0x3A));
                row.Children.Add(level);
                if (d.Charging)
                {
                    var bolt = Glyph.Text(Glyph.Charging, 10);
                    bolt.Margin = new Thickness(2, 0, 0, 0);
                    row.Children.Add(bolt);
                }
                if (d.Asleep) row.Opacity = 0.5;
                var b = FlyoutWindow.FlatButton(row, DeviceBatteries.Instance.RefreshSoon, 7);
                b.Focusable = false;
                b.Foreground = _right.Text;
                b.Padding = new Thickness(7, 3, 7, 3);
                b.VerticalAlignment = VerticalAlignment.Center;
                b.ToolTip = $"{d.Name}: {d.Percent}%{(d.Charging ? ", carregando" : "")}{(d.Asleep ? " (último valor, aparelho dormindo)" : "")}";
                AutomationProperties.SetName(b, $"Bateria de {d.Name}");
                _drag.Attach(b, b);
                _slots["battery:" + d.Key] = b;
            }
        }
        ApplyOrder();
    }

    void ApplyOrder()
    {
        if (_drag.IsDragging) return; // the item in the pointer's hand must stay where the drag put it
        var pins = _slots.Keys.Where(IsExtra);
        var order = BarOrder.Arrange(BarOrder.WithPins(BarOrder.Default, pins), SettingsStore.Current.TopBarOrder).Select(k => _slots[k]).ToList();
        if (_right.Items.Children.OfType<FrameworkElement>().SequenceEqual(order)) return;
        _right.Items.Children.Clear();
        foreach (var item in order) _right.Items.Children.Add(item);
    }

    /// <summary>
    /// A bar item that toggles a panel. It remembers what was open at the press: by the release, losing focus may
    /// have closed the panel already, and the click would read as a request to open it again.
    /// </summary>
    Button PanelItem(object content, string name, Action click)
    {
        var b = Item(_right, content, name, click);
        b.PreviewMouseLeftButtonDown += (_, _) => _keyAtPress = _open != null ? _openKey : null;
        b.PreviewMouseLeftButtonUp += (_, _) => Dispatcher.BeginInvoke(() => _keyAtPress = null); // after the click
        return b;
    }

    FlyoutWindow? _open;
    string? _openKey, _keyAtPress;
    BarDrag _drag = null!;
    bool _trayChanged;
    Dictionary<string, FrameworkElement> _slots = null!;

    /// <summary>Opens a panel under the bar; the same button again closes it.</summary>
    void Panel(string key, Func<FlyoutWindow> create, FrameworkElement anchor)
    {
        var wasOpen = _keyAtPress ?? (_open != null ? _openKey : null);
        _keyAtPress = null;
        _open?.SafeClose();
        _open = null;
        if (wasOpen == key) return;
        _open = create();
        _openKey = key;
        var panel = _open;
        panel.Closed += (_, _) => { if (_open == panel) _open = null; };
        panel.ShowNear(anchor, DockEdge.Top);
    }

    public void ToggleControlCenter() => Panel("controls", () => new ControlCenterWindow(), _controls);

    /// <summary>hme.'s house: its panel, or the panel of the hme.exe that already owns the engine.</summary>
    bool _hmeOpening;

    public async void ToggleHme()
    {
        if (_hmeOpening) return; // the engine is still starting from the previous click
        var wasOpen = _keyAtPress ?? (_open != null ? _openKey : null);
        if (wasOpen == "hme")
        {
            _keyAtPress = null;
            _open?.SafeClose();
            _open = null;
            return;
        }
        _hmeOpening = true;
        Shft.Hme.EngineHost? host;
        try { host = await _hub.HmeHost(); }
        finally { _hmeOpening = false; }
        if (host != null) Panel("hme", () => new Shft.Hme.HmePanel(host), _hmeButton);
    }

    void OpenUserMenu()
    {
        var menu = Menu(_userButton);
        menu.Items.Add(DockController.Item("Configurações do shft.", () => App.ShowSettings()));
        menu.Items.Add(DockController.Item("Configurações do Windows", () => DockController.Open("ms-settings:")));
        menu.Items.Add(DockController.Item("Gerenciador de Tarefas", () => DockController.Open("taskmgr.exe")));
        menu.Items.Add(new Separator());
        menu.Items.Add(DockController.Item("Bloquear", SystemActions.Lock));
        menu.Items.Add(DockController.Item("Suspender", SystemActions.Sleep));
        menu.Items.Add(DockController.Item("Sair da conta…", () => Confirm("Sair da conta agora?", SystemActions.SignOut)));
        menu.Items.Add(DockController.Item("Reiniciar", SystemActions.Restart));
        menu.Items.Add(DockController.Item("Desligar", SystemActions.PowerOff));
        menu.IsOpen = true;
    }

    public static void Confirm(string question, Action action)
    {
        // No owner: a panel that loses focus closes itself, and an owned dialog would vanish with it.
        if (MessageBox.Show(question, "shft.", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel, MessageBoxOptions.DefaultDesktopOnly) == MessageBoxResult.OK) action();
    }

    void OpenAppMenu()
    {
        var fg = _hub.Foreground;
        if (fg == IntPtr.Zero) return;
        var menu = Menu(_appButton);
        menu.Items.Add(DockController.Item("Minimizar", () => Win32.ShowWindowAsync(fg, Win32.SW_MINIMIZE)));
        menu.Items.Add(DockController.Item("Fechar janela", () => Win32.RequestClose(fg)));
        menu.IsOpen = true;
    }

    /// <summary>The focused app's own menus, for the apps that still have a classic menu bar.</summary>
    void FillAppMenus(IntPtr window)
    {
        _appMenus.Children.Clear();
        foreach (var entry in AppMenu.TopLevel(window).Where(e => e.Text.Length > 0).Take(9))
        {
            var e = entry;
            Button? b = null;
            b = FlyoutWindow.FlatButton(new TextBlock { Text = e.Text }, () =>
            {
                var menu = Menu(b!);
                AddEntries(menu.Items, AppMenu.Items(e.SubMenu), window);
                if (menu.Items.Count > 0) menu.IsOpen = true;
            }, 7);
            b.Focusable = false;
            b.Foreground = _left.Text;
            b.Padding = new Thickness(7, 3, 7, 3);
            b.VerticalAlignment = VerticalAlignment.Center;
            _appMenus.Children.Add(b);
        }
    }

    static void AddEntries(ItemCollection target, IReadOnlyList<AppMenu.Entry> entries, IntPtr window)
    {
        foreach (var e in entries)
        {
            if (e.Separator)
            {
                target.Add(new Separator());
                continue;
            }
            if (e.SubMenu != IntPtr.Zero)
            {
                var parent = new MenuItem { Header = e.Text, IsEnabled = e.Enabled };
                AddEntries(parent.Items, AppMenu.Items(e.SubMenu), window);
                target.Add(parent);
                continue;
            }
            var id = e.Id;
            var item = DockController.Item(e.Text, () => AppMenu.Invoke(window, id));
            item.IsEnabled = e.Enabled;
            target.Add(item);
        }
    }

    ContextMenu Menu(UIElement target) => new() { PlacementTarget = target, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };

    void OpenBarMenu()
    {
        var menu = new ContextMenu { Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint };
        menu.Items.Add(DockController.Item("Configurações da barra…", () => App.ShowSettings("bar")));
        menu.Items.Add(new Separator());
        menu.Items.Add(DockController.Item("Encerrar shft.", () => Application.Current.Shutdown()));
        menu.IsOpen = true;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
        var source = HwndSource.FromHwnd(_hwnd);
        source.AddHook(WndProc);
        Win32.AddExStyle(_hwnd, Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE);
        _appBar = new AppBar(source);
        _appBar.FullScreenChanged += _ => _hub.CheckFullScreen();
        _appBar.NeedsLayout += () => Dispatcher.BeginInvoke(Place, DispatcherPriority.Background);
        _backdrop.Show();
        Win32.SetWindowLongPtr(_hwnd, Win32.GWLP_HWNDPARENT, _backdrop.Handle);
    }

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_MOUSEACTIVATE = 0x0021, MA_NOACTIVATE = 3;
        if (msg == WM_MOUSEACTIVATE)
        {
            handled = true;
            return new IntPtr(MA_NOACTIVATE);
        }
        return IntPtr.Zero;
    }

    /// <summary>Applies size, position, background and content settings.</summary>
    public void Apply()
    {
        if (_hwnd == IntPtr.Zero) return;
        var s = SettingsStore.Current;
        var theme = Theme.Resolve(s);
        byte alpha = (byte)Math.Round(Math.Clamp(s.TopBarOpacity, 0, 1) * 255);
        var fill = s.TopBarStyle switch
        {
            TopBarStyle.Solid => Color.FromRgb(theme.MenuBack.R, theme.MenuBack.G, theme.MenuBack.B),
            TopBarStyle.Translucent => Color.FromArgb(Math.Max((byte)1, alpha), theme.BarFill.R, theme.BarFill.G, theme.BarFill.B),
            _ => Color.FromArgb(1, 0, 0, 0), // not zero: fully clear pixels of a layered window let clicks through
        };
        _fill.Background = Theme.Brush(fill);
        if (s.TopBarStyle != TopBarStyle.Adaptive)
        {
            _left.Paint(!theme.IsDark, false, false);
            _right.Paint(!theme.IsDark, false, false);
        }
        _left.Dark = _right.Dark = s.TopBarStyle == TopBarStyle.Adaptive ? _left.Dark : null;

        _user.Text = s.TopBarUserName.Length > 0 ? s.TopBarUserName : SystemActions.DisplayName();
        _user.Visibility = s.TopBarShowUser ? Visibility.Visible : Visibility.Collapsed;
        _appButton.Visibility = s.TopBarShowApp ? Visibility.Visible : Visibility.Collapsed;
        _appMenus.Visibility = _appButton.Visibility;
        ShowLights();
        _memoryButton.Visibility = s.TopBarShowMemory ? Visibility.Visible : Visibility.Collapsed;
        _hmeButton.Visibility = s.TopBarShowHme ? Visibility.Visible : Visibility.Collapsed;
        foreach (var t in new[] { _user, _app, _memory, _clock }) t.Foreground = t == _user || t == _app ? _left.Text : _right.Text;
        SetLogo(s);
        Place();
        OnData();
        OnClock();
        OnTray();
        OnBatteries();
        OnMemory();
    }

    void SetLogo(AppSettings s)
    {
        var parent = (StackPanel)_logo.Parent;
        int index = parent.Children.IndexOf(_logo);
        parent.Children.Remove(_logo);
        _logo = BuildLogo(s);
        parent.Children.Insert(index, _logo);
    }

    FrameworkElement BuildLogo(AppSettings s)
    {
        const double size = 17;
        if (File.Exists(s.TopBarLogo))
        {
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.UriSource = new Uri(s.TopBarLogo);
                bmp.DecodePixelWidth = 64;
                bmp.EndInit();
                bmp.Freeze();
                if (!s.TopBarLogoTint) return new Image { Source = bmp, Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center };
                return new Border { Width = size, Height = size, Background = _left.Text, OpacityMask = new ImageBrush(bmp) { Stretch = Stretch.Uniform }, VerticalAlignment = VerticalAlignment.Center };
            }
            catch (Exception ex) when (ex is IOException or NotSupportedException or UriFormatException)
            {
                Log.Write("logo not read: " + ex.Message);
            }
        }
        return new TextBlock { Text = "s.", FontSize = 15, FontWeight = FontWeights.Bold, Foreground = _left.Text, VerticalAlignment = VerticalAlignment.Center };
    }

    void Place()
    {
        if (_appBar == null) return;
        var s = SettingsStore.Current;
        int height = (int)Math.Ceiling(Math.Clamp(s.TopBarHeight, 24, 48) * _monitor.Scale);
        var top = _monitor.Bounds.Top;
        if (s.TopBarReserve) top = _appBar.Reserve(DockEdge.Top, _monitor.Bounds, height).Top;
        else _appBar.Release();
        _rect = new RECT(_monitor.Bounds.Left, top, _monitor.Bounds.Right, top + height);
        // never makes a bar that is hidden for a full-screen app appear (an app bar change or a resolution switch)
        Win32.SetWindowPos(_hwnd, Win32.HWND_TOPMOST, _rect.Left, _rect.Top, _rect.Width, _rect.Height, Win32.SWP_NOACTIVATE | (IsVisible ? Win32.SWP_SHOWWINDOW : 0));
        _backdrop.SetStyle(acrylic: false, Theme.Resolve(s).IsDark);
        if (s.TopBarStyle == TopBarStyle.Translucent && s.TopBarBlur && IsVisible) _backdrop.Place(_rect, 0);
        else _backdrop.Conceal();
    }

    /// <summary>
    /// Explorer can drop a reservation (an Explorer restart, a display waking). If windows may run under the
    /// bar again, register it anew.
    /// </summary>
    public void EnsureReserved()
    {
        if (_appBar == null || !SettingsStore.Current.TopBarReserve || !IsVisible || Monitors.FullScreenOver(_monitor.Bounds)) return;
        var info = new MONITORINFOEX { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<MONITORINFOEX>() };
        if (!Win32.GetMonitorInfo(_monitor.Handle, ref info) || info.rcWork.Top >= _rect.Bottom) return;
        Log.Write($"top bar: work area starts at {info.rcWork.Top}, reserving again");
        _appBar.Release();
        Place();
    }

    public void SetHiddenForFullScreen(bool hidden)
    {
        if (hidden)
        {
            Hide();
            _backdrop.Conceal();
            _appBar?.Release(); // the strip goes before the game sizes itself, not in the middle of its mode switch
        }
        else
        {
            Show();
            Place();
        }
    }

    // ---------------------------------------------------------------- live data, pushed in by MenuBars

    public void OnClock() =>
        _clock.Text = FormatClock(DateTime.Now, SettingsStore.Current.TopBarClockFormat, CultureInfo.CurrentCulture);

    internal static string FormatClock(DateTime now, string format, CultureInfo culture)
    {
        var c = (CultureInfo)culture.Clone();
        if (c.DateTimeFormat.AMDesignator.Length == 0) c.DateTimeFormat.AMDesignator = "AM";
        if (c.DateTimeFormat.PMDesignator.Length == 0) c.DateTimeFormat.PMDesignator = "PM";
        return CapitalizeDay(now.ToString(format, c));
    }

    internal static string CapitalizeDay(string text) =>
        text.Length == 0 ? text : char.ToUpper(text[0], CultureInfo.CurrentCulture) + text[1..].Replace(".", "");

    public void OnMemory()
    {
        var m = SystemMeters.Memory();
        const double gb = 1024 * 1024 * 1024;
        _memory.Text = $"{m.Used / gb:0}GB / {Math.Round(m.Total / gb):0}GB";
    }

    public void OnFocus(string app, IntPtr window)
    {
        _app.Text = app;
        _focusWindow = window;
        ShowLights();
        FillAppMenus(window);
    }

    // ---------------------------------------------------------------- window dots (close, minimize, maximize)

    StackPanel _lights = null!;
    IntPtr _focusWindow;
    readonly Border[] _dots = new Border[3];

    internal enum WindowAction { Close, Minimize, Maximize }

    const uint WM_SYSCOMMAND = 0x0112;
    const int SC_CLOSE = 0xF060, SC_MINIMIZE = 0xF020, SC_MAXIMIZE = 0xF030, SC_RESTORE = 0xF120;

    /// <summary>The system command a title-bar button would send: the app still gets to ask "save before closing?".</summary>
    internal static int SysCommand(WindowAction action, bool zoomed) => action switch
    {
        WindowAction.Close => SC_CLOSE,
        WindowAction.Minimize => SC_MINIMIZE,
        _ => zoomed ? SC_RESTORE : SC_MAXIMIZE,
    };

    /// <summary>Whether the window offers the action at all (no minimize or maximize box: that dot is faded).</summary>
    internal static bool Offers(WindowAction action, long style) => action switch
    {
        WindowAction.Minimize => (style & 0x00020000) != 0, // WS_MINIMIZEBOX
        WindowAction.Maximize => (style & 0x00010000) != 0, // WS_MAXIMIZEBOX
        _ => true,
    };

    StackPanel WindowLights()
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 2, 0) };
        var colors = new[] { Color.FromRgb(0xFF, 0x5F, 0x57), Color.FromRgb(0xFE, 0xBC, 0x2E), Color.FromRgb(0x28, 0xC8, 0x40) };
        var marks = new[] { "\u00D7", "\u2212", "+" };
        var names = new[] { "Fechar a janela", "Minimizar a janela", "Maximizar ou restaurar a janela" };
        var glyphs = new List<TextBlock>();
        for (int i = 0; i < 3; i++)
        {
            var action = (WindowAction)i;
            var mark = new TextBlock
            {
                Text = marks[i], FontSize = 10, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromArgb(0x99, 0, 0, 0)),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, -2, 0, 0), Visibility = Visibility.Hidden,
            };
            glyphs.Add(mark);
            var dot = new Border
            {
                Width = 12, Height = 12, CornerRadius = new CornerRadius(6), Margin = new Thickness(i == 0 ? 0 : 7, 0, 0, 0),
                Background = new SolidColorBrush(colors[i]), Child = mark, Cursor = System.Windows.Input.Cursors.Hand,
            };
            AutomationProperties.SetName(dot, names[i]);
            dot.MouseLeftButtonUp += (_, e) => { e.Handled = true; Act(action); };
            _dots[i] = dot;
            panel.Children.Add(dot);
        }
        // the marks appear over the whole group, as on a Mac
        panel.MouseEnter += (_, _) => glyphs.ForEach(g => g.Visibility = Visibility.Visible);
        panel.MouseLeave += (_, _) => glyphs.ForEach(g => g.Visibility = Visibility.Hidden);
        return panel;
    }

    void ShowLights()
    {
        bool on = SettingsStore.Current.TopBarWindowButtons && _focusWindow != IntPtr.Zero && Win32.IsWindow(_focusWindow);
        _lights.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (!on) return;
        long style = Win32.GetStyle(_focusWindow);
        for (int i = 0; i < 3; i++) _dots[i].Opacity = Offers((WindowAction)i, style) ? 1 : 0.35;
    }

    void Act(WindowAction action)
    {
        var w = _focusWindow;
        if (w == IntPtr.Zero || !Win32.IsWindow(w) || !Offers(action, Win32.GetStyle(w))) return;
        Win32.PostMessage(w, WM_SYSCOMMAND, new IntPtr(SysCommand(action, Win32.IsZoomed(w))), IntPtr.Zero);
    }

    public void OnData()
    {
        var c = ConnectivityService.Instance;
        _btButton.Visibility = c.BluetoothAvailable ? Visibility.Visible : Visibility.Collapsed;
        _bt.Opacity = c.BluetoothOn ? 1 : 0.45;
        _net.Text = c.Connection switch { "Wi-Fi" => Glyph.Wifi, "Ethernet" => Glyph.Ethernet, _ => Glyph.Offline };
        var audio = AudioService.Instance;
        _volume.Text = audio.Muted(AudioFlow.Output) ? Glyph.Mute : Glyph.Volume;
        _bellDot.Visibility = NotificationService.Instance.Items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    readonly List<(TrayEntry Entry, Image Image, Button Button)> _pinned = new();

    public void OnTray()
    {
        if (_drag.IsDragging)
        {
            _trayChanged = true; // a tray icon can change at any moment; never rebuild under the pointer
            return;
        }
        var pins = SettingsStore.Current.PinnedTray;
        var pinned = TrayHost.Instance.Items.Where(i => pins.Contains(i.PinKey)).OrderBy(i => pins.IndexOf(i.PinKey)).ToList();
        if (pinned.Count == _pinned.Count && pinned.Zip(_pinned).All(p => ReferenceEquals(p.First, p.Second.Entry)))
        {
            // Same icons as before (an app just updated its picture or tooltip): swap them in place, no rebuild.
            foreach (var (entry, image, button) in _pinned)
            {
                if (image.Source != entry.Icon) image.Source = entry.Icon;
                var tip = entry.Tip.Length > 0 ? entry.Tip : entry.Name;
                if (!Equals(button.ToolTip, tip)) button.ToolTip = tip;
            }
            return;
        }
        _pinned.Clear();
        foreach (var key in _slots.Keys.Where(k => k.StartsWith("pin:", StringComparison.Ordinal)).ToList()) _slots.Remove(key);
        var seen = new Dictionary<string, int>();
        foreach (var e in pinned)
        {
            var entry = e;
            var image = new Image { Source = e.Icon, Width = 16, Height = 16 };
            var b = FlyoutWindow.FlatButton(image, () => TrayHost.Instance.Click(entry, right: false), 6);
            b.Focusable = false;
            b.Padding = new Thickness(6, 3, 6, 3);
            b.VerticalAlignment = VerticalAlignment.Center;
            b.ToolTip = e.Tip.Length > 0 ? e.Tip : e.Name;
            AutomationProperties.SetName(b, e.Name);
            b.MouseRightButtonUp += (_, ev) => { ev.Handled = true; TrayHost.Instance.Click(entry, right: true); };
            _drag.Attach(b, b);
            _pinned.Add((e, image, b));
            // One app can pin several icons; the number keeps each one's place.
            seen[e.PinKey] = seen.GetValueOrDefault(e.PinKey) + 1;
            _slots[$"pin:{e.PinKey}#{seen[e.PinKey]}"] = b;
        }
        ApplyOrder();
    }

    // ---------------------------------------------------------------- adaptive colour

    /// <summary>Reads what is behind the bar and picks each end's colours. The read leaves this window on screen.</summary>
    public async Task SampleAsync()
    {
        var s = SettingsStore.Current;
        if (s.TopBarStyle != TopBarStyle.Adaptive || !IsVisible || _rect.Width <= 0) return;
        int w = Math.Min(320, _rect.Width / 6);
        var px = await ScreenSampler.CaptureBehind(new[] { _hwnd }, _rect, w, 2);
        if (px == null)
        {
            // Nothing readable (secure desktop, protected content): the scrim keeps text legible.
            bool dark = !Theme.Resolve(s).IsDark;
            _left.Paint(dark, true, true);
            _right.Paint(dark, true, true);
            return;
        }
        double perPixel = w / Math.Max(1, ActualWidth);
        int leftEnd = Math.Clamp((int)((_left.Host.ActualWidth + 12) * perPixel), 1, w);
        int rightStart = Math.Clamp(w - (int)((_right.Host.ActualWidth + 12) * perPixel), 0, w - 1);
        var l = AdaptiveContrast.Decide(AdaptiveContrast.Luminances(px, 0, leftEnd), _left.Dark);
        var r = AdaptiveContrast.Decide(AdaptiveContrast.Luminances(px, rightStart, w - rightStart), _right.Dark);
        _left.Paint(l.DarkText, l.Scrim && s.TopBarScrim, true);
        _right.Paint(r.DarkText, r.Scrim && s.TopBarScrim, true);
    }

    protected override void OnClosed(EventArgs e)
    {
        _appBar?.Dispose();
        try { _backdrop.Close(); } catch (InvalidOperationException) { }
        base.OnClosed(e);
    }
}
