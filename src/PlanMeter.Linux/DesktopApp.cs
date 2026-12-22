using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using PlanMeter.Core.Adapters;
using PlanMeter.Core.Auth;
using PlanMeter.Core.Models;
using PlanMeter.Core.Presentation;
using System.Diagnostics;
using PlanMeter.Core.Updates;

namespace PlanMeter.Linux;

internal sealed class DesktopApp : Application
{
    public override void Initialize() => Styles.Add(new FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var runtime = new DesktopRuntime(Program.Mock);
            RequestedThemeVariant = runtime.Settings.Theme == "light" ? ThemeVariant.Light : ThemeVariant.Dark;
            var widget = new WidgetWindow(runtime);
            desktop.MainWindow = widget;
            widget.Opened += async (_, _) =>
            {
                try
                {
                    await Task.Run(runtime.StartAsync);
                    if (Program.Smoke) await SmokeAsync(desktop, widget, runtime);
                }
                catch { if (Program.Smoke) desktop.Shutdown(2); else widget.ShowStatus("Startup failed."); }
            };
            desktop.Exit += (_, _) =>
            {
                try { runtime.StopAsync().GetAwaiter().GetResult(); }
                finally { runtime.Dispose(); }
            };
        }
        base.OnFrameworkInitializationCompleted();
    }

    private static async Task SmokeAsync(IClassicDesktopStyleApplicationLifetime desktop, WidgetWindow window, DesktopRuntime runtime)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (runtime.Registry.Enabled.Any(a => runtime.Readings.Current(a.Id) is null) && DateTime.UtcNow < until)
            await Task.Delay(50);
        window.Rebuild();
        if ((await window.CheckUpdateAsync(CancellationToken.None))?.Version != new Version(99,0,0))
            throw new InvalidOperationException("Mock update discovery not functional.");
        if (window.RowCount != 5 || runtime.Registry.Enabled.Any(a => runtime.Readings.Current(a.Id)?.HasFigure != true))
            throw new InvalidOperationException("Widget did not show all five mock readings.");
        if (Program.PreviewDirectory is string previewDir) Capture(window,Path.Combine(previewDir,"widget.png"));
        using var settings = window.OpenSettingsForSmoke();
        await Task.Delay(200);
        if (!settings.Window.IsVisible || settings.Window.ProviderCount != 5)
            throw new InvalidOperationException("Settings window not rendered.");
        settings.Window.ExerciseStartupForSmoke();
        if (Program.PreviewDirectory is string settingsDir) Capture(settings.Window,Path.Combine(settingsDir,"settings.png"));
        runtime.SetProvider("grok", false);
        window.Rebuild();
        if (window.RowCount != 4) throw new InvalidOperationException("Disable did not remove row.");
        runtime.SetProvider("grok", true);
        window.Rebuild();
        if (window.RowCount != 5) throw new InvalidOperationException("Enable did not restore row.");
        if (!await runtime.RefreshAsync()) throw new InvalidOperationException("Refresh blocked unexpectedly.");
        Console.WriteLine("PLANMETER_SMOKE_OK widget=5 settings=5 disable_enable=ok refresh=ok update_discovery=ok startup_toggle=ok mock_only=true");
        settings.Window.Close();
        desktop.Shutdown(0);
    }

    private static void Capture(Window window, string path)
    {
        Dispatcher.UIThread.RunJobs();
        using var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("Headless rendered frame unavailable.");
        frame.Save(path);
    }
}

internal sealed class WidgetWindow : Window
{
    private readonly DesktopRuntime _runtime;
    private readonly StackPanel _rows = new() { Spacing = 2 };
    private readonly TextBlock _status = new() { FontSize = 10, Opacity = .72 };
    private SettingsWindow? _settings;
    private readonly DesktopUpdates _updates = new();
    private readonly CancellationTokenSource _updateClose = new();
    private ReleaseUpdate? _available;
    private readonly Button _updateButton = new() { Content="Update", IsVisible=false, Padding=new Thickness(6,2) };
    internal int RowCount => _rows.Children.Count;

