using Android;
using Android.Animation;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Net;
using Android.OS;
using Android.Security.Keystore;
using Android.Views;
using Android.Views.Animations;
using Android.Widget;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;
using Saturn.AppLogic;
using Saturn.Core.Models;
using Saturn.Core.Platform;
using Saturn.Core.State;
using Saturn.Core.Toml;
using Saturn.Core.Utils;
using Saturn.Platform.Android;
using Saturn.Presentation;
using Saturn.Presentation.Services;
using Saturn.Presentation.ViewModels;

namespace Saturn.Android.App;

/// <summary>
/// Minimal, icon-first native Android UI with a 60fps custom Canvas KineticOrbView,
/// persistent floating bottom dock, Android Keystore encryption, and TalkBack support.
/// </summary>
[global::Android.Runtime.Register("org.saturn.ui.android.MainActivity")]
public sealed class MainActivity : Activity
{
    private const int VpnPermissionRequestCode = 4001;
    private const int NotificationsPermissionRequestCode = 4002;

    private MainViewModel _main = null!;
    private AndroidServiceBridge _bridge = null!;
    private AndroidSimpleDialogService _dialogs = null!;
    private TextView? _serverNameView;
    private TextView? _statusTitleView;
    private TextView? _statusHintView;
    private View? _serverCapsule;
    private KineticOrbView? _orb;
    private Button? _pasteButton;
    private FrameLayout _contentContainer = null!;
    private readonly Dictionary<string, Button> _dockButtons = new();
    private string _activeTab = "home";
    private bool _dark = true;
    private bool _syncAttachInProgress;
    private LinearLayout _dockBar = null!;
    private FrameLayout _root = null!;

