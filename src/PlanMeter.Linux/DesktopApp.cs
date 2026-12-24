using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Automation;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Media.Imaging;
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
        if (!settings.Window.IsVisible || settings.Window.ProviderCount != 6 || !settings.Window.IconsMatchThemeForSmoke())
            throw new InvalidOperationException("Settings window not rendered.");
        settings.Window.ExerciseStartupForSmoke();
        await settings.Window.ExerciseSettingsForSmoke();
        if (Program.PreviewDirectory is string settingsDir) Capture(settings.Window,Path.Combine(settingsDir,"settings.png"));
        foreach(var page in SettingsPresentation.Pages){settings.Window.SelectPageForSmoke(page);await Task.Delay(100);if(Program.PreviewDirectory is string dir)Capture(settings.Window,Path.Combine(dir,$"settings-{page.ToString().ToLowerInvariant()}.png"));}
        if(Program.PreviewDirectory is string lightDir)
        {
            settings.Window.SetThemeForSmoke(true);
            if(!settings.Window.IconsMatchThemeForSmoke())throw new InvalidOperationException("Provider icons did not update with theme.");
            foreach(var page in SettingsPresentation.Pages){settings.Window.SelectPageForSmoke(page);await Task.Delay(100);Capture(settings.Window,Path.Combine(lightDir,$"settings-light-{page.ToString().ToLowerInvariant()}.png"));}
        }
        runtime.SetProvider("grok", false);
        window.Rebuild();
        if (window.RowCount != 4) throw new InvalidOperationException("Disable did not remove row.");
        runtime.SetProvider("grok", true);
        window.Rebuild();
        if (window.RowCount != 5) throw new InvalidOperationException("Enable did not restore row.");
        if (runtime.Registry.IsEnabled(CommandCodeAdapter.Provider))
            throw new InvalidOperationException("Command Code must be opt-in.");
        runtime.SetProvider(CommandCodeAdapter.Provider, true);
        var commandCode = runtime.Registry.Get(CommandCodeAdapter.Provider)
            ?? throw new InvalidOperationException("Command Code not registered.");
        if (!(await runtime.SaveKeyAsync(commandCode, "synthetic-command-code-key")).Contains("Mock key verified"))
            throw new InvalidOperationException("Command Code mock key verification failed.");
        await runtime.Pollers[CommandCodeAdapter.Provider].RefreshNowAsync();
        window.Rebuild();
        if (window.RowCount != 6 || runtime.Readings.Current(CommandCodeAdapter.Provider)?.HasFigure != true)
            throw new InvalidOperationException("Command Code mock row not working.");
        if (Program.PreviewDirectory is string cmdDir) Capture(window,Path.Combine(cmdDir,"widget-commandcode.png"));
        await runtime.ClearKeyAsync(CommandCodeAdapter.Provider);
        if (runtime.Secrets[CommandCodeAdapter.Provider].Exists())
            throw new InvalidOperationException("Command Code key not cleared.");
        runtime.SetProvider(CommandCodeAdapter.Provider, false);
        window.Rebuild();
        if (window.RowCount != 5) throw new InvalidOperationException("Command Code opt-out failed.");
        if (!await runtime.RefreshAsync()) throw new InvalidOperationException("Refresh blocked unexpectedly.");
        Console.WriteLine("PLANMETER_SMOKE_OK widget=5 settings=6 commandcode_opt_in_out_key=ok icons=6 theme_icons=ok disable_enable=ok refresh=ok update_discovery=ok startup_toggle=ok mock_only=true settings_pages=4");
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
    private ReleaseCheckResult? _latestCheck;
    internal event Action? ReleaseChecked;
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
            var name = new TextBlock {Text = adapter.Id == CommandCodeAdapter.Provider ? "Cmd · Beta" : adapter.DisplayName, FontSize = 11, VerticalAlignment = VerticalAlignment.Center};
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
            ToolTip.SetTip(row, string.Join("\n", new[] {adapter.DisplayName, adapter.Id == CommandCodeAdapter.Provider ? "Experimental quota API (personal plan)" : "", reading?.ErrorMessage ?? "", stale ? "Last known reading (stale)" : ""}.Concat(tip).Where(x=>!string.IsNullOrWhiteSpace(x))));
            _rows.Children.Add(row);
        }
    }

    internal async Task<ReleaseUpdate?> CheckUpdateAsync(CancellationToken ct)
    {
        try
        {
            if (_runtime.Mock)
            {
                // Synthetic higher version for smoke, no network and no install.
                var update = new ReleaseUpdate(new Version(99,0,0),new Uri("https://github.com/YangZhou91/CodingPlanTracker/releases/download/v99.0.0/PlanMeter-linux-x64.zip"),1,new string('0',64));
                _latestCheck = new(update.Version, "Synthetic release notes\n- Updates page preview.", update);
            }
            else _latestCheck = await _updates.CheckAsync(ct);
            return Available;
        }
        catch { _latestCheck=null; throw; }
        finally { _updateButton.IsVisible=Available is not null; ReleaseChecked?.Invoke(); }
    }
    internal ReleaseCheckResult? LatestCheck => _latestCheck;
    internal ReleaseUpdate? Available => _latestCheck?.Available;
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
    private readonly Dictionary<ProviderId,Image> _providerMarks = new();
    private readonly Dictionary<string,Bitmap> _markCache = new(StringComparer.Ordinal);
    private StackPanel _root=null!;
    private readonly Dictionary<SettingsPage,StackPanel> _pages=new();
    private readonly Dictionary<SettingsPage,Button> _nav=new();
    private readonly Dictionary<SettingsPage,Border> _navMarkers=new();
    private readonly Dictionary<string,SolidColorBrush> _palette=new();
    private readonly TextBlock _title=new(){FontSize=28,FontWeight=FontWeight.Bold};
    private readonly TextBlock _description=new(){FontSize=14,TextWrapping=TextWrapping.Wrap};
    private readonly TextBlock _count=new(){FontSize=12,FontWeight=FontWeight.SemiBold};
    private readonly TextBlock _notice=new(){FontSize=12,TextWrapping=TextWrapping.Wrap};
    private ScrollViewer _scroll=null!;
    private SettingsPage _selected;
    private IBrush B(string key)=>_palette[key];
    private void Palette()
    {
        foreach(var p in SettingsPresentation.Palette(_runtime.Settings.Theme!="light"))
            if(_palette.TryGetValue(p.Key,out var brush))brush.Color=Color.Parse(p.Value);else _palette[p.Key]=new SolidColorBrush(Color.Parse(p.Value));
        foreach(var p in _nav){bool selected=p.Key==_selected;p.Value.Background=B(selected?"AccentTint":"Rail");p.Value.Foreground=B(selected?"AccentText":"Ink");p.Value.FontWeight=selected?FontWeight.SemiBold:FontWeight.Normal;_navMarkers[p.Key].IsVisible=selected;}
        foreach(var pair in _providerMarks) pair.Value.Source=LoadProviderMark(pair.Key);
    }

    private Bitmap? LoadProviderMark(ProviderId id)
    {
        bool dark=_runtime.Settings.Theme!="light";
        var variant=ProviderBrandIcons.Variant(id,dark);
        if(variant is null) return null;
        if(_markCache.TryGetValue(variant,out var cached)) return cached;
        using var png=ProviderBrandIcons.OpenPng(id,dark);
        if(png is null) return null;
        var bitmap=new Bitmap(png);_markCache.Add(variant,bitmap);return bitmap;
    }

    private Control CreateProviderIdentity(IProviderAdapter adapter)
    {
        var source=LoadProviderMark(adapter.Id);
        if(source is not null)
        {
            var mark=new Image{Width=28,Height=28,Source=source,Stretch=Stretch.Uniform,
                HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center,IsHitTestVisible=false};
            AutomationProperties.SetName(mark,adapter.DisplayName+" brand icon");
            _providerMarks[adapter.Id]=mark;
            return new Border{Width=36,Height=36,Child=mark,VerticalAlignment=VerticalAlignment.Center};
        }
        var initial=Label(adapter.DisplayName[..1].ToUpperInvariant(),17,true);
        initial.HorizontalAlignment=HorizontalAlignment.Center;initial.Foreground=B("AccentText");
        return new Border{Width=36,Height=36,CornerRadius=new CornerRadius(9),Background=B("AccentTint"),Child=initial};
    }
    internal bool IconsMatchThemeForSmoke()=>_providerMarks.Count==6 && _providerMarks.All(p=>
        ReferenceEquals(p.Value.Source,LoadProviderMark(p.Key)) && p.Value.Source is not null);

    private TextBlock Label(string text,int size=13,bool bold=false,bool muted=false)=>new(){Text=text,FontSize=size,Foreground=B(muted?"Muted":"Ink"),FontWeight=bold?FontWeight.SemiBold:FontWeight.Normal,TextWrapping=TextWrapping.Wrap,VerticalAlignment=VerticalAlignment.Center};
    private Border Card(Control content)=>new(){Child=content,Padding=new Thickness(18),Background=B("Surface"),BorderBrush=B("Border"),BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(10)};
    private Button Btn(string text,bool primary=false)=>new(){Content=text,Padding=new Thickness(10,6),MinHeight=32,CornerRadius=new CornerRadius(6),Background=B(primary?"Accent":"Surface"),Foreground=B(primary?"White":"Ink"),BorderBrush=B("Border"),BorderThickness=new Thickness(1)};
    private ToggleSwitch Switch(bool enabled,string label){var t=new ToggleSwitch{IsChecked=enabled,OnContent="",OffContent="",HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center};AutomationProperties.SetName(t,label);return t;}
    private static void At(Grid g,Control c,int column){Grid.SetColumn(c,column);g.Children.Add(c);}
    private static Grid Table()=>new(){ColumnDefinitions=new ColumnDefinitions("3*,2*,72,138")};
    private void Count()=>_count.Text=$"{_runtime.Registry.Enabled.Count()} of {_runtime.Registry.All.Count()} enabled";
    internal void SetThemeForSmoke(bool light){if(!_runtime.Mock)throw new InvalidOperationException("Mock-only.");_testTheme!.SelectedIndex=light?0:1;}
    internal void SelectPageForSmoke(SettingsPage page)
    {
        _nav[page].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        if(_selected!=page||_pages.Count(x=>x.Value.IsVisible)!=1||!_pages[page].IsVisible)
            throw new InvalidOperationException("Settings page navigation failed.");
    }
    private ComboBox? _testInterval,_testTheme;
    private ToggleSwitch? _testProxy;
    private TextBox? _testAddress;
    private Func<Task>? _testKey, _testCommandCodeKey;
    internal async Task ExerciseSettingsForSmoke()
    {
        if(!_runtime.Mock)throw new InvalidOperationException("Mock-only test.");
        SelectPageForSmoke(SettingsPage.General);
        var originalInterval=_testInterval!.SelectedIndex;var originalSeconds=_runtime.Interval.Current.TotalSeconds;
        _testInterval.SelectedIndex=originalInterval==0?1:0;
        if(_runtime.Interval.Current.TotalSeconds==originalSeconds)throw new InvalidOperationException("Interval did not update.");
        _testInterval.SelectedIndex=originalInterval;
        var originalTheme=_testTheme!.SelectedIndex;
        _testTheme.SelectedIndex=1-originalTheme;
        if(_runtime.Settings.Theme!=(_testTheme.SelectedIndex==0?"light":"dark"))throw new InvalidOperationException("Theme did not update.");
        _testTheme.SelectedIndex=originalTheme;
        SelectPageForSmoke(SettingsPage.Network);
        var originalProxy=_runtime.Proxy.Enabled;
        _testProxy!.IsChecked=!originalProxy;_testProxy.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        if(_runtime.Proxy.Enabled==originalProxy)throw new InvalidOperationException("Proxy did not update.");
        _testProxy.IsChecked=originalProxy;_testProxy.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        if(_runtime.Proxy.Enabled!=originalProxy)throw new InvalidOperationException("Proxy did not restore.");
        if(_testKey is null)throw new InvalidOperationException("Key editor unavailable.");
        await _testKey();
        if (_testCommandCodeKey is null) throw new InvalidOperationException("Command Code key editor unavailable.");
        await _testCommandCodeKey();
        SelectPageForSmoke(SettingsPage.Updates);
        if (_releaseNotesTitleForSmoke?.Text != "Release notes · v99.0.0" ||
            _releaseNotesTextForSmoke?.Text != "Synthetic release notes\n- Updates page preview.")
            throw new InvalidOperationException("Release notes not rendered in Updates.");
        SelectPageForSmoke(SettingsPage.Providers);
    }
    private void SelectPage(SettingsPage page)
    {
        _selected=page;foreach(var p in _pages)p.Value.IsVisible=p.Key==page;
        _title.Text=page.ToString();_description.Text=SettingsPresentation.Description(page);
        _count.IsVisible=page==SettingsPage.Providers;Count();_scroll.Offset=new Vector(0,0);Palette();
    }
    internal int ProviderCount { get; private set; }
    private ToggleSwitch? _startupToggle;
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
        _runtime=runtime;Palette();Title="PlanMeter Settings";Width=1050;Height=690;MinWidth=680;MinHeight=420;
        Resources["SystemAccentColor"]=Color.Parse(SettingsPresentation.Palette(_runtime.Settings.Theme!="light")["Accent"]);Background=B("Surface");WindowStartupLocation=WindowStartupLocation.CenterOwner;Closing+=(_,_)=>_close.Cancel();
        Closed+=(_,_)=>{foreach(var bitmap in _markCache.Values)bitmap.Dispose();_markCache.Clear();_providerMarks.Clear();};
        var columns=new Grid{ColumnDefinitions=new ColumnDefinitions("205,*")};
        var rail=new DockPanel{Margin=new Thickness(14,18)};
        var footer=new StackPanel{Spacing=5,Margin=new Thickness(10,0)};
        footer.Children.Add(Label($"Version {DesktopUpdates.Current.ToString(3)}",12,muted:true));
        DockPanel.SetDock(footer,Dock.Bottom);rail.Children.Add(footer);
        var brand=new Grid{ColumnDefinitions=new ColumnDefinitions("Auto,*"),Margin=new Thickness(6,4,0,22),MinHeight=42};
        var bars=new StackPanel{Orientation=Orientation.Horizontal,Spacing=4,HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center,Height=22};
        foreach(var h in new[]{10d,16d,22d})bars.Children.Add(new Border{Width=4,Height=h,Background=Brushes.White,CornerRadius=new CornerRadius(1),VerticalAlignment=VerticalAlignment.Bottom});
        brand.Children.Add(new Border{Width=34,Height=34,Background=B("Accent"),CornerRadius=new CornerRadius(9),Child=bars,VerticalAlignment=VerticalAlignment.Center});
        var brandLabels=new StackPanel{Margin=new Thickness(10,0,0,0),VerticalAlignment=VerticalAlignment.Center,Spacing=2};
        brandLabels.Children.Add(Label("PlanMeter",18,true));brandLabels.Children.Add(Label("Settings",12,muted:true));At(brand,brandLabels,1);
        DockPanel.SetDock(brand,Dock.Top);rail.Children.Add(brand);
        var nav=new StackPanel{Spacing=7};nav.Children.Add(Label("SETTINGS",11,true,true));
        foreach(var page in SettingsPresentation.Pages)
        {
            var button=Btn($"{SettingsPresentation.Glyph(page)}    {page}");
            button.HorizontalAlignment=HorizontalAlignment.Stretch;button.HorizontalContentAlignment=HorizontalAlignment.Left;
            button.MinHeight=43;button.BorderThickness=new Thickness(0);button.Padding=new Thickness(14,6);button.Click+=(_,_)=>SelectPage(page);
            AutomationProperties.SetName(button,page.ToString());
            var marker=new Border{Width=4,Height=25,CornerRadius=new CornerRadius(2),Background=B("Accent"),HorizontalAlignment=HorizontalAlignment.Left,VerticalAlignment=VerticalAlignment.Center,IsHitTestVisible=false,IsVisible=false};
            var navRow=new Grid();navRow.Children.Add(button);navRow.Children.Add(marker);
            _nav.Add(page,button);_navMarkers.Add(page,marker);nav.Children.Add(navRow);
        }
        rail.Children.Add(nav);columns.Children.Add(new Border{Child=rail,Background=B("Rail"),BorderBrush=B("Border"),BorderThickness=new Thickness(0,0,1,0)});
        var body=new DockPanel{Margin=new Thickness(24,18,24,14)};_notice.Foreground=B("Muted");DockPanel.SetDock(_notice,Dock.Bottom);body.Children.Add(_notice);
        var content=new StackPanel{Spacing=14,MinWidth=590};var header=new Grid{ColumnDefinitions=new ColumnDefinitions("*,Auto")};var titles=new StackPanel{Spacing=6};
        _title.Foreground=B("Ink");_description.Foreground=B("Muted");_count.Foreground=B("AccentText");titles.Children.Add(_title);titles.Children.Add(_description);header.Children.Add(titles);At(header,_count,1);content.Children.Add(header);
        _scroll=new ScrollViewer{Content=content,HorizontalScrollBarVisibility=ScrollBarVisibility.Auto,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};body.Children.Add(_scroll);At(columns,body,1);Content=columns;
        foreach(var page in SettingsPresentation.Pages){var panel=new StackPanel{Spacing=10};_pages.Add(page,panel);content.Children.Add(panel);}
        _root=_pages[SettingsPage.Providers];var table=Table();
        foreach(var entry in new[]{"PROVIDER","AUTHORIZATION","SHOW","MANAGE"}.Select((name,i)=>(name,i)))At(table,Label(entry.name,11,true,true),entry.i);
        _root.Children.Add(new Border{Child=table,Padding=new Thickness(14,10),Background=B("Panel"),CornerRadius=new CornerRadius(9)});
        foreach(var adapter in runtime.Registry.All)AddProvider(adapter);
        _root.Children.Add(Label("More actions (…) include clearing a saved key. Credentials are stored securely.",12,muted:true));
        _root.Children.Add(Label(runtime.Mock?"MOCK — settings are not persisted":"Provider visibility changes take effect immediately.",12,muted:true));
        _root=_pages[SettingsPage.General];AddGeneral();AddStartup();_root=_pages[SettingsPage.Updates];AddUpdates(widget);SelectPage(SettingsPage.Providers);
    }

    private void AddStartup()
    {
        _startupToggle=Switch(false,"Start PlanMeter when I sign in");
        _startupFeedback=new TextBlock {TextWrapping=TextWrapping.Wrap,FontSize=11,Opacity=.8};
        try { _startupToggle.IsChecked=_runtime.AutostartEnabled; }
        catch { _startupToggle.IsEnabled=false; _startupFeedback.Text="Unable to read startup settings."; }
        _startupToggle.Click += (_,_) => ApplyStartup();
        var group=new StackPanel{Spacing=10};group.Children.Add(Label("Startup",16,true));var row=new Grid{ColumnDefinitions=new ColumnDefinitions("*,Auto")};row.Children.Add(Label("Start with Linux — launch PlanMeter when you sign in."));At(row,_startupToggle,1);group.Children.Add(row);group.Children.Add(_startupFeedback);_root.Children.Insert(1,Card(group));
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

    private TextBlock? _releaseNotesTitleForSmoke, _releaseNotesTextForSmoke;
    private void AddUpdates(WidgetWindow widget)
    {
        var group=new StackPanel{Spacing=12};group.Children.Add(Label("Current version",12,muted:true));group.Children.Add(Label($"Version {DesktopUpdates.Current.ToString(3)}",28,true));
        var row = new StackPanel { Orientation=Orientation.Horizontal, Spacing=6 };
        var check=Btn("Check for updates",true);
        var install=Btn("Install and restart");
        var status=Label("");
        var notesTitle=Label("Release notes",16,true);
        var notesText=Label("Check for updates to load release notes.");
        if (_runtime.Mock) { _releaseNotesTitleForSmoke=notesTitle; _releaseNotesTextForSmoke=notesText; }
        bool installing=false, checking=false;
        void Render()
        {
            if(installing||checking)return;
            var latest=widget.LatestCheck;
            install.IsEnabled=latest?.Available is not null && !_runtime.Mock;
            status.Text=latest?.Available is { } update ? $"Version {update.Version} available" :
                latest is not null ? "No newer stable release." : "Check GitHub Releases";
            notesTitle.Text=latest?.NotesTitle ?? "Release notes";
            notesText.Text=latest?.NotesText ?? "Check for updates to load release notes.";
        }
        Render();
        widget.ReleaseChecked+=Render;Closed+=(_,_)=>widget.ReleaseChecked-=Render;
        check.IsEnabled=DesktopUpdates.Supported;
        check.Click += async (_,_) =>
        {
            checking=true;check.IsEnabled=false;install.IsEnabled=false;status.Text="Checking…";
            notesTitle.Text="Release notes";notesText.Text="Loading release notes…";
            try
            {
                await widget.CheckUpdateAsync(_close.Token);
                checking=false;Render();
            }
            catch { status.Text="Unable to verify latest release. Try again later.";notesText.Text="Unable to load release notes. Try again later."; }
            finally { checking=false;check.IsEnabled=DesktopUpdates.Supported; }
        };
        install.Click += async (_,_) =>
        {
            if (widget.Available is not { } available || _runtime.Mock) return;
            installing=true;check.IsEnabled=false;install.IsEnabled=false;status.Text="Downloading and validating…";
            try { await widget.InstallUpdateAsync(available,_close.Token); }
            catch { installing=false;status.Text="Update failed. Existing version remains installed.";check.IsEnabled=DesktopUpdates.Supported;install.IsEnabled=widget.Available is not null; }
        };
        row.Children.Add(check); row.Children.Add(install);
        var releases=Btn("GitHub Releases ↗");releases.Click+=(_,_)=>{try{Process.Start(new ProcessStartInfo("https://github.com/YangZhou91/CodingPlanTracker/releases"){UseShellExecute=true});}catch{status.Text="Could not open GitHub Releases.";}};row.Children.Add(releases);
        group.Children.Add(row);group.Children.Add(status);_root.Children.Add(Card(group));
        var notes=new StackPanel{Spacing=8};notes.Children.Add(notesTitle);notes.Children.Add(notesText);_root.Children.Add(Card(notes));
        var behavior=new StackPanel{Spacing=8};behavior.Children.Add(Label("Update behavior",16,true));behavior.Children.Add(Label("Stable releases",13,true));behavior.Children.Add(Label("A new version can be downloaded, checked and installed when you choose. Your settings and authorization stay intact.",12,muted:true));_root.Children.Add(Card(behavior));
    }

    private void AddProvider(IProviderAdapter adapter)
    {
        ProviderCount++;
        var card=new StackPanel{Spacing=6};var row=Table();var identity=new StackPanel{Orientation=Orientation.Horizontal,Spacing=10,VerticalAlignment=VerticalAlignment.Center};
        identity.Children.Add(CreateProviderIdentity(adapter));
        var titles=new StackPanel{Spacing=3};titles.Children.Add(Label(adapter.DisplayName,14,true));titles.Children.Add(Label(adapter.SupportsOAuthLogin?"Device authorization":adapter.RequiresManualKey?(adapter.Id == CommandCodeAdapter.Provider ? "API key (Beta)" : "API key"):"Local CLI",12,muted:true));identity.Children.Add(titles);row.Children.Add(identity);
        var status=Label("",12,true);var badge=new Border{Child=status,Padding=new Thickness(9,5),CornerRadius=new CornerRadius(12),VerticalAlignment=VerticalAlignment.Center,HorizontalAlignment=HorizontalAlignment.Left};At(row,badge,1);
        void RefreshStatus(){bool saved=false;string label;try{if(adapter.SupportsOAuthLogin){saved=_runtime.GrokManager?.HasStoredToken==true;label=saved?"Logged in":"Not logged in";}else if(adapter.RequiresManualKey){saved=_runtime.Secrets[adapter.Id].Exists();label=saved?"Key saved":"No key";}else{saved=true;label="Local session";}}catch{label="Unavailable";}status.Text=label;status.Foreground=B(saved?"AccentText":"Muted");badge.Background=B(saved?"AccentTint":"Panel");}
        RefreshStatus();
        var enable=Switch(_runtime.Registry.IsEnabled(adapter.Id),$"Show {adapter.DisplayName}");
        var feedback=Label("",12,muted:true);feedback.IsVisible=false;
        void Message(string text){feedback.Text=text;feedback.IsVisible=text.Length>0;}
        enable.Click+=(_,_)=>{try{_runtime.SetProvider(adapter.Id,enable.IsChecked==true);Message("");}catch{enable.IsChecked=_runtime.Registry.IsEnabled(adapter.Id);Message("Unable to save settings.");}Count();};
        At(row,enable,2);card.Children.Add(row);
        var actions=new StackPanel{Orientation=Orientation.Horizontal,Spacing=5,HorizontalAlignment=HorizontalAlignment.Right,VerticalAlignment=VerticalAlignment.Center};At(row,actions,3);
        if(adapter.RequiresManualKey)
        {
            var edit=Btn("Edit key");var more=Btn("…");more.Padding=new Thickness(8,5);AutomationProperties.SetName(more,$"More actions for {adapter.DisplayName}");actions.Children.Add(edit);actions.Children.Add(more);
            var editor=new StackPanel{Spacing=7,IsVisible=false};var key=new TextBox{Watermark="Enter provider key",PasswordChar='●'};var er=new StackPanel{Orientation=Orientation.Horizontal,Spacing=6};
            var save=Btn("Test & save",true);var cancel=Btn("Cancel");er.Children.Add(save);er.Children.Add(cancel);editor.Children.Add(key);editor.Children.Add(er);
            var confirmation=new StackPanel{Spacing=6,IsVisible=false};confirmation.Children.Add(Label($"Clear saved key for {adapter.DisplayName}?",13,true));var cr=new StackPanel{Orientation=Orientation.Horizontal,Spacing=6};var clear=Btn("Clear saved key");var no=Btn("Cancel");cr.Children.Add(clear);cr.Children.Add(no);confirmation.Children.Add(cr);
            edit.Click+=(_,_)=>{key.Text="";editor.IsVisible=true;confirmation.IsVisible=false;Message("");key.Focus();};
            var menu=new ContextMenu();var choice=new MenuItem{Header="Clear saved key"};choice.Click+=(_,_)=>{key.Text="";editor.IsVisible=false;confirmation.IsVisible=true;};menu.Items.Add(choice);more.ContextMenu=menu;more.Click+=(_,_)=>menu.Open(more);
            cancel.Click+=(_,_)=>{key.Text="";editor.IsVisible=false;Message("");};no.Click+=(_,_)=>confirmation.IsVisible=false;
            save.Click+=async (_,_)=>{save.IsEnabled=cancel.IsEnabled=edit.IsEnabled=more.IsEnabled=false;try{Message(await _runtime.SaveKeyAsync(adapter,key.Text??""));RefreshStatus();if(feedback.Text!.StartsWith("Key verified")||feedback.Text=="Mock key verified in memory.")editor.IsVisible=false;}catch{Message("Key not saved: provider or keyring unavailable.");}finally{key.Text="";save.IsEnabled=cancel.IsEnabled=edit.IsEnabled=more.IsEnabled=true;}};
            clear.Click+=async (_,_)=>{clear.IsEnabled=no.IsEnabled=edit.IsEnabled=more.IsEnabled=false;try{await _runtime.ClearKeyAsync(adapter.Id);Message("Cleared");confirmation.IsVisible=false;}catch{Message("Clear not confirmed.");}finally{RefreshStatus();clear.IsEnabled=no.IsEnabled=edit.IsEnabled=more.IsEnabled=true;}};
            card.Children.Add(editor);card.Children.Add(confirmation);
            if(_runtime.Mock&&(_testKey is null||adapter.Id == CommandCodeAdapter.Provider)){
            Func<Task> exerciseKey=async ()=>{
                SelectPageForSmoke(SettingsPage.Providers);edit.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                if(!editor.IsVisible||!string.IsNullOrEmpty(key.Text)||key.PasswordChar!='●')throw new InvalidOperationException("Key editor is not blank and masked.");
                key.Text="synthetic-fixture-key";SelectPageForSmoke(SettingsPage.General);SelectPageForSmoke(SettingsPage.Providers);
                if(!editor.IsVisible||key.Text!="synthetic-fixture-key")throw new InvalidOperationException("Navigation discarded key editor state.");
                cancel.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                if(editor.IsVisible||!string.IsNullOrEmpty(key.Text))throw new InvalidOperationException("Cancel did not clear key input.");
                edit.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));key.Text="synthetic-fixture-key";
                save.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                for(int i=0;i<100&&!save.IsEnabled;i++)await Task.Delay(20);
                if(editor.IsVisible||!_runtime.Secrets[adapter.Id].Exists()||status.Text!="Key saved")throw new InvalidOperationException("Mock test/save did not update authorization.");
                choice.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
                if(!confirmation.IsVisible||!_runtime.Secrets[adapter.Id].Exists())throw new InvalidOperationException("Clear confirmation missing.");
                clear.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                for(int i=0;i<100&&!clear.IsEnabled;i++)await Task.Delay(20);
                if(confirmation.IsVisible||_runtime.Secrets[adapter.Id].Exists()||status.Text!="No key")throw new InvalidOperationException("Mock clear did not update authorization.");
            };
            if(adapter.Id == CommandCodeAdapter.Provider) _testCommandCodeKey=exerciseKey; else _testKey=exerciseKey;
            }
        }
        else if(adapter.SupportsOAuthLogin)
        {
            var login=Btn("Log in");var logout=Btn("Log out");var cancel=Btn("Cancel");cancel.IsVisible=false;actions.Children.Add(login);actions.Children.Add(logout);actions.Children.Add(cancel);
            void SyncAuth(){RefreshStatus();login.IsVisible=status.Text!="Logged in";logout.IsVisible=!login.IsVisible;}SyncAuth();CancellationTokenSource? flow=null;
            login.Click+=async (_,_)=>{login.IsVisible=false;cancel.IsVisible=true;flow=CancellationTokenSource.CreateLinkedTokenSource(_close.Token);var token=flow.Token;
                try{Message(await _runtime.SignInGrokAsync(start=>Dispatcher.UIThread.Post(()=>{if(token.IsCancellationRequested)return;Message($"Open {start.VerificationUri}\nCode: {start.UserCode}");if(Uri.TryCreate(start.VerificationUri,UriKind.Absolute,out var uri)&&GrokOAuthFlow.IsTrustedVerificationUri(uri))try{Process.Start(new ProcessStartInfo(uri.AbsoluteUri){UseShellExecute=true});}catch{} }),token));}catch(OperationCanceledException){Message("Login cancelled");}catch{Message("Login failed.");}finally{flow.Dispose();flow=null;cancel.IsVisible=false;SyncAuth();}};
            cancel.Click+=(_,_)=>flow?.Cancel();logout.Click+=async (_,_)=>{logout.IsEnabled=false;try{await _runtime.LogoutGrokAsync();Message("Logged out");}catch{Message("Logout not confirmed.");}finally{logout.IsEnabled=true;SyncAuth();}};
        }
        else actions.Children.Add(Label("Automatic",12,muted:true));
        card.Children.Add(feedback);_root.Children.Add(new Border{Child=card,Padding=new Thickness(14,9),BorderBrush=B("Border"),BorderThickness=new Thickness(0,0,0,1)});
    }

    private void AddGeneral()
    {
        var general=_pages[SettingsPage.General];var network=_pages[SettingsPage.Network];
        int current=(int)_runtime.Interval.Current.TotalSeconds;int[] options=new[]{300,600,900,1800,3600,current}.Distinct().Order().ToArray();
        var interval=new ComboBox{ItemsSource=options.Select(i=>i%60==0?$"{i/60} min":$"{i} sec").Append("Custom…").ToArray(),SelectedIndex=Array.IndexOf(options,current),Width=118};
        var custom=new TextBox{Watermark="300–86400 sec",Width=135,IsVisible=false};var customApply=Btn("Apply");customApply.IsVisible=false;
        var cadence=new StackPanel{Orientation=Orientation.Horizontal,Spacing=6};cadence.Children.Add(custom);cadence.Children.Add(customApply);cadence.Children.Add(interval);
        var theme=new ComboBox{ItemsSource=new[]{"Light","Dark"},SelectedIndex=_runtime.Settings.Theme=="light"?0:1,Width=118};
        var proxy=Switch(_runtime.Proxy.Enabled,"Use HTTP proxy");var addr=new TextBox{Text=_runtime.Proxy.Address,Watermark="host:port",Width=210,IsEnabled=_runtime.Proxy.Enabled};var routing=Label("",13,true);bool syncing=false;
        void Sync(){syncing=true;var live=(int)_runtime.Interval.Current.TotalSeconds;int index=Array.IndexOf(options,live);interval.SelectedIndex=index<0?options.Length:index;custom.IsVisible=customApply.IsVisible=index<0;custom.Text=live.ToString();theme.SelectedIndex=_runtime.Settings.Theme=="light"?0:1;proxy.IsChecked=_runtime.Proxy.Enabled;addr.Text=_runtime.Proxy.Address;addr.IsEnabled=_runtime.Proxy.Enabled;routing.Text=_runtime.Proxy.Enabled?"Through HTTP proxy":"Direct (proxy disabled)";syncing=false;}
        void Save(int? seconds=null,bool? enabled=null,string? address=null,string? variant=null)
        {
            if(syncing)return;try{_runtime.SetGeneral(seconds??(int)_runtime.Interval.Current.TotalSeconds,enabled??_runtime.Proxy.Enabled,address??_runtime.Proxy.Address,variant??_runtime.Settings.Theme??"dark");Application.Current!.RequestedThemeVariant=_runtime.Settings.Theme=="light"?ThemeVariant.Light:ThemeVariant.Dark;Palette();_notice.Text="Preferences saved.";}catch{_notice.Text="Invalid setting or write failed; previous value retained.";}Sync();
        }
        _testInterval=interval;_testTheme=theme;_testProxy=proxy;_testAddress=addr;
        interval.SelectionChanged+=(_,_)=>{if(syncing||interval.SelectedIndex<0)return;if(interval.SelectedIndex==options.Length){custom.IsVisible=customApply.IsVisible=true;custom.Focus();}else Save(seconds:options[interval.SelectedIndex]);};
        customApply.Click+=(_,_)=>{if(int.TryParse(custom.Text,out var seconds))Save(seconds:seconds);else _notice.Text="Enter seconds between 300 and 86400.";};
        theme.SelectionChanged+=(_,_)=>{if(theme.SelectedIndex>=0&&!syncing)Save(variant:theme.SelectedIndex==0?"light":"dark");};
        proxy.Click+=(_,_)=>Save(enabled:proxy.IsChecked==true);addr.LostFocus+=(_,_)=>{if(!syncing&&addr.Text!=_runtime.Proxy.Address)Save(address:addr.Text??"");};addr.KeyDown+=(_,e)=>{if(e.Key==Avalonia.Input.Key.Enter&&addr.Text!=_runtime.Proxy.Address)Save(address:addr.Text??"");};
        Control SettingCard(string section,string title,string description,Control control){var box=new StackPanel{Spacing=12};box.Children.Add(Label(section,16,true));var row=new Grid{ColumnDefinitions=new ColumnDefinitions("*,Auto")};var left=new StackPanel{Spacing=5};left.Children.Add(Label(title,13,true));left.Children.Add(Label(description,12,muted:true));row.Children.Add(left);At(row,control,1);box.Children.Add(row);return Card(box);}
        general.Children.Add(SettingCard("Polling","Polling interval","Changes take effect on the next scheduled poll.",cadence));general.Children.Add(SettingCard("Appearance","Theme","Applies immediately. Saved for the next launch.",theme));
        var prox=new StackPanel{Spacing=12};prox.Children.Add(Label("HTTP proxy",16,true));var pr=new Grid{ColumnDefinitions=new ColumnDefinitions("*,Auto")};var text=new StackPanel{Spacing=5};text.Children.Add(Label("Use HTTP proxy",13,true));text.Children.Add(Label("Route selected providers through your local proxy.",12,muted:true));pr.Children.Add(text);At(pr,proxy,1);prox.Children.Add(pr);
        var ar=new Grid{ColumnDefinitions=new ColumnDefinitions("*,Auto")};ar.Children.Add(Label("Proxy address",13,true));At(ar,addr,1);prox.Children.Add(ar);network.Children.Add(Card(prox));
        var info=new StackPanel{Spacing=9};info.Children.Add(Label("Routing overview",16,true));info.Children.Add(routing);info.Children.Add(Label("Codex, Grok, OpenCode GO, Command Code",12,muted:true));info.Children.Add(Label("Always direct",13,true));info.Children.Add(Label("Z.ai, MiniMax",12,muted:true));network.Children.Add(Card(info));network.Children.Add(Label("Default address for Clash: 127.0.0.1:7897.",12,muted:true));Sync();
    }
}