    internal WidgetWindow(DesktopRuntime runtime)
    {
        _runtime = runtime;
        Title = runtime.Mock ? "PlanMeter — MOCK" : "PlanMeter";
        Width = 330; MinWidth = 330;
        SizeToContent = SizeToContent.Height; CanResize = false; Topmost = true;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        SystemDecorations = SystemDecorations.BorderOnly;
        var root = new StackPanel { Spacing = 7, Margin = new Thickness(10) };
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto") };
        var title = new TextBlock { Text = Title, FontWeight = FontWeight.SemiBold, FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
        title.PointerPressed += (_, e) => { if (e.GetCurrentPoint(title).Properties.IsLeftButtonPressed) BeginMoveDrag(e); };
        header.Children.Add(title);
        var refresh = new Button { Content = "↻", Padding = new Thickness(8,2), HorizontalAlignment = HorizontalAlignment.Right };
        ToolTip.SetTip(refresh, "Refresh now (once per minute)");
        refresh.Click += async (_, _) =>
        {
            refresh.IsEnabled = false;
            try { ShowStatus(await _runtime.RefreshAsync() ? "Refreshed" : "Refresh cooldown (60s)"); }
            catch { ShowStatus("Refresh unavailable"); }
            finally { refresh.IsEnabled = true; }
        };
        var settings = new Button { Content = "⚙", Padding = new Thickness(8,2), Margin = new Thickness(3,0,0,0) };
        ToolTip.SetTip(settings, "Settings"); settings.Click += (_, _) => ShowSettings();
        _updateButton.Click += (_,_) => ShowSettings();
        Grid.SetColumn(_updateButton,1); Grid.SetColumn(refresh,2); Grid.SetColumn(settings,3);
        header.Children.Add(_updateButton); header.Children.Add(refresh); header.Children.Add(settings);
        root.Children.Add(header); root.Children.Add(_rows); root.Children.Add(_status);
        Content = root;
        ShowStatus(runtime.Mock ? "Synthetic fixture • no network or account access" : "Shared quota • Linux");
        runtime.Readings.Changed += (_, _) => Dispatcher.UIThread.Post(Rebuild);
        runtime.Registry.EnabledChanged += (_, _) => Dispatcher.UIThread.Post(Rebuild);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        timer.Tick += (_, _) => Rebuild();
        timer.Start();
        var updatesTimer = new DispatcherTimer { Interval = TimeSpan.FromHours(6) };
        async Task ProbeUpdates()
        {
            if (_runtime.Mock || !DesktopUpdates.Supported) return;
            try { await CheckUpdateAsync(_updateClose.Token); } catch { /* Settings offers manual retry. */ }
        }
        updatesTimer.Tick += async (_,_) => await ProbeUpdates();
        Opened += async (_,_) =>
        {
            if (!_runtime.Mock && DesktopUpdates.Supported) updatesTimer.Start();
            await ProbeUpdates();
        };
        Closed += (_, _) => { timer.Stop(); updatesTimer.Stop(); _updateClose.Cancel(); _updates.Dispose(); };
        Rebuild();
    }

    internal void ShowStatus(string message) => _status.Text = message;
    internal void Rebuild()
    {
        _rows.Children.Clear();
        foreach (var adapter in _runtime.Registry.Enabled)
        {
            var reading = _runtime.Readings.Current(adapter.Id);
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("88,65,*,43,34"), ColumnSpacing = 4, MinHeight = 26 };
            var name = new TextBlock {Text = adapter.DisplayName, FontSize = 11, VerticalAlignment = VerticalAlignment.Center};
            row.Children.Add(name);
            bool stale = reading?.Status == ReadingStatus.Error && _runtime.Readings.LastSuccessful(adapter.Id) is not null;
            var picture = stale ? _runtime.Readings.LastSuccessful(adapter.Id) : reading;
            var hasFigure = picture?.HasFigure == true && picture.RemainingPct is not null;
            var remaining = hasFigure ? picture!.RemainingPct!.Value : 0;
            var bar = new ProgressBar {Minimum = 0, Maximum=100, Value=remaining, Height=5, Width=65, MinWidth=0, MaxWidth=65, HorizontalAlignment=HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Opacity=stale ? .48 : 1};
            bar.IsVisible = hasFigure;
            if (remaining <= 20) bar.Foreground = Brushes.OrangeRed;
            var label = new TextBlock {FontSize=11, VerticalAlignment = VerticalAlignment.Center,
                Text = hasFigure ? $"{remaining:0}%" : reading?.Status switch
                {
                    ReadingStatus.NotLoggedIn => adapter.RequiresManualKey ? "No key" : "Login",
                    ReadingStatus.Error => "Error",
                    ReadingStatus.Unsupported => "N/A",
                    _ => "Loading"
                }, Opacity=stale ? .5 : 1};
            var chip = new TextBlock {FontSize=10, Text = hasFigure ? QuotaRowFormatter.ChipWithStaleSuffix(picture!.MostBindingWindow,stale) : "—", VerticalAlignment = VerticalAlignment.Center};
            var reset = new TextBlock {FontSize=10, VerticalAlignment=VerticalAlignment.Center, Text=hasFigure ? QuotaRowFormatter.FormatCompactUntil(QuotaRowFormatter.LookupMostBindingReset(picture!),DateTimeOffset.UtcNow) : "—"};
            Grid.SetColumn(bar,1);Grid.SetColumn(label,2);Grid.SetColumn(chip,3);Grid.SetColumn(reset,4);
            row.Children.Add(bar);row.Children.Add(label);row.Children.Add(chip);row.Children.Add(reset);
            var tip = picture?.AllWindows?.Select(w => QuotaRowFormatter.FormatTooltipLine(w, DateTimeOffset.UtcNow)) ?? [];
            ToolTip.SetTip(row, string.Join("\n", new[] {adapter.DisplayName, reading?.ErrorMessage ?? "", stale ? "Last known reading (stale)" : ""}.Concat(tip).Where(x=>!string.IsNullOrWhiteSpace(x))));
            _rows.Children.Add(row);
        }
    }