    private int Dp(int dp) => (int)Math.Round(dp * (Resources?.DisplayMetrics?.Density ?? 1f));

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        InitViewModel();
        BuildUi();
        RequestNotificationsIfNeeded();
        if (savedInstanceState == null) HandleDeepLink(Intent);
        RefreshHomeUi();
    }

    protected override void OnStart()
    {
        base.OnStart();
        SyncVpnServiceState();
    }

    public override void OnConfigurationChanged(global::Android.Content.Res.Configuration newConfig)
    {
        base.OnConfigurationChanged(newConfig);
        if ((AppTheme)_main.Settings.ThemeIndex == AppTheme.System)
        {
            var nextDark = ResolveIsDarkTheme();
            if (nextDark != _dark)
            {
                _dark = nextDark;
                UpdateDockStyles();
                SelectTab(_activeTab);
            }
        }
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        Intent = intent;
        HandleDeepLink(intent);
    }

    protected override void OnDestroy()
    {
        try { _orb?.StopLoop(); } catch { /* ignore */ }
        try { _bridge?.Dispose(); } catch { /* ignore */ }
        try { _main?.Dispose(); } catch { /* ignore */ }
        base.OnDestroy();
    }

    private void RequestNotificationsIfNeeded()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(33)) return;
        if (CheckSelfPermission(Manifest.Permission.PostNotifications) != global::Android.Content.PM.Permission.Granted)
            RequestPermissions([Manifest.Permission.PostNotifications], NotificationsPermissionRequestCode);
    }

    private void InitViewModel()
    {
        var paths = AndroidAppPaths.Create(FilesDir?.AbsolutePath ?? "");
        paths.EnsureRoot();
        AppLog.Configure(paths);

        var keystore = new AndroidKeystoreBridge(this);
        var state = new AppState(paths, new AndroidSecretProtector(keystore));
        _bridge = new AndroidServiceBridge(this);
        var backend = new AndroidVpnBackend(_bridge);
        var dispatcher = new AndroidUiDispatcher(this);
        var connection = new ConnectionController(state, backend, paths,
            new UnsupportedSystemProxy(), new AndroidPrivilegeService(), new NetworkProbe(), dispatcher);
        _dialogs = new AndroidSimpleDialogService(this);

        var services = new PresentationServices
        {
            State = state,
            Connection = connection,
            Paths = paths,
            Privileges = new AndroidPrivilegeService(),
            NetworkProbe = new NetworkProbe(),
            EngineManager = new AndroidEmbeddedEngineManager(),
            Startup = new AndroidStartupService(),
            ProtocolRegistration = new AndroidProtocolService(),
            Dispatcher = dispatcher,
            Dialogs = _dialogs,
            Clipboard = new AndroidClipboardService(this),
            Shell = new NullShellLauncher(),
            Theme = new NullThemeService(),
            Lifecycle = new AndroidLifecycle(this),
        };
        _main = new MainViewModel(services);
        _dark = ResolveIsDarkTheme();

        _main.Dashboard.PropertyChanged += (_, _) => RunOnUiThread(() =>
        {
            if (_activeTab == "home") RefreshHomeUi();
        });
        _main.Servers.Items.CollectionChanged += (_, _) => RunOnUiThread(() =>
        {
            if (_activeTab == "servers") RenderServersTab();
        });
        _main.Routing.Rules.CollectionChanged += (_, _) => RunOnUiThread(() =>
        {
            if (_activeTab == "routing") RenderRoutingTab();
        });
        _main.Logs.Entries.CollectionChanged += (_, _) => RunOnUiThread(() =>
        {
            if (_activeTab == "logs") RenderLogsTab();
        });
    }

    private void BuildUi()
    {
        _root = new FrameLayout(this);
        _root.SetFitsSystemWindows(true);
        _root.SetBackgroundColor(Color.ParseColor(_dark ? UiContract.Palette.Background : UiContract.Palette.BackgroundLight));

        _contentContainer = new FrameLayout(this);
        _root.AddView(_contentContainer, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        _dockBar = BuildFloatingIconDock();
        var dockParams = new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent,
            GravityFlags.Bottom | GravityFlags.CenterHorizontal)
        {
            BottomMargin = Dp(20),
        };
        _root.AddView(_dockBar, dockParams);

        SetContentView(_root);
        SelectTab(_activeTab);
    }

    private LinearLayout BuildFloatingIconDock()
    {
        _dockButtons.Clear();
        var bar = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        bar.SetPadding(Dp(10), Dp(6), Dp(10), Dp(6));
        ApplyDockBackground(bar);

        bar.AddView(MakeDockIcon("⌂", "home", UiContract.GetSection("dashboard").Title));
        bar.AddView(MakeDockIcon("◉", "servers", UiContract.GetSection("servers").Title));
        bar.AddView(MakeDockIcon("⇄", "routing", UiContract.GetSection("routing").Title));
        bar.AddView(MakeDockIcon("☰", "logs", UiContract.GetSection("logs").Title));
        bar.AddView(MakeDockIcon("⚙", "settings", UiContract.GetSection("settings").Title));
        return bar;
    }

    private void ApplyDockBackground(LinearLayout bar)
    {
        var bg = new GradientDrawable();
        bg.SetColor(Color.ParseColor(_dark ? "#CC141E33" : "#E6FFFFFF"));
        bg.SetCornerRadius(Dp(32));
        bar.Background = bg;
    }

    private Button MakeDockIcon(string glyph, string key, string label)
    {
        var btn = new Button(this)
        {
            Text = glyph,
            TextSize = 19f,
            ContentDescription = label,
        };
        btn.SetAllCaps(false);
        btn.Click += (_, _) => SelectTab(key);
        var lp = new LinearLayout.LayoutParams(Dp(48), Dp(44)) { LeftMargin = Dp(3), RightMargin = Dp(3) };
        btn.LayoutParameters = lp;
        _dockButtons[key] = btn;
        return btn;
    }

    private void UpdateDockStyles()
    {
        _root.SetBackgroundColor(Color.ParseColor(_dark ? UiContract.Palette.Background : UiContract.Palette.BackgroundLight));
        ApplyDockBackground(_dockBar);
        foreach (var (key, btn) in _dockButtons)
        {
            var active = _activeTab == key;
            var bg = new GradientDrawable();
            bg.SetColor(active ? Color.ParseColor(UiContract.Palette.Accent) : Color.Transparent);
            bg.SetCornerRadius(Dp(22));
            btn.Background = bg;
            btn.SetTextColor(active ? Color.White : Color.ParseColor(UiContract.Palette.TextMuted));
        }
    }

    private void SelectTab(string key)
    {
        _activeTab = key;
        _orb?.StopLoop();
        _orb = null;
        _serverNameView = null;
        _statusTitleView = null;
        _statusHintView = null;
        _serverCapsule = null;
        _pasteButton = null;

        UpdateDockStyles();
        switch (key)
        {
            case "servers": RenderServersTab(); break;
            case "routing": RenderRoutingTab(); break;
            case "logs": RenderLogsTab(); break;
            case "settings": RenderSettingsTab(); break;
            default: RenderHomeTab(); break;
        }
    }

    private void RenderHomeTab()
    {
        _contentContainer.RemoveAllViews();
        var stage = new FrameLayout(this);

        var capsule = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        capsule.SetPadding(Dp(16), Dp(9), Dp(16), Dp(9));
        var chipBg = new GradientDrawable();
        chipBg.SetColor(Color.ParseColor(_dark ? "#AA141E33" : "#E6FFFFFF"));
        chipBg.SetCornerRadius(Dp(24));
        capsule.Background = chipBg;

        _serverNameView = new TextView(this)
        {
            Text = _main.Dashboard.CurrentName,
            TextSize = 15f,
            Gravity = GravityFlags.Center,
            ContentDescription = "Select server",
        };
        _serverNameView.SetTextColor(Color.ParseColor(_dark ? UiContract.Palette.TextPrimary : UiContract.Palette.TextPrimaryLight));
        capsule.AddView(_serverNameView);
        capsule.Click += (_, _) => SelectTab("servers");
        _serverCapsule = capsule;

        var capParams = new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent,
            GravityFlags.Top | GravityFlags.CenterHorizontal)
        {
            TopMargin = Dp(40),
        };
        stage.AddView(capsule, capParams);

        // Keep orb dead center on screen so E2E tap at (WIDTH/2, HEIGHT/2) always hits it reliably.
        var orbSize = Dp(260);
        _orb = new KineticOrbView(this)
        {
            ContentDescription = _main.Dashboard.FriendlyConnectLabel,
        };
        _orb.Click += (_, _) => OnToggleClicked();
        stage.AddView(_orb, new FrameLayout.LayoutParams(orbSize, orbSize, GravityFlags.Center));

        var bottomStatus = new LinearLayout(this) { Orientation = Orientation.Vertical };
        bottomStatus.SetGravity(GravityFlags.CenterHorizontal);

        _statusTitleView = new TextView(this) { TextSize = 22f, Gravity = GravityFlags.Center };
        _statusTitleView.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        bottomStatus.AddView(_statusTitleView);

        _statusHintView = new TextView(this) { TextSize = 13f, Gravity = GravityFlags.Center };
        _statusHintView.SetTextColor(Color.ParseColor(UiContract.Palette.TextMuted));
        _statusHintView.SetPadding(Dp(24), Dp(6), Dp(24), 0);
        bottomStatus.AddView(_statusHintView);

        _pasteButton = new Button(this) { Text = UiContract.Texts.PasteLink, TextSize = 15f };
        _pasteButton.SetAllCaps(false);
        _pasteButton.SetPadding(Dp(24), 0, Dp(24), 0);
        var pasteBg = new GradientDrawable();
        pasteBg.SetColor(Color.ParseColor(UiContract.Palette.Accent));
        pasteBg.SetCornerRadius(Dp(22));
        _pasteButton.Background = pasteBg;
        _pasteButton.SetTextColor(Color.White);
        _pasteButton.Click += (_, _) => _ = ImportFromClipboardAsync();
        bottomStatus.AddView(_pasteButton, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, Dp(46)) { TopMargin = Dp(14) });

        var statusParams = new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent,
            GravityFlags.Bottom | GravityFlags.CenterHorizontal)
        {
            BottomMargin = Dp(96),
        };
        stage.AddView(bottomStatus, statusParams);

        _contentContainer.AddView(stage, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
        RefreshHomeUi();
    }

    private void RenderServersTab()
    {
        _contentContainer.RemoveAllViews();
        var scroll = new ScrollView(this);
        var list = new LinearLayout(this) { Orientation = Orientation.Vertical };
        list.SetPadding(Dp(20), Dp(44), Dp(20), Dp(96));

        var pasteBtn = new Button(this) { Text = UiContract.Texts.PasteLink, TextSize = 15f };
        pasteBtn.SetAllCaps(false);
        pasteBtn.SetPadding(Dp(24), 0, Dp(24), 0);
        var pbg = new GradientDrawable();
        pbg.SetColor(Color.ParseColor(UiContract.Palette.Accent));
        pbg.SetCornerRadius(Dp(24));
        pasteBtn.Background = pbg;
        pasteBtn.SetTextColor(Color.White);
        pasteBtn.Click += (_, _) => _ = ImportFromClipboardAsync();
        list.AddView(pasteBtn, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.WrapContent, Dp(46))
        {
            Gravity = GravityFlags.CenterHorizontal,
            BottomMargin = Dp(16),
        });

        if (_main.Servers.IsEmpty)
        {
            var empty = new TextView(this)
            {
                Text = UiContract.Texts.EmptyServers + "\n" + UiContract.Texts.EmptyServersHint,
                TextSize = 15f,
                Gravity = GravityFlags.Center,
            };
            empty.SetTextColor(Color.ParseColor(UiContract.Palette.TextMuted));
            empty.SetPadding(0, Dp(28), 0, 0);
            list.AddView(empty);
        }

        foreach (var item in _main.Servers.Items)
        {
            var card = new Button(this)
            {
                Text = item.HasPing ? $"{item.Name}   ● {item.PingText}" : item.Name,
                Gravity = GravityFlags.Left | GravityFlags.CenterVertical,
                TextSize = 15f,
            };
            card.SetAllCaps(false);
            card.SetPadding(Dp(18), Dp(14), Dp(18), Dp(14));
            card.SetTextColor(Color.ParseColor(_dark ? UiContract.Palette.TextPrimary : UiContract.Palette.TextPrimaryLight));
            var cbg = new GradientDrawable();
            cbg.SetColor(Color.ParseColor(item.IsConnected ? "#10332C" : item.IsActive ? "#1B2E52" : (_dark ? "#AA141E33" : "#FFFFFF")));
            cbg.SetCornerRadius(Dp(16));
            card.Background = cbg;
            var captured = item;
            card.Click += (_, _) => _ = SelectOrSwitchServerAsync(captured);
            card.LongClick += (_, args) =>
            {
                args.Handled = true;
                _ = DeleteServerWithConfirmAsync(captured);
            };
            list.AddView(card, new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = Dp(10) });
        }

        scroll.AddView(list);
        _contentContainer.AddView(scroll);
    }

    private void RenderSettingsTab()
    {
        _contentContainer.RemoveAllViews();
        var scroll = new ScrollView(this);
        var list = new LinearLayout(this) { Orientation = Orientation.Vertical };
        list.SetPadding(Dp(20), Dp(56), Dp(20), Dp(96));

        var title = new TextView(this)
        {
            Text = UiContract.GetSection("settings").Title,
            TextSize = 22f,
            Gravity = GravityFlags.Center,
        };
        title.SetTextColor(Color.ParseColor(_dark ? UiContract.Palette.TextPrimary : UiContract.Palette.TextPrimaryLight));
        title.SetPadding(0, 0, 0, Dp(20));
        list.AddView(title);

        Button MakeSettingsButton(string text, Action onClick)
        {
            var btn = new Button(this) { Text = text, TextSize = 15f };
            btn.SetAllCaps(false);
            var bg = new GradientDrawable();
            bg.SetColor(Color.ParseColor(_dark ? "#AA141E33" : "#FFFFFF"));
            bg.SetCornerRadius(Dp(18));
            btn.Background = bg;
            btn.SetTextColor(Color.ParseColor(_dark ? UiContract.Palette.TextPrimary : UiContract.Palette.TextPrimaryLight));
            btn.Click += (_, _) => onClick();
            return btn;
        }

        var themeLabel = (AppTheme)_main.Settings.ThemeIndex switch
        {
            AppTheme.Light => "Theme: Light",
            AppTheme.Dark => "Theme: Dark",
            _ => "Theme: System",
        };
        var themeBtn = MakeSettingsButton(themeLabel, () =>
        {
            var next = ((AppTheme)_main.Settings.ThemeIndex) switch
            {
                AppTheme.Dark => AppTheme.Light,
                AppTheme.Light => AppTheme.System,
                _ => AppTheme.Dark,
            };
            _main.Settings.ThemeIndex = (int)next;
            _dark = ResolveIsDarkTheme();
            UpdateDockStyles();
            RenderSettingsTab();
        });
        list.AddView(themeBtn, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, Dp(52)) { BottomMargin = Dp(10) });

        var autoReconnectBtn = MakeSettingsButton(
            $"Auto-reconnect: {(_main.Settings.AutoReconnect ? "On" : "Off")}",
            () =>
            {
                _main.Settings.AutoReconnect = !_main.Settings.AutoReconnect;
                RenderSettingsTab();
            });
        list.AddView(autoReconnectBtn, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, Dp(52)) { BottomMargin = Dp(10) });

        var stealthBtn = MakeSettingsButton(
            $"Stealth mode: {(_main.Settings.StealthMode ? "On" : "Off")}",
            () =>
            {
                _main.Settings.StealthMode = !_main.Settings.StealthMode;
                RenderSettingsTab();
            });
        list.AddView(stealthBtn, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, Dp(52)) { BottomMargin = Dp(10) });

        var transportOpts = _main.Settings.TransportOptions;
        var currentTransportIdx = Math.Clamp(_main.Settings.DefaultTransportIndex, 0, Math.Max(0, transportOpts.Count - 1));
        var transportBtn = MakeSettingsButton(
            $"Default transport: {(transportOpts.Count > 0 ? transportOpts[currentTransportIdx] : "Auto")}",
            () =>
            {
                if (transportOpts.Count > 0)
                    _main.Settings.DefaultTransportIndex = (currentTransportIdx + 1) % transportOpts.Count;
                RenderSettingsTab();
            });
        list.AddView(transportBtn, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, Dp(52)) { BottomMargin = Dp(10) });

        var ipv6Btn = MakeSettingsButton(
            $"Allow IPv6: {(_main.Settings.TunAllowIpv6 ? "On" : "Off")}",
            () =>
            {
                _main.Settings.TunAllowIpv6 = !_main.Settings.TunAllowIpv6;
                RenderSettingsTab();
            });
        list.AddView(ipv6Btn, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, Dp(52)) { BottomMargin = Dp(10) });

        var mtuBtn = MakeSettingsButton(
            $"TUN MTU: {_main.Settings.MtuText}",
            ShowMtuDialog);
        list.AddView(mtuBtn, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, Dp(52)) { BottomMargin = Dp(10) });

        var killSwitchBtn = MakeSettingsButton(
            $"Kill switch: {(_main.Settings.KillSwitch ? "On" : "Off")}",
            () =>
            {
                _main.Settings.KillSwitch = !_main.Settings.KillSwitch;
                RenderSettingsTab();
            });
        list.AddView(killSwitchBtn, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, Dp(52)) { BottomMargin = Dp(10) });

        var sysVpnBtn = MakeSettingsButton(
            "Android VPN settings (Always-On / Block without VPN)",
            () =>
            {
                try
                {
                    StartActivity(new Intent(global::Android.Provider.Settings.ActionVpnSettings));
                }
                catch (Exception ex)
                {
                    Toast.MakeText(this, Humanize.FriendlyError(ex.Message), ToastLength.Short)?.Show();
                }
            });
        list.AddView(sysVpnBtn, new LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MatchParent, Dp(52)) { BottomMargin = Dp(14) });

        var engineText = new TextView(this)
        {
            Text = $"Engine: libsaturn_android.so {_main.Settings.EngineVersion}",
            TextSize = 12.5f,
            Gravity = GravityFlags.Center,
        };
        engineText.SetTextColor(Color.ParseColor(UiContract.Palette.TextMuted));
        engineText.SetPadding(0, Dp(8), 0, Dp(4));
        list.AddView(engineText);

        var ver = new TextView(this)
        {
            Text = _main.Settings.Version,
            TextSize = 12.5f,
            Gravity = GravityFlags.Center,
        };
        ver.SetTextColor(Color.ParseColor(UiContract.Palette.TextMuted));
        list.AddView(ver);

        scroll.AddView(list);
        _contentContainer.AddView(scroll);
    }

    private void RenderRoutingTab()
    {
        _contentContainer.RemoveAllViews();
        var scroll = new ScrollView(this);
        var list = new LinearLayout(this) { Orientation = Orientation.Vertical };
        list.SetPadding(Dp(20), Dp(48), Dp(20), Dp(96));

        var title = new TextView(this)
        {
            Text = UiContract.GetSection("routing").Title,
            TextSize = 22f,
            Gravity = GravityFlags.Center,
        };
        title.SetTextColor(Color.ParseColor(_dark ? UiContract.Palette.TextPrimary : UiContract.Palette.TextPrimaryLight));
        title.SetPadding(0, 0, 0, Dp(14));
        list.AddView(title);

        if (_main.Routing.IsEmpty)
        {
            var empty = new TextView(this)
            {
                Text = "No routing rules yet.\nRules can be imported via subscription or desktop.",
                TextSize = 14f,
                Gravity = GravityFlags.Center,
            };
            empty.SetTextColor(Color.ParseColor(UiContract.Palette.TextMuted));
            empty.SetPadding(0, Dp(28), 0, 0);
            list.AddView(empty);
        }
        else
        {
            foreach (var rule in _main.Routing.Rules)
            {
                var captured = rule;
                var card = new Button(this)
                {
                    Text = $"{captured.Name}\n{captured.ActionDisplay} · {captured.ProtocolDisplay}",
                    TextSize = 14f,
                    Gravity = GravityFlags.Left | GravityFlags.CenterVertical,
                };
                card.SetAllCaps(false);
                card.SetPadding(Dp(14), Dp(10), Dp(14), Dp(10));
                card.SetTextColor(Color.ParseColor(captured.Enabled ? (_dark ? UiContract.Palette.TextPrimary : UiContract.Palette.TextPrimaryLight) : UiContract.Palette.TextMuted));
                var cbg = new GradientDrawable();
                cbg.SetColor(Color.ParseColor(_dark ? "#AA141E33" : "#FFFFFF"));
                cbg.SetCornerRadius(Dp(14));
                card.Background = cbg;
                card.Click += (_, _) =>
                {
                    captured.Enabled = !captured.Enabled;
                    RenderRoutingTab();
                };
                list.AddView(card, new LinearLayout.LayoutParams(
                    ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = Dp(8) });
            }
        }

        scroll.AddView(list);
        _contentContainer.AddView(scroll);
    }

    private void RenderLogsTab()
    {
        _contentContainer.RemoveAllViews();
        var scroll = new ScrollView(this);
        var list = new LinearLayout(this) { Orientation = Orientation.Vertical };
        list.SetPadding(Dp(16), Dp(48), Dp(16), Dp(96));

        var title = new TextView(this)
        {
            Text = UiContract.GetSection("logs").Title,
            TextSize = 22f,
            Gravity = GravityFlags.Center,
        };
        title.SetTextColor(Color.ParseColor(_dark ? UiContract.Palette.TextPrimary : UiContract.Palette.TextPrimaryLight));
        title.SetPadding(0, 0, 0, Dp(14));
        list.AddView(title);

        var entries = _main.Logs.Entries;
        if (entries.Count == 0)
        {
            var empty = new TextView(this)
            {
                Text = "No log entries yet.",
                TextSize = 14f,
                Gravity = GravityFlags.Center,
            };
            empty.SetTextColor(Color.ParseColor(UiContract.Palette.TextMuted));
            empty.SetPadding(0, Dp(28), 0, 0);
            list.AddView(empty);
        }
        else
        {
            foreach (var entry in entries.Skip(Math.Max(0, entries.Count - 200)))
            {
                var row = new TextView(this)
                {
                    Text = $"{entry.Timestamp:HH:mm:ss}  {entry.Message}",
                    TextSize = 11.5f,
                    Typeface = Typeface.Monospace,
                };
                row.SetTextColor(Color.ParseColor(_dark ? "#D7E0EE" : "#1F2A3C"));
                row.SetPadding(0, Dp(2), 0, Dp(2));
                list.AddView(row);
            }
        }

        scroll.AddView(list);
        _contentContainer.AddView(scroll);
    }

    private bool ResolveIsDarkTheme() => (AppTheme)_main.Settings.ThemeIndex switch
    {
        AppTheme.Light => false,
        AppTheme.Dark => true,
        _ => ((Resources?.Configuration?.UiMode ?? global::Android.Content.Res.UiMode.NightUndefined) & global::Android.Content.Res.UiMode.NightMask) == global::Android.Content.Res.UiMode.NightYes,
    };

    private void ShowMtuDialog()
    {
        var input = new EditText(this)
        {
            Text = _main.Settings.MtuText,
            InputType = global::Android.Text.InputTypes.ClassNumber,
        };
        input.SetSelection(input.Text?.Length ?? 0);
        new AlertDialog.Builder(this)!
            .SetTitle("TUN MTU")!
            .SetMessage("Enter MTU between 576 and 1500")!
            .SetView(input)!
            .SetPositiveButton("Save", (_, _) =>
            {
                if (int.TryParse(input.Text?.Trim(), out var mtu) && mtu is >= 576 and <= 1500)
                {
                    _main.Settings.MtuText = mtu.ToString();
                    RenderSettingsTab();
                }
                else
                {
                    Toast.MakeText(this, "Enter an integer between 576 and 1500.", ToastLength.Short)?.Show();
                }
            })!
            .SetNegativeButton("Cancel", (_, _) => { })!
            .Show();
    }

    private Task<bool> ConfirmAsync(string title, string message, string primary = "OK", string cancel = "Cancel")
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        RunOnUiThread(() =>
        {
            var dialog = new AlertDialog.Builder(this)!
                .SetTitle(title)!
                .SetMessage(message)!
                .SetPositiveButton(primary, (_, _) => tcs.TrySetResult(true))!
                .SetNegativeButton(cancel, (_, _) => tcs.TrySetResult(false))!
                .Create()!;
            dialog.CancelEvent += (_, _) => tcs.TrySetResult(false);
            dialog.Show();
        });
        return tcs.Task;
    }

    private async Task ImportFromClipboardAsync()
    {
        try
        {
            var clipboard = new AndroidClipboardService(this);
            var text = await clipboard.GetTextAsync();
            if (string.IsNullOrWhiteSpace(text))
            {
                _dialogs.Info("Clipboard is empty", "Copy a saturn:// link or a TOML configuration.");
                return;
            }
            var result = ProfileImporter.Import(text);
            if (result.Rules.Count > 0 || result.FinalAction != null)
            {
                var applyRules = await ConfirmAsync(
                    "Import rules?",
                    $"Routing rules found in the configuration: {result.Rules.Count}. Add them to the current ones?",
                    "Add",
                    "Skip");
                _dialogs.SetNextConfirmResult("Import rules?", applyRules);
            }
            try
            {
                await _main.Servers.ApplyImportAsync(result);
            }
            finally
            {
                _dialogs.ClearNextConfirmResult();
            }
            if (_activeTab == "home") RefreshHomeUi();
            else if (_activeTab == "servers") RenderServersTab();
        }
        catch (Exception ex)
        {
            _dialogs.Info("Import failed", ex.Message);
        }
    }

    private async Task SelectOrSwitchServerAsync(ProfileItem item)
    {
        var active = _main.Connection.CurrentProfile;
        var isLive = _main.Connection.State is ConnectionState.Connected or ConnectionState.Connecting or ConnectionState.Reconnecting;
        if (isLive && active != null && active.Id != item.Id)
        {
            var ok = await ConfirmAsync(
                "Switch server?",
                "The current connection will be restarted with the selected server.",
                "Switch",
                "Cancel");
            if (!ok) return;
            _main.State.SelectProfile(item.Profile);
            _main.Servers.UpdateActiveFlags();
            _main.Dashboard.NotifyProfileChanged();
            SelectTab("home");
            await _main.Dashboard.ConnectProfileAsync(item.Profile);
            return;
        }
        _main.Servers.Select(item);
        SelectTab("home");
    }

    private async Task DeleteServerWithConfirmAsync(ProfileItem item)
    {
        var ok = await ConfirmAsync(
            "Delete server?",
            $"\"{item.Name}\" will be deleted together with the saved connection parameters.",
            "Delete",
            "Cancel");
        if (!ok) return;
        if (item.Id == _main.Connection.CurrentProfile?.Id &&
            _main.Connection.State is ConnectionState.Connected or ConnectionState.Connecting or ConnectionState.Reconnecting)
        {
            await _main.Connection.DisconnectAsync();
        }
        _main.State.RemoveProfile(item.Profile);
        if (_main.State.Profiles.Count == 0)
            _bridge.ClearPersistedAlwaysOnConfig();
        _main.Servers.Reload();
        _main.Dashboard.NotifyProfileChanged();
        if (_activeTab == "servers") RenderServersTab();
    }

    private void SyncVpnServiceState()
    {
        try
        {
            var (nativeState, profileId, error) = _bridge.QueryServiceState();
            if (nativeState is 1 or 2 or 3)
            {
                if (_main.Connection.State == ConnectionState.Disconnected && !_syncAttachInProgress)
                {
                    var profile = Guid.TryParse(profileId, out var pid)
                        ? _main.State.FindProfile(pid) ?? _main.State.SelectedProfile
                        : _main.State.SelectedProfile;
                    if (profile != null && VpnService.Prepare(this) == null)
                    {
                        _ = AttachActiveSessionAsync(profile);
                    }
                }
            }
            else if (nativeState is 0 or 4)
            {
                if (_main.Connection.State is ConnectionState.Connected or ConnectionState.Connecting or ConnectionState.Reconnecting)
                {
                    _bridge.SyncExternalTerminalState(nativeState, error);
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Debug("ui", "VPN state sync skipped: " + ex.Message);
        }
    }

    private async Task AttachActiveSessionAsync(Profile profile)
    {
        _syncAttachInProgress = true;
        try
        {
            _bridge.PrepareAttachForProfile(profile.Id.ToString());
            await _main.Dashboard.ConnectProfileAsync(profile);
        }
        catch (Exception ex)
        {
            AppLog.Debug("ui", "Attach active VPN session failed: " + ex.Message);
        }
        finally
        {
            _bridge.ClearAttachProfile();
            _syncAttachInProgress = false;
        }
    }

    private void OnToggleClicked()
    {
        if (!_main.Dashboard.HasProfile)
        {
            SelectTab("servers");
            return;
        }
        _orb?.TriggerTapSpring();

        if (!_main.Dashboard.IsConnected)
        {
            var prepare = VpnService.Prepare(this);
            if (prepare != null)
            {
                StartActivityForResult(prepare, VpnPermissionRequestCode);
                return;
            }
        }
        _main.Dashboard.ToggleConnectionCommand.Execute(null);
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode == VpnPermissionRequestCode && resultCode == Result.Ok)
            _main.Dashboard.ToggleConnectionCommand.Execute(null);
    }

    private void RefreshHomeUi()
    {
        if (_activeTab != "home" || _orb == null || _serverCapsule == null ||
            _serverNameView == null || _statusTitleView == null || _statusHintView == null || _pasteButton == null)
            return;
        var d = _main.Dashboard;
        _serverCapsule.Visibility = d.HasProfile ? ViewStates.Visible : ViewStates.Invisible;
        _serverNameView.Text = d.CurrentName + "  ⌄";
        _statusTitleView.Text = d.HeroTitle;
        _statusHintView.Text = d.HeroHint;
        _pasteButton.Visibility = d.HasProfile ? ViewStates.Gone : ViewStates.Visible;
        _statusTitleView.SetTextColor(Color.ParseColor(d.IsConnected
            ? UiContract.Palette.Success
            : d.HasError
                ? UiContract.Palette.Danger
                : (_dark ? UiContract.Palette.TextPrimary : UiContract.Palette.TextPrimaryLight)));
        _orb.ContentDescription = d.FriendlyConnectLabel;
        _orb.UpdateState(d.State, d.HasProfile);
    }

    private void HandleDeepLink(Intent? intent)
    {
        var data = intent?.DataString;
        if (string.IsNullOrWhiteSpace(data) ||
            !data.StartsWith("saturn://", StringComparison.OrdinalIgnoreCase)) return;
        _ = HandleInviteAsync(data);
    }

    private async Task HandleInviteAsync(string data)
    {
        try
        {
            var result = await _main.Connection.Invites.HandleAsync(data.Trim());
            RunOnUiThread(() =>
            {
                _main.Servers.Reload();
                _main.Dashboard.NotifyProfileChanged();
                if (result.ProfileSaved)
                {
                    _main.Navigate("dashboard");
                    SelectTab("home");
                }
                string? message = null;
                if (!result.ProfileSaved)
                    message = "Import failed: " + Humanize.FriendlyError(result.Error ?? result.Message);
                else if (result.Revoked)
                    message = "Link revoked. The profile was kept, but connecting is blocked. " + result.Error;
                else if (result.Error != null)
                    message = "Profile saved, but the link could not be loaded yet. " + result.Error;
                if (!string.IsNullOrWhiteSpace(message))
                    Toast.MakeText(this, message, ToastLength.Long)?.Show();
            });
        }
        catch (Exception ex)
        {
            RunOnUiThread(() =>
                Toast.MakeText(this, Humanize.FriendlyError(ex.Message), ToastLength.Long)?.Show());
        }
    }

    /// <summary>Persistent AES-256-GCM master key wrapped by Android Keystore.</summary>
    private sealed class AndroidKeystoreBridge(Context context) : IAndroidKeystoreBridge
    {
        private const string PrefsName = "saturn_keystore_vault";
        private const string PrefWrappedKey = "wrapped_master_key";
        private const string PrefIv = "wrapped_master_iv";
        private readonly object _lock = new();
        private byte[]? _cached;

        public byte[] GetOrCreateMasterKey(string alias)
        {
            lock (_lock)
            {
                if (_cached != null) return _cached;
                var prefs = context.GetSharedPreferences(PrefsName, FileCreationMode.Private)!;
                var ks = KeyStore.GetInstance("AndroidKeyStore")!;
                ks.Load(null);

                if (!ks.ContainsAlias(alias))
                {
                    var keyGen = KeyGenerator.GetInstance(KeyProperties.KeyAlgorithmAes, "AndroidKeyStore")!;
                    var spec = new KeyGenParameterSpec.Builder(alias, KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt)
                        .SetBlockModes(KeyProperties.BlockModeGcm)
                        .SetEncryptionPaddings(KeyProperties.EncryptionPaddingNone)
                        .SetKeySize(256)
                        .Build();
                    keyGen.Init(spec);
                    keyGen.GenerateKey();
                }

                var wrappedB64 = prefs.GetString(PrefWrappedKey, null);
                var ivB64 = prefs.GetString(PrefIv, null);
                var hasWrapped = !string.IsNullOrEmpty(wrappedB64);
                var hasIv = !string.IsNullOrEmpty(ivB64);

                if (hasWrapped || hasIv)
                {
                    if (!hasWrapped || !hasIv || !ks.ContainsAlias(alias))
                        throw new InvalidOperationException("Android Keystore master key metadata is incomplete or missing.");
                    var existingKek = ks.GetKey(alias, null)
                        ?? throw new InvalidOperationException("Android Keystore master key is unavailable.");
                    var cipher = Cipher.GetInstance("AES/GCM/NoPadding")!;
                    cipher.Init(CipherMode.DecryptMode, existingKek, new GCMParameterSpec(128, Convert.FromBase64String(ivB64!)));
                    var unwrapped = cipher.DoFinal(Convert.FromBase64String(wrappedB64!));
                    if (unwrapped is not { Length: 32 })
                        throw new InvalidOperationException("Unwrapped Android Keystore master key has invalid length.");
                    _cached = unwrapped;
                    return _cached;
                }

                var kek = ks.GetKey(alias, null)
                    ?? throw new InvalidOperationException("Android Keystore master key could not be created.");
                var created = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
                var encCipher = Cipher.GetInstance("AES/GCM/NoPadding")!;
                encCipher.Init(CipherMode.EncryptMode, kek);
                var wrapped = encCipher.DoFinal(created)!;
                var iv = encCipher.GetIV()!;
                prefs.Edit()!
                    .PutString(PrefWrappedKey, Convert.ToBase64String(wrapped))!
                    .PutString(PrefIv, Convert.ToBase64String(iv))!
                    .Apply();
                _cached = created;
                return _cached;
            }
        }
    }

    /// <summary>60fps custom Canvas orb with proper Animator lifecycle cleanup.</summary>
    private sealed class KineticOrbView : View
    {
        private readonly Paint _paint = new(PaintFlags.AntiAlias);
        private readonly ValueAnimator _loop;
        private readonly float[] _pAngle = new float[12];
        private readonly float[] _pDist = new float[12];
        private readonly float[] _pSpeed = new float[12];
        private Shader? _haloShader;
        private Shader? _sphereShader;
        private Shader? _specShader;
        private int _cachedW;
        private int _cachedH;
        private Color _cachedC1;
        private Color _cachedC2;
        private bool _shadersInit;
        private long _lastFrameMs;
        private float _smoothedDt = 1f / 60f;
        private float _phase;
        private float _r1 = 91f, _g1 = 141f, _b1 = 239f;
        private float _r2 = 139f, _g2 = 92f, _b2 = 246f;
        private ConnectionState _state = ConnectionState.Disconnected;
        private bool _hasProfile = true;

        public KineticOrbView(Context context) : base(context)
        {
            var rng = new Random(1337);
            for (var i = 0; i < _pAngle.Length; i++)
            {
                _pAngle[i] = (float)(rng.NextDouble() * Math.PI * 2);
                _pDist[i] = 0.58f + (float)rng.NextDouble() * 0.30f;
                _pSpeed[i] = ((float)rng.NextDouble() * 0.5f + 0.2f) * (i % 2 == 0 ? 1 : -1);
            }

            _loop = ValueAnimator.OfFloat(0f, 1f)!;
            _loop.SetDuration(1000);
            _loop.SetInterpolator(new LinearInterpolator());
            _loop.RepeatCount = ValueAnimator.Infinite;
            _loop.Update += (_, _) =>
            {
                var nowMs = SystemClock.UptimeMillis();
                var rawDt = _lastFrameMs == 0 ? 1f / 60f : (nowMs - _lastFrameMs) / 1000f;
                _lastFrameMs = nowMs;
                if (rawDt > 0.1f) rawDt = 1f / 60f;
                rawDt = Math.Clamp(rawDt, 0.001f, 0.033f);
                _smoothedDt += (rawDt - _smoothedDt) * 0.25f;
                var speed = _state is ConnectionState.Connecting or ConnectionState.Reconnecting ? 4.8f : 1.5f;
                _phase += _smoothedDt * speed;
                Invalidate();
            };
        }

        protected override void OnAttachedToWindow()
        {
            base.OnAttachedToWindow();
            if (!_loop.IsStarted && Visibility == ViewStates.Visible)
                _loop.Start();
        }

        protected override void OnDetachedFromWindow()
        {
            StopLoop();
            base.OnDetachedFromWindow();
        }

        protected override void OnVisibilityChanged(View changedView, ViewStates visibility)
        {
            base.OnVisibilityChanged(changedView, visibility);
            if (visibility == ViewStates.Visible && IsAttachedToWindow)
            {
                if (!_loop.IsStarted) _loop.Start();
                else if (_loop.IsPaused) _loop.Resume();
            }
            else if (_loop.IsStarted && !_loop.IsPaused)
            {
                _loop.Pause();
            }
        }

        public void StopLoop()
        {
            _lastFrameMs = 0;
            if (_loop.IsStarted) _loop.Cancel();
        }

        public void UpdateState(ConnectionState state, bool hasProfile)
        {
            _state = state;
            _hasProfile = hasProfile;
            Invalidate();
        }

        public void TriggerTapSpring()
        {
            Animate()?.ScaleX(0.95f).ScaleY(0.95f).SetDuration(75)
                .WithEndAction(new Java.Lang.Runnable(() =>
                    Animate()?.ScaleX(1f).ScaleY(1f).SetDuration(180)
                        .SetInterpolator(new DecelerateInterpolator(2.0f)).Start()))
                .Start();
        }

        protected override void OnDraw(Canvas? canvas)
        {
            if (canvas == null) return;
            var cx = Width * 0.5f;
            var cy = Height * 0.5f;
            var br = Math.Min(Width, Height) * 0.23f;

            var (tr1, tg1, tb1, tr2, tg2, tb2, glyph) = !_hasProfile
                ? (91f, 141f, 239f, 139f, 92f, 246f, "+")
                : _state switch
                {
                    ConnectionState.Connected => (16f, 217f, 155f, 6f, 182f, 212f, "✓"),
                    ConnectionState.Connecting or ConnectionState.Reconnecting => (251f, 191f, 36f, 245f, 158f, 11f, "↻"),
                    ConnectionState.Error => (251f, 113f, 133f, 225f, 29f, 72f, "!"),
                    _ => (91f, 141f, 239f, 139f, 92f, 246f, "⏻"),
                };
            var k = 1f - (float)Math.Exp(-6.0 * _smoothedDt);
            _r1 += (tr1 - _r1) * k; _g1 += (tg1 - _g1) * k; _b1 += (tb1 - _b1) * k;
            _r2 += (tr2 - _r2) * k; _g2 += (tg2 - _g2) * k; _b2 += (tb2 - _b2) * k;
            if (Math.Abs(tr1 - _r1) < 0.5f && Math.Abs(tg1 - _g1) < 0.5f && Math.Abs(tb1 - _b1) < 0.5f) { _r1 = tr1; _g1 = tg1; _b1 = tb1; }
            if (Math.Abs(tr2 - _r2) < 0.5f && Math.Abs(tg2 - _g2) < 0.5f && Math.Abs(tb2 - _b2) < 0.5f) { _r2 = tr2; _g2 = tg2; _b2 = tb2; }

            var c1 = Color.Rgb((int)Math.Round(_r1), (int)Math.Round(_g1), (int)Math.Round(_b1));
            var c2 = Color.Rgb((int)Math.Round(_r2), (int)Math.Round(_g2), (int)Math.Round(_b2));

            if (!_shadersInit || _cachedW != Width || _cachedH != Height || c1.ToArgb() != _cachedC1.ToArgb() || c2.ToArgb() != _cachedC2.ToArgb())
            {
                _shadersInit = true;
                _cachedW = Width;
                _cachedH = Height;
                _cachedC1 = c1;
                _cachedC2 = c2;
                _haloShader = new RadialGradient(cx, cy, br * 2.0f,
                    [Color.Argb(90, c1.R, c1.G, c1.B), Color.Argb(0, c1.R, c1.G, c1.B)],
                    null, Shader.TileMode.Clamp!);
                _sphereShader = new LinearGradient(cx - br, cy - br, cx + br, cy + br, c1, c2, Shader.TileMode.Clamp!);
                _specShader = new RadialGradient(cx - br * 0.25f, cy - br * 0.35f, br * 0.7f,
                    [Color.Argb(110, 255, 255, 255), Color.Argb(0, 255, 255, 255)], null, Shader.TileMode.Clamp!);
            }

            var breath = 1f + (float)Math.Sin(_phase * 1.4f) * 0.06f;
            _paint.SetStyle(Paint.Style.Fill);
            canvas.Save();
            canvas.Scale(breath, breath, cx, cy);
            _paint.SetShader(_haloShader);
            canvas.DrawCircle(cx, cy, br * 2.0f, _paint);
            canvas.Restore();
            _paint.SetShader(null);

            if (_state == ConnectionState.Connected)
            {
                _paint.SetStyle(Paint.Style.Stroke);
                for (var i = 0; i < 3; i++)
                {
                    var p = ((_phase * 0.25f) + i / 3f) % 1f;
                    _paint.Color = Color.Argb((int)((1f - p) * 140), c1.R, c1.G, c1.B);
                    _paint.StrokeWidth = 4f * (1f - p) + 1f;
                    canvas.DrawCircle(cx, cy, br * (1.02f + p * 1.05f), _paint);
                }
            }

            _paint.SetStyle(Paint.Style.Stroke);
            _paint.StrokeCap = Paint.Cap.Round;
            DrawArc(canvas, cx, cy, br * 1.26f, _phase * 55f, 128f, c1, 200, 7f);
            DrawArc(canvas, cx, cy, br * 1.42f, -_phase * 42f, 96f, c2, 165, 5f);
            DrawArc(canvas, cx, cy, br * 1.58f, _phase * 28f, 68f, c1, 120, 4f);

            if (_state is ConnectionState.Connected or ConnectionState.Connecting or ConnectionState.Reconnecting)
            {
                _paint.SetStyle(Paint.Style.Fill);
                for (var i = 0; i < _pAngle.Length; i++)
                {
                    var ang = _pAngle[i] + _phase * _pSpeed[i];
                    var d = br * 2.05f * _pDist[i];
                    var px = cx + (float)Math.Cos(ang) * d;
                    var py = cy + (float)Math.Sin(ang) * d;
                    _paint.Color = Color.Argb(180, c1.R, c1.G, c1.B);
                    canvas.DrawCircle(px, py, 6f, _paint);
                }
            }

            _paint.SetStyle(Paint.Style.Fill);
            _paint.SetShader(_sphereShader);
            canvas.DrawCircle(cx, cy, br, _paint);
            _paint.SetShader(_specShader);
            canvas.DrawCircle(cx, cy, br * 0.94f, _paint);
            _paint.SetShader(null);

            _paint.Color = Color.White;
            _paint.TextAlign = Paint.Align.Center;
            _paint.TextSize = br * 0.75f;
            var y = cy - (_paint.Descent() + _paint.Ascent()) * 0.5f;
            canvas.DrawText(glyph, cx, y, _paint);
        }

        private void DrawArc(Canvas canvas, float cx, float cy, float r, float startDeg, float sweepDeg, Color c, int alpha, float stroke)
        {
            _paint.Color = Color.Argb(alpha, c.R, c.G, c.B);
            _paint.StrokeWidth = stroke;
            canvas.DrawArc(cx - r, cy - r, cx + r, cy + r, startDeg, sweepDeg, false, _paint);
        }
    }

    private sealed class AndroidServiceBridge : IAndroidVpnBridge, IDisposable
    {
        private const string ServiceClass = "org.saturn.ui.android.SaturnVpnService";
        private const string ActionStart = "org.saturn.ui.android.START";
        private const string ActionStop = "org.saturn.ui.android.STOP";
        private const string StateAction = "org.saturn.ui.android.VPN_STATE";
        private const string StatePermission = "org.saturn.ui.android.permission.VPN_STATE";
        private const string ExtraConfigJson = "config_json";
        private const string ExtraState = "state";
        private const string ExtraError = "error";

        private readonly Context _context;
        private readonly BroadcastReceiver _receiver;
        private readonly object _sync = new();
        private readonly Java.Lang.Reflect.Method? _statsCsvMethod;
        private readonly Java.Lang.Reflect.Method? _stateSummaryMethod;
        private readonly Java.Lang.Reflect.Method? _clearPersistedMethod;
        private TaskCompletionSource<bool>? _startTcs;
        private TaskCompletionSource<bool>? _stopTcs;
        private string? _attachProfileId;
        private bool _stopping;
        private bool _connected;
        private bool _disposed;

        public event Action<VpnSessionState, string?>? TunnelStateChanged;

        public AndroidServiceBridge(Context context)
        {
            _context = context;
            try
            {
                var serviceCls = Java.Lang.Class.ForName(ServiceClass);
                _statsCsvMethod = serviceCls?.GetMethod("getCurrentStatsCsv");
                _stateSummaryMethod = serviceCls?.GetMethod("getCurrentStateSummary");
                _clearPersistedMethod = serviceCls?.GetMethod("clearPersistedConfig", Java.Lang.Class.FromType(typeof(Context)));
            }
            catch (Exception ex)
            {
                AppLog.Debug("vpn", "Failed to reflect SaturnVpnService helpers: " + ex.Message);
            }

            _receiver = new StateReceiver(this);
            var filter = new IntentFilter(StateAction);
            if (OperatingSystem.IsAndroidVersionAtLeast(33))
                _context.RegisterReceiver(_receiver, filter, StatePermission, null, ReceiverFlags.NotExported);
            else
                _context.RegisterReceiver(_receiver, filter, StatePermission, null);
        }

        public void PrepareAttachForProfile(string profileId)
        {
            lock (_sync) _attachProfileId = profileId;
        }

        public void ClearAttachProfile()
        {
            lock (_sync) _attachProfileId = null;
        }

        public void ClearPersistedAlwaysOnConfig()
        {
            try { _clearPersistedMethod?.Invoke(null, _context); } catch { /* ignore */ }
        }

        public (int State, string ProfileId, string? Error) QueryServiceState()
        {
            try
            {
                var raw = _stateSummaryMethod?.Invoke(null)?.ToString();
                if (string.IsNullOrEmpty(raw)) return (0, "", null);
                var parts = raw.Split('|', 3);
                var state = parts.Length > 0 && int.TryParse(parts[0], out var s) ? s : 0;
                var pid = parts.Length > 1 ? parts[1] : "";
                var err = parts.Length > 2 && !string.IsNullOrEmpty(parts[2]) ? parts[2] : null;
                return (state, pid, err);
            }
            catch
            {
                return (0, "", null);
            }
        }

        public void SyncExternalTerminalState(int nativeState, string? error)
        {
            bool stopping;
            lock (_sync) { stopping = _stopping; }
            if (!stopping) OnStateBroadcast(nativeState, error);
        }

        public async Task StartTunnelAsync(AndroidTunnelConfig config, CancellationToken cancellationToken)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            bool alreadyRunningSameProfile = false;
            int currentServiceState = 0;
            lock (_sync)
            {
                _startTcs = tcs;
                _stopping = false;
                _connected = false;
                if (!string.IsNullOrEmpty(_attachProfileId) &&
                    string.Equals(_attachProfileId, config.ProfileId, StringComparison.OrdinalIgnoreCase))
                {
                    var svc = QueryServiceState();
                    if (svc.State is 1 or 2 or 3 &&
                        (string.IsNullOrEmpty(svc.ProfileId) ||
                         string.Equals(svc.ProfileId, config.ProfileId, StringComparison.OrdinalIgnoreCase)))
                    {
                        alreadyRunningSameProfile = true;
                        currentServiceState = svc.State;
                    }
                }
                _attachProfileId = null;
            }

            if (alreadyRunningSameProfile)
            {
                if (currentServiceState == 2)
                {
                    lock (_sync) { _connected = true; }
                    tcs.TrySetResult(true);
                }
            }
            else
            {
                var intent = new Intent()
                    .SetClassName(_context.PackageName!, ServiceClass)
                    .SetAction(ActionStart)
                    .PutExtra(ExtraConfigJson, config.ToJson());
                if (OperatingSystem.IsAndroidVersionAtLeast(26))
                    _context.StartForegroundService(intent);
                else
                    _context.StartService(intent);
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            try
            {
                await tcs.Task.WaitAsync(timeout.Token);
            }
            catch (System.OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                await StopTunnelAsync(TimeSpan.FromSeconds(3));
                throw new TimeoutException("The VPN tunnel did not connect within 45 seconds.");
            }
        }

        public async Task StopTunnelAsync(TimeSpan timeout)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_sync)
            {
                _stopping = true;
                _stopTcs = tcs;
            }
            var intent = new Intent()
                .SetClassName(_context.PackageName!, ServiceClass)
                .SetAction(ActionStop);
            try { _context.StartService(intent); } catch { /* ignore */ }
            try
            {
                await tcs.Task.WaitAsync(timeout);
            }
            catch (TimeoutException) { }
            catch (System.OperationCanceledException) { }
            lock (_sync) { _stopTcs = null; }
        }

        private void OnStateBroadcast(int nativeState, string? error)
        {
            TaskCompletionSource<bool>? startTcs;
            TaskCompletionSource<bool>? stopTcs;
            VpnSessionState state;
            lock (_sync)
            {
                state = nativeState switch
                {
                    1 => VpnSessionState.Connecting,
                    2 => VpnSessionState.Connected,
                    3 => VpnSessionState.Recovering,
                    4 => VpnSessionState.Failed,
                    0 when _stopping => VpnSessionState.Stopped,
                    0 when !string.IsNullOrWhiteSpace(error) => VpnSessionState.Failed,
                    0 when _connected => VpnSessionState.Stopped,
                    0 => VpnSessionState.Failed,
                    _ => VpnSessionState.Connecting,
                };
                if (state == VpnSessionState.Connected) _connected = true;
                else if (state is VpnSessionState.Stopped or VpnSessionState.Failed) _connected = false;
                startTcs = _startTcs;
                stopTcs = _stopTcs;
            }

            if (state == VpnSessionState.Connected)
                startTcs?.TrySetResult(true);
            else if (state == VpnSessionState.Failed)
                startTcs?.TrySetException(new InvalidOperationException(error ?? "The VPN connection failed."));
            else if (state == VpnSessionState.Stopped)
            {
                startTcs?.TrySetException(new InvalidOperationException(error ?? "The VPN service stopped before connecting."));
                stopTcs?.TrySetResult(true);
            }
            TunnelStateChanged?.Invoke(state, error);
        }

        public VpnTrafficCounters ReadCounters()
        {
            bool connected;
            lock (_sync) { connected = _connected; }
            if (!connected) return new VpnTrafficCounters();
            try
            {
                var csv = _statsCsvMethod?.Invoke(null)?.ToString();
                if (string.IsNullOrWhiteSpace(csv)) return new VpnTrafficCounters();
                var parts = csv.Split(',');
                if (parts.Length < 6) return new VpnTrafficCounters();
                long.TryParse(parts[0], out var bytesUp);
                long.TryParse(parts[1], out var bytesDown);
                int.TryParse(parts[2], out var activeStreams);
                int.TryParse(parts[3], out var rttMs);
                int.TryParse(parts[5], out var transportCode);
                return new VpnTrafficCounters
                {
                    BytesUp = Math.Max(0, bytesUp),
                    BytesDown = Math.Max(0, bytesDown),
                    ActiveConnections = Math.Max(0, activeStreams),
                    RttMs = Math.Max(0, rttMs),
                    ActiveTransport = transportCode switch { 1 => "quic", 2 => "tcp", _ => "" },
                };
            }
            catch
            {
                return new VpnTrafficCounters();
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
            }
            try { _context.UnregisterReceiver(_receiver); } catch { /* ignore */ }
            _receiver.Dispose();
        }

        private sealed class StateReceiver(AndroidServiceBridge owner) : BroadcastReceiver
        {
            public override void OnReceive(Context? context, Intent? intent)
            {
                if (intent == null) return;
                owner.OnStateBroadcast(intent.GetIntExtra(ExtraState, -1), intent.GetStringExtra(ExtraError));
            }
        }
    }

    private sealed class AndroidUiDispatcher(Activity activity) : IUiDispatcher
    {
        public bool IsOnUiThread => Looper.MainLooper == Looper.MyLooper();
        public void Post(Action action) => activity.RunOnUiThread(action);
        public Task InvokeAsync(Action action)
        {
            var tcs = new TaskCompletionSource();
            activity.RunOnUiThread(() => { action(); tcs.SetResult(); });
            return tcs.Task;
        }
    }

    private sealed class AndroidClipboardService(Context context) : IClipboardService
    {
        public Task<string?> GetTextAsync()
        {
            var cm = (ClipboardManager?)context.GetSystemService(ClipboardService);
            return Task.FromResult(cm?.PrimaryClip?.GetItemAt(0)?.Text);
        }

        public Task SetTextAsync(string text)
        {
            var cm = (ClipboardManager?)context.GetSystemService(ClipboardService);
            if (cm != null) cm.PrimaryClip = ClipData.NewPlainText("Saturn", text);
            return Task.CompletedTask;
        }
    }

    private sealed class AndroidSimpleDialogService(Activity activity) : IDialogService
    {
        private readonly object _confirmLock = new();
        private (string Title, bool Result)? _nextConfirm;

        public void SetNextConfirmResult(string title, bool result)
        {
            lock (_confirmLock) _nextConfirm = (title, result);
        }

        public void ClearNextConfirmResult()
        {
            lock (_confirmLock) _nextConfirm = null;
        }

        public bool Confirm(string title, string message, string primary = "OK", bool danger = false)
        {
            lock (_confirmLock)
            {
                if (_nextConfirm is { } queued && string.Equals(queued.Title, title, StringComparison.Ordinal))
                {
                    _nextConfirm = null;
                    return queued.Result;
                }
            }

            if (Looper.MainLooper != Looper.MyLooper())
            {
                using var done = new ManualResetEventSlim(false);
                var result = false;
                activity.RunOnUiThread(() =>
                {
                    var dialog = new AlertDialog.Builder(activity)!
                        .SetTitle(title)!
                        .SetMessage(message)!
                        .SetPositiveButton(primary, (_, _) => { result = true; done.Set(); })!
                        .SetNegativeButton("Cancel", (_, _) => { result = false; done.Set(); })!
                        .Create()!;
                    dialog.CancelEvent += (_, _) => { result = false; done.Set(); };
                    dialog.Show();
                });
                done.Wait(TimeSpan.FromMinutes(2));
                return result;
            }

            AppLog.Warn("ui", $"Synchronous confirm dialog skipped on Android UI thread: {title} — {message}");
            return false;
        }

        public void Info(string title, string message) =>
            activity.RunOnUiThread(() => Toast.MakeText(activity, message, ToastLength.Short)?.Show());
        public Profile? EditProfile(Profile? existing, string title = "") => existing?.Clone();
        public ImportResult? ImportConfig(string initialText = "", bool subscriptionMode = false) => null;
        public RoutingRule? EditRule(RoutingRule? existing) => existing?.Clone();
        public string? OpenFile(string title, IReadOnlyList<FilePickerFilter> filters) => null;
        public string? SaveFile(string title, IReadOnlyList<FilePickerFilter> filters, string suggestedFileName) => null;
    }

    private sealed class AndroidLifecycle(Activity activity) : IAppLifecycle
    {
        public string Version
        {
            get
            {
                try
                {
                    var pkg = activity.PackageManager?.GetPackageInfo(activity.PackageName!, 0);
                    return pkg?.VersionName ?? "2.0.1";
                }
                catch { return "2.0.1"; }
            }
        }
        public string PlatformName => "Android";
        public void Shutdown() => activity.FinishAffinity();
    }
}
