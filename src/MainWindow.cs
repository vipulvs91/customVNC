using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace CustomVnc;

// The window: the connect form, the toolbar, and the glue between the tunnel, the protocol and the picture.
class MainWindow : Window
{
    static readonly bool OnMac = OperatingSystem.IsMacOS();

    readonly TextBox login = new() { PlaceholderText = "user@address" }, sshPort = new(), user = new(), password = new() { PasswordChar = '•' };
    readonly CheckBox compatible = new() { Content = "Compatibility mode (slower; try it if the picture breaks)" };
    readonly CheckBox fewer = new() { Content = "Fewer colours (faster on a slow connection)" };
    readonly TextBlock speed = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0), Opacity = 0.7 };
    readonly Button connect = new() { Content = "Connect", IsDefault = true };
    readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    readonly StackPanel form = new() { Width = 440, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
    readonly StackPanel bar = new() { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(4), IsVisible = false };
    readonly ToggleButton fit = new() { Content = "Fit to window", Focusable = false };
    readonly ToggleButton swap = new() { Content = "Ctrl works as Command", Focusable = false };
    readonly Button part = new() { Focusable = false };
    readonly ScrollViewer scroll = new() { BringIntoViewOnFocusChange = false, IsVisible = false, Background = Brushes.Black };
    readonly ScreenView view = new();
    readonly Settings settings = new();

    static readonly string[] Parts = { "Showing: both displays", "Showing: first display", "Showing: second display" };

    Session? session;            // the current connection, if any
    WindowsKeyHook? hook;
    WindowState stateBeforeFullScreen;

    class Session
    {
        public readonly SshTunnel Tunnel = new();
        public RfbClient? Client;
        public volatile bool Cancelled;
    }

    public MainWindow()
    {
        Title = "customVNC";
        Width = 1200; Height = 760;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        login.Text = settings["login", ""];
        sshPort.Text = settings["port", "22"];
        user.Text = settings["user", ""];
        compatible.IsChecked = settings.Is("compatible", false);
        fewer.IsChecked = settings.Is("fewer", false);
        fit.IsChecked = settings.Is("fit", true);
        swap.IsChecked = view.SwapCtrlAndWin = settings.Is("swap", true);

        BuildConnectForm();
        BuildToolbar();
        scroll.Content = view;
        var dock = new DockPanel();
        DockPanel.SetDock(bar, Dock.Top);
        dock.Children.Add(bar);
        dock.Children.Add(new Panel { Children = { form, scroll } });
        Content = dock;

        view.FullScreenKey = ToggleFullScreen;
        Deactivated += (_, _) => view.ReleaseAll();
        PropertyChanged += (_, e) => { if (e.Property == WindowStateProperty) ShowBar(); };
        ScalingChanged += (_, _) => ApplySize();
        Closing += (_, _) => Disconnect("");
        Opened += (_, _) => (login.Text?.Length > 0 ? password : login).Focus();
        // Command+Q goes to the remote computer while connected, and quits as usual otherwise.
        KeyDown += (_, e) => { if (OnMac && session == null && e.Key == Key.Q && e.KeyModifiers == KeyModifiers.Meta) Close(); };
    }

    void BuildConnectForm()
    {
        void Row(string label, Control box) { form.Children.Add(new TextBlock { Text = label }); form.Children.Add(box); }
        form.Children.Add(new TextBlock { Text = "Connect to a computer", FontSize = 20, Margin = new Thickness(0, 0, 0, 8) });
        Row("SSH login", login);
        Row("SSH port", sshPort);
        Row("Screen sharing user name", user);
        Row("Screen sharing password", password);
        form.Children.Add(new TextBlock
        {
            Text = "For a Mac, use its account name and password. Leave the user name empty to use a VNC password instead.",
            TextWrapping = TextWrapping.Wrap, Opacity = 0.7, FontSize = 12
        });
        form.Children.Add(fewer);
        form.Children.Add(compatible);
        form.Children.Add(connect);
        form.Children.Add(status);
        connect.Click += (_, _) => { if (session == null) Connect(); else Disconnect("Cancelled."); };
        // Most people use the same name for both, so copy it until it is changed by hand.
        string copied = user.Text ?? "";
        login.TextChanged += (_, _) =>
        {
            int at = (login.Text ?? "").IndexOf('@');
            if (at > 0 && (user.Text ?? "") == copied) user.Text = copied = login.Text![..at];
        };
    }

    void BuildToolbar()
    {
        void Add(Control c) => bar.Children.Add(c);
        void AddButton(string text, Action action)
        {
            var b = new Button { Content = text, Focusable = false };
            b.Click += (_, _) => action();
            Add(b);
        }
        fit.IsCheckedChanged += (_, _) => { ApplySize(); SaveSettings(); };
        swap.IsCheckedChanged += (_, _) => { view.ReleaseAll(); view.SwapCtrlAndWin = swap.IsChecked == true; SaveSettings(); };
        swap.IsVisible = !OnMac;     // a Mac keyboard already has both keys
        ToolTip.SetTip(swap, "On: Ctrl+C copies on a remote Mac, and the Windows key is Control. Off: the Windows key is Command.");
        part.Content = Parts[0];
        part.Click += (_, _) => { view.Part = (view.Part + 1) % 3; part.Content = Parts[view.Part]; ApplySize(); };
        Add(fit);
        Add(part);
        AddButton(OnMac ? "Full screen (Ctrl+Command+F)" : "Full screen (F11)", ToggleFullScreen);
        Add(swap);
        AddButton("Type clipboard", async () => await TypeClipboard());
        AddButton("Disconnect", () => Disconnect(""));
        Add(speed);
        ToolTip.SetTip(speed, "Pictures per second, data received, and the time this app needs for each picture. If the last number is small, any lag comes from the network or the remote computer.");
        DispatcherTimer.Run(ShowSpeed, TimeSpan.FromSeconds(1));
    }

    // ---- Connecting. The slow part runs on its own thread, so the window keeps responding.

    void Connect()
    {
        if (!int.TryParse(sshPort.Text, out int port) || port < 1 || port > 65535) { status.Text = "The SSH port must be a number, usually 22."; return; }
        Session s = session = new Session();
        string to = (login.Text ?? "").Trim(), name = (user.Text ?? "").Trim(), secret = password.Text ?? "";
        bool simple = compatible.IsChecked == true, less = fewer.IsChecked == true;
        SaveSettings();
        connect.Content = "Cancel";
        status.Text = OperatingSystem.IsWindows()
            ? "Connecting. If a console window asks for your SSH password, type it there and leave it open."
            : "Connecting.";
        new Thread(() =>
        {
            try
            {
                s.Tunnel.Start(to, port);
                var c = new RfbClient(s.Tunnel.WaitAndConnect(() => s.Cancelled));
                s.Client = c;
                if (s.Cancelled) { c.Dispose(); s.Tunnel.Dispose(); return; }
                OnUi(s, () => status.Text = "SSH is connected. Signing in to screen sharing.");
                c.Handshake(name, secret, simple, less);
                c.ScreenChanged = screen => OnUi(s, () => { view.SetScreen(screen); ApplySize(); });
                c.Updated = area => view.ScreenUpdated(area);
                c.CursorChanged = (p, w, h, x, y) => OnUi(s, () => view.SetPointer(p, w, h, x, y));
                c.ClipboardReceived = text => OnUi(s, async () =>
                {
                    try { if (text.Length > 0 && Clipboard != null) await Clipboard.SetTextAsync(text); } catch (Exception) { }
                });
                c.Closed = e => OnUi(s, () => Disconnect("Disconnected: " + e.Message));
                OnUi(s, () => ShowScreen(c));
                c.Run();
            }
            catch (Exception e)
            {
                if (s.Cancelled) s.Tunnel.Dispose();
                OnUi(s, () => Disconnect(e.Message));
            }
        }) { IsBackground = true }.Start();
    }

    // Runs an action on the window's thread, unless that connection is already over.
    void OnUi(Session s, Action action) => Dispatcher.UIThread.Post(() => { if (session == s) action(); });

    void ShowScreen(RfbClient client)
    {
        view.Client = client;
        Title = client.DesktopName + " - customVNC";
        password.Text = "";
        status.Text = "";
        form.IsVisible = false;
        scroll.IsVisible = true;
        ShowBar();
        Activate();       // the SSH password window may have been in front
        Dispatcher.UIThread.Post(() => view.Focus(), DispatcherPriority.Background);   // once it has been laid out
        if (OperatingSystem.IsWindows())
            hook = new WindowsKeyHook(down =>
            {
                if (!IsActive || !view.IsFocused) return false;
                view.WindowsKey(down);
                return true;
            });
    }

    void Disconnect(string message)
    {
        Session? s = session;
        session = null;
        if (s == null) return;
        view.ReleaseAll();
        view.Client = null;
        view.PaintTicks = 0;
        s.Cancelled = true;
        s.Client?.Dispose();
        s.Tunnel.Dispose();
        hook?.Dispose();
        hook = null;
        if (WindowState == WindowState.FullScreen) WindowState = stateBeforeFullScreen;
        scroll.IsVisible = false;
        view.SetScreen(null);
        form.IsVisible = true;
        ShowBar();
        Title = "customVNC";
        connect.Content = "Connect";
        status.Text = message;
        password.Focus();
    }

    // ---- Toolbar actions

    long frames, bytes, ticks;

    bool ShowSpeed()
    {
        if (view.Client is not { } c) { frames = bytes = ticks = 0; speed.Text = ""; return true; }
        long f = Interlocked.Read(ref c.Frames), b = Interlocked.Read(ref c.Bytes), t = Interlocked.Read(ref c.DecodeTicks) + view.PaintTicks;
        if (f > frames)
            speed.Text = $"{f - frames} fps, {(b - bytes) * 8 / 1e6:0.0} Mbit/s, app {(t - ticks) * 1000.0 / Stopwatch.Frequency / (f - frames):0.0} ms";
        else speed.Text = "No changes";
        (frames, bytes, ticks) = (f, b, t);
        return true;
    }

    void ShowBar() => bar.IsVisible = view.Client != null && WindowState != WindowState.FullScreen;

    void ApplySize()
    {
        bool fits = fit.IsChecked == true || !view.HasScreen;
        part.IsVisible = view.HasTwoDisplays;
        if (view.HasScreen) view.Client?.Show(new Area(view.Shown.X, view.Shown.Y, view.Shown.Width, view.Shown.Height));
        scroll.HorizontalScrollBarVisibility = scroll.VerticalScrollBarVisibility = fits ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        view.Width = fits ? double.NaN : view.Shown.Width / RenderScaling;
        view.Height = fits ? double.NaN : view.Shown.Height / RenderScaling;
        view.InvalidateVisual();
    }

    void ToggleFullScreen()
    {
        if (WindowState == WindowState.FullScreen) { WindowState = stateBeforeFullScreen; return; }
        stateBeforeFullScreen = WindowState;
        WindowState = WindowState.FullScreen;
    }

    async Task TypeClipboard()
    {
        string text = Clipboard == null ? "" : await Clipboard.TryGetTextAsync() ?? "";
        if (text.Length == 0) return;
        if ((text.Trim().Contains('\n') || text.Length > 2000) && !await Confirm(
            "This will type " + text.Length + " characters on the remote computer, pressing Return at each line break.")) return;
        view.Focus();
        if (view.Client != null) ScreenView.TypeText(view.Client, text);
    }

    async Task<bool> Confirm(string question)
    {
        var yes = new Button { Content = "Type it" };
        var no = new Button { Content = "Cancel", IsCancel = true };
        var box = new Window
        {
            Title = "customVNC", SizeToContent = SizeToContent.WidthAndHeight, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(20), Spacing = 12,
                Children =
                {
                    new TextBlock { Text = question, TextWrapping = TextWrapping.Wrap, MaxWidth = 400 },
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { no, yes } }
                }
            }
        };
        yes.Click += (_, _) => box.Close(true);
        no.Click += (_, _) => box.Close(false);
        return await box.ShowDialog<bool>(this);
    }

    void SaveSettings() => settings.Save(
        ("login", (login.Text ?? "").Trim()), ("port", sshPort.Text ?? ""), ("user", (user.Text ?? "").Trim()),
        ("compatible", compatible.IsChecked == true), ("fewer", fewer.IsChecked == true), ("fit", fit.IsChecked == true), ("swap", swap.IsChecked == true));
}