    internal async Task<ReleaseUpdate?> CheckUpdateAsync(CancellationToken ct)
    {
        if (_runtime.Mock)
        {
            // Synthetic higher version for smoke, no network and no install.
            _available = new ReleaseUpdate(new Version(99,0,0),new Uri("https://github.com/YangZhou91/CodingPlanTracker/releases/download/v99.0.0/PlanMeter-linux-x64.zip"),1,new string('0',64));
        }
        else _available = await _updates.CheckAsync(ct);
        _updateButton.IsVisible = _available is not null;
        return _available;
    }
    internal ReleaseUpdate? Available => _available;
    internal async Task InstallUpdateAsync(ReleaseUpdate release, CancellationToken ct)
    {
        if (_runtime.Mock) throw new InvalidOperationException("Mock mode cannot install.");
        var staged = await _updates.StageAsync(release,ct);
        _updates.ActivateAndStart(staged);
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop) desktop.Shutdown(0);
    }
    private SettingsWindow ShowSettings()
    {
        if (_settings?.IsVisible == true) { _settings.Activate(); return _settings; }
        _settings = new SettingsWindow(_runtime,this);
        _settings.Closed += (_,_) => _settings = null;
        _settings.Show(this);
        return _settings;
    }

    internal SettingsLease OpenSettingsForSmoke() => new(ShowSettings());
    internal sealed class SettingsLease(SettingsWindow window) : IDisposable
    {
        internal SettingsWindow Window => window;
        public void Dispose() { if(window.IsVisible) window.Close(); }
    }
}

internal sealed class SettingsWindow : Window
{
    private readonly DesktopRuntime _runtime;
    private readonly CancellationTokenSource _close = new();
    private readonly StackPanel _root = new(){Spacing=12, Margin=new Thickness(18)};
    internal int ProviderCount { get; private set; }
    private CheckBox? _startupToggle;
    private TextBlock? _startupFeedback;
    internal void ExerciseStartupForSmoke()
    {
        if (!_runtime.Mock || _startupToggle is null || _startupToggle.IsChecked != false)
            throw new InvalidOperationException("Startup mock initial state incorrect.");
        _startupToggle.IsChecked=true; ApplyStartup();
        if (!_runtime.AutostartEnabled || _startupToggle.IsChecked!=true)
            throw new InvalidOperationException("Startup enable not reflected.");
        _startupToggle.IsChecked=false; ApplyStartup();
        if (_runtime.AutostartEnabled || _startupToggle.IsChecked!=false)
            throw new InvalidOperationException("Startup disable not reflected.");
    }

    internal SettingsWindow(DesktopRuntime runtime, WidgetWindow widget)
    {
        _runtime = runtime;
        Title = "PlanMeter settings";
        Width=530; Height=640; MinWidth=440; MinHeight=380;
        Content = new ScrollViewer { Content = _root };
        Closing += (_, _) => _close.Cancel();
        _root.Children.Add(new TextBlock {Text="Settings", FontSize=20, FontWeight=FontWeight.Bold});
        _root.Children.Add(new TextBlock {Text=runtime.Mock ? "MOCK — settings are not persisted" : "Private credentials are stored in Linux Secret Service, not config.json.", TextWrapping=TextWrapping.Wrap, Opacity=.8});
        AddUpdates(widget);
        AddStartup();
        foreach(var adapter in runtime.Registry.All) AddProvider(adapter);
        AddGeneral();
    }

    private void AddStartup()
    {
        _startupToggle=new CheckBox {Content="Start PlanMeter when I sign in"};
        _startupFeedback=new TextBlock {TextWrapping=TextWrapping.Wrap,FontSize=11,Opacity=.8};
        try { _startupToggle.IsChecked=_runtime.AutostartEnabled; }
        catch { _startupToggle.IsEnabled=false; _startupFeedback.Text="Unable to read startup settings."; }
        _startupToggle.Click += (_,_) => ApplyStartup();
        _root.Children.Add(_startupToggle);
        _root.Children.Add(_startupFeedback);
    }
    private void ApplyStartup()
    {
        if (_startupToggle is null || _startupFeedback is null) return;
        try
        {
            _runtime.SetAutostart(_startupToggle.IsChecked==true);
            _startupToggle.IsChecked=_runtime.AutostartEnabled;
            _startupFeedback.Text=_startupToggle.IsChecked==true?"Startup enabled.":"Startup disabled.";
        }
        catch
        {
            try { _startupToggle.IsChecked=_runtime.AutostartEnabled; }
            catch { _startupToggle.IsEnabled=false; }
            _startupFeedback.Text="Startup setting could not be changed.";
        }
    }

    private void AddUpdates(WidgetWindow widget)
    {
        _root.Children.Add(new TextBlock { Text=$"Version {DesktopUpdates.Current.ToString(3)}", FontWeight=FontWeight.SemiBold });
        var row = new StackPanel { Orientation=Orientation.Horizontal, Spacing=6 };
        var check = new Button { Content="Check for updates" };
        var install = new Button { Content="Install and restart", IsEnabled=widget.Available is not null && !_runtime.Mock };
        var status = new TextBlock { Text=widget.Available is { } a ? $"Version {a.Version} available" : "Check GitHub Releases", TextWrapping=TextWrapping.Wrap };
        ReleaseUpdate? available=widget.Available;
        check.IsEnabled=DesktopUpdates.Supported;
        check.Click += async (_,_) =>
        {
            check.IsEnabled=false; install.IsEnabled=false; status.Text="Checking…";
            try
            {
                available=await widget.CheckUpdateAsync(_close.Token);
                status.Text=available is null ? "No newer stable release." : $"Version {available.Version} available";
                install.IsEnabled=available is not null && !_runtime.Mock;
            }
            catch { status.Text="Unable to verify latest release. Try again later."; }
            finally { check.IsEnabled=true; }
        };
        install.Click += async (_,_) =>
        {
            if (available is null || _runtime.Mock) return;
            check.IsEnabled=false; install.IsEnabled=false; status.Text="Downloading and validating…";
            try { await widget.InstallUpdateAsync(available,_close.Token); }
            catch { status.Text="Update failed. Existing version remains installed."; check.IsEnabled=true; install.IsEnabled=true; }
        };
        row.Children.Add(check); row.Children.Add(install);
        _root.Children.Add(row); _root.Children.Add(status);
    }

    private void AddProvider(IProviderAdapter adapter)
    {
        ProviderCount++;
        var card = new StackPanel {Spacing=7, Margin=new Thickness(3,3,3,8)};
        var enable = new CheckBox{Content=adapter.DisplayName, IsChecked=_runtime.Registry.IsEnabled(adapter.Id)};
        var feedback = new TextBlock {TextWrapping=TextWrapping.Wrap, FontSize=11};
        enable.Click += (_,_) =>
        {
            try { _runtime.SetProvider(adapter.Id, enable.IsChecked==true); feedback.Text="Updated"; }
            catch { enable.IsChecked=_runtime.Registry.IsEnabled(adapter.Id);feedback.Text="Unable to save settings."; }
        };
        card.Children.Add(enable);
        if(adapter.RequiresManualKey)
        {
            var key = new TextBox {Watermark="Enter provider key", PasswordChar='●'};
            var row = new StackPanel{Orientation=Orientation.Horizontal,Spacing=6};
            var save = new Button{Content="Test & save"};
            var clear = new Button{Content="Clear"};
            save.Click += async (_,_) =>
            {
                save.IsEnabled = false;
                try{feedback.Text=await _runtime.SaveKeyAsync(adapter,key.Text??"");key.Text="";}
                catch{feedback.Text="Key not saved: provider or keyring unavailable.";key.Text="";}
                finally{save.IsEnabled=true;}
            };
            clear.Click += async (_,_) => { try{await _runtime.ClearKeyAsync(adapter.Id);feedback.Text="Cleared";}catch{feedback.Text="Clear not confirmed."; } };
            row.Children.Add(save);row.Children.Add(clear);card.Children.Add(key);card.Children.Add(row);
        }
        else if(adapter.SupportsOAuthLogin)
        {
            var row=new StackPanel{Orientation=Orientation.Horizontal,Spacing=6};
            var login = new Button{Content="Device login"};var logout=new Button{Content="Logout"};
            login.Click += async (_,_) =>
            {
                login.IsEnabled=false;
                try
                {
                    feedback.Text=await _runtime.SignInGrokAsync(start => Dispatcher.UIThread.Post(() =>
                    {
                        feedback.Text=$"Open {start.VerificationUri}\nCode: {start.UserCode}";
                        if (Uri.TryCreate(start.VerificationUri,UriKind.Absolute,out var uri) && GrokOAuthFlow.IsTrustedVerificationUri(uri))
                        {
                            try{Process.Start(new ProcessStartInfo(uri.AbsoluteUri){UseShellExecute=true});}catch{}
                        }
                    }),_close.Token);
                }
                catch(OperationCanceledException){feedback.Text="Login cancelled";}
                catch{feedback.Text="Login failed.";}
                finally{login.IsEnabled=true;}
            };
            logout.Click += async (_,_) => {try{await _runtime.LogoutGrokAsync();feedback.Text="Logged out";}catch{feedback.Text="Logout not confirmed."; }};
            row.Children.Add(login);row.Children.Add(logout);card.Children.Add(row);
        }
        else card.Children.Add(new TextBlock {Text="Uses the local Codex CLI session (read-only).", FontSize=11,TextWrapping=TextWrapping.Wrap});
        card.Children.Add(feedback);
        _root.Children.Add(new Border{BorderBrush=Brushes.Gray,BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(6),Padding=new Thickness(9),Child=card});
    }

    private void AddGeneral()
    {
        var proxy = new CheckBox{Content="Use HTTP proxy (Grok/Codex/OpenCode)",IsChecked=_runtime.Proxy.Enabled};
        var addr = new TextBox{Text=_runtime.Proxy.Address,Watermark="host:port"};
        var interval = new TextBox{Text=((int)_runtime.Interval.Current.TotalSeconds).ToString(),Watermark="seconds (minimum 300)"};
        var theme = new ComboBox{ItemsSource=new[]{"dark","light"},SelectedItem=_runtime.Settings.Theme=="light"?"light":"dark"};
        var save = new Button{Content="Save general settings"};
        var status = new TextBlock{TextWrapping=TextWrapping.Wrap};
        save.Click += (_,_) =>
        {
            if (!int.TryParse(interval.Text,out int seconds)){status.Text="Enter seconds (minimum 300).";return;}
            try{var variant=(string?)theme.SelectedItem??"dark";_runtime.SetGeneral(seconds,proxy.IsChecked==true,addr.Text??"",variant);
                Application.Current!.RequestedThemeVariant=variant=="light"?ThemeVariant.Light:ThemeVariant.Dark;status.Text="Settings saved.";}
            catch(Exception ex) when(ex is ArgumentException or IOException or UnauthorizedAccessException){status.Text="Invalid settings or write failed.";}
        };
        _root.Children.Add(new TextBlock{Text="General",FontSize=16,FontWeight=FontWeight.SemiBold});
        _root.Children.Add(proxy);_root.Children.Add(addr);_root.Children.Add(new TextBlock{Text="Poll interval (seconds)"});_root.Children.Add(interval);_root.Children.Add(theme);_root.Children.Add(save);_root.Children.Add(status);
    }
}
