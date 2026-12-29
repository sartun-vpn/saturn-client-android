using System.Security.Cryptography;
using Saturn.AppLogic;
using Saturn.Core.Crypto;
using Saturn.Core.Models;
using Saturn.Core.Platform;
using Saturn.Core.Routing;
using Saturn.Core.State;
using Saturn.Core.Toml;
using Saturn.Platform.Android;
using Saturn.Presentation.Services;
using Saturn.Presentation.ViewModels;
using Xunit;

namespace Saturn.Android.Tests;

public class AndroidPlatformTests
{
    private sealed class FakeAndroidVpnBridge : IAndroidVpnBridge
    {
        public AndroidTunnelConfig? LastConfig { get; private set; }
        public bool Stopped { get; private set; }
        public bool EmitStoppedOnStop { get; set; } = true;
        public Exception? StartFailure { get; set; }
        public VpnTrafficCounters Counters { get; set; } = new() { BytesDown = 2048, BytesUp = 1024 };

        public event Action<VpnSessionState, string?>? TunnelStateChanged;

        public Task StartTunnelAsync(AndroidTunnelConfig config, CancellationToken cancellationToken)
        {
            LastConfig = config;
            if (StartFailure != null)
            {
                TunnelStateChanged?.Invoke(VpnSessionState.Failed, StartFailure.Message);
                return Task.FromException(StartFailure);
            }
            TunnelStateChanged?.Invoke(VpnSessionState.Connected, null);
            return Task.CompletedTask;
        }

        public Task StopTunnelAsync(TimeSpan timeout)
        {
            Stopped = true;
            if (EmitStoppedOnStop)
                TunnelStateChanged?.Invoke(VpnSessionState.Stopped, null);
            return Task.CompletedTask;
        }

        public void EmitState(VpnSessionState state, string? error = null) =>
            TunnelStateChanged?.Invoke(state, error);

        public VpnTrafficCounters ReadCounters() => Counters;
    }

    private sealed class FailingKeystoreBridge : IAndroidKeystoreBridge
    {
        public byte[] GetOrCreateMasterKey(string alias) =>
            throw new InvalidOperationException("Keystore unavailable");
    }

    private sealed class FixedKeystoreBridge(byte[] key) : IAndroidKeystoreBridge
    {
        public byte[] GetOrCreateMasterKey(string alias) => key;
    }

    private sealed class TestDialogService : IDialogService
    {
        public Profile? EditProfile(Profile? existing, string title = "") => null;
        public ImportResult? ImportConfig(string initialText = "", bool subscriptionMode = false) => null;
        public RoutingRule? EditRule(RoutingRule? existing) => null;
        public bool Confirm(string title, string message, string primary = "OK", bool danger = false) => true;
        public void Info(string title, string message) { }
        public string? OpenFile(string title, IReadOnlyList<FilePickerFilter> filters) => null;
        public string? SaveFile(string title, IReadOnlyList<FilePickerFilter> filters, string suggestedFileName) => null;
    }

    private sealed class TestAppLifecycle(string version, string platformName) : IAppLifecycle
    {
        public string Version => version;
        public string PlatformName => platformName;
        public void Shutdown() { }
    }

    [Fact]
    public void AndroidSecretProtector_RoundTripsAesGcmAndReadsLegacyPlain1()
    {
        var protector = new AndroidSecretProtector();
        var encrypted = protector.Protect("android-vpn-secret");
        Assert.StartsWith(AndroidSecretProtector.Prefix, encrypted);
        Assert.DoesNotContain("android-vpn-secret", encrypted);
        Assert.Equal("android-vpn-secret", protector.Unprotect(encrypted));

        var legacy = "plain1:" + Convert.ToBase64String("legacy-secret"u8.ToArray());
        Assert.Equal("legacy-secret", protector.Unprotect(legacy));
    }

    [Fact]
    public void AndroidSecretProtector_FailsClosedOnKeystoreOrCiphertextErrors()
    {
        var failing = new AndroidSecretProtector(new FailingKeystoreBridge());
        Assert.Throws<CryptographicException>(() => failing.Protect("secret"));
        Assert.Throws<CryptographicException>(() => failing.Unprotect("and1:" + Convert.ToBase64String(new byte[40])));

        var keyA = RandomNumberGenerator.GetBytes(32);
        var keyB = RandomNumberGenerator.GetBytes(32);
        var protectorA = new AndroidSecretProtector(new FixedKeystoreBridge(keyA));
        var protectorB = new AndroidSecretProtector(new FixedKeystoreBridge(keyB));

        var sealedSecret = protectorA.Protect("device-private-key");
        Assert.StartsWith(AndroidSecretProtector.Prefix, sealedSecret);
        Assert.ThrowsAny<CryptographicException>(() => protectorB.Unprotect(sealedSecret));
        Assert.Throws<CryptographicException>(() => protectorA.Unprotect("and1:AAAA"));
        Assert.Throws<CryptographicException>(() => protectorA.Unprotect("unknown-prefix"));
    }

    [Fact]
    public async Task AndroidVpnBackend_CompilesRoutingExclusionsAndDrivesLifecycle()
    {
        var bridge = new FakeAndroidVpnBridge();
        var backend = new AndroidVpnBackend(bridge);
        Assert.False(backend.SupportsProxyMode);
        var (priv, _) = Ed25519.GenerateKeyPair();
        var request = new VpnSessionRequest
        {
            Profile = new Profile
            {
                Name = "Amsterdam",
                Endpoint = new EndpointConfig
                {
                    CustomSni = "nl.example.com",
                    Addresses = ["203.0.113.10:443"],
                    DevicePrivateKey = priv,
                    PinSha256 = new string('a', 64),
                },
            },
            Settings = new AppSettings { Mode = ConnectionMode.Tun, TunMtu = 1400 },
            Mode = ConnectionMode.Tun,
            Rules =
            [
                new RoutingRule { Name = "Direct example", Target = RuleTargetType.DomainSuffix, Value = "example.org", Action = RuleAction.Direct, Enabled = true },
                new RoutingRule { Name = "Direct CIDR", Target = RuleTargetType.IpCidr, Value = "198.51.100.0/24", Action = RuleAction.Direct, Enabled = true },
            ],
            Routing = new RoutingSettings { FinalAction = RuleAction.Proxy },
        };

        await using var session = backend.CreateSession(request);
        var observedStates = new List<VpnSessionState>();
        session.StateChanged += observedStates.Add;

        await session.StartAsync();

        Assert.Equal(VpnSessionState.Connected, session.State);
        Assert.NotNull(bridge.LastConfig);
        Assert.Equal("general", bridge.LastConfig!.VpnMode);
        Assert.Contains("example.org", bridge.LastConfig.Exclusions);
        Assert.Contains("198.51.100.0/24", bridge.LastConfig.Exclusions);
        Assert.Contains("198.51.100.0/24", bridge.LastConfig.ExcludedRoutes);
        Assert.DoesNotContain("198.51.100.0/24", bridge.LastConfig.IncludedRoutes);
        Assert.DoesNotContain("0.0.0.0/0", bridge.LastConfig.IncludedRoutes);
        Assert.Equal(1400, bridge.LastConfig.Mtu);
        Assert.True(bridge.LastConfig.AllowIpv6);
        Assert.Contains("[listener.tun]", bridge.LastConfig.Toml);
        Assert.Contains("sni = \"nl.example.com\"", bridge.LastConfig.Toml);
        Assert.Contains("addresses = [\"203.0.113.10:443\"]", bridge.LastConfig.Toml);
        Assert.Contains("mtu = 1400", bridge.LastConfig.Toml);
        Assert.NotEmpty(bridge.LastConfig.IncludedRoutes);
        Assert.Contains("\"stealth\":true", bridge.LastConfig.ConfigJson);
        Assert.Equal(2048, session.Traffic.BytesDown);

        bridge.EmitState(VpnSessionState.Recovering);
        Assert.Equal(VpnSessionState.Recovering, session.State);

        await session.StopAsync();
        Assert.True(bridge.Stopped);
        Assert.Equal(VpnSessionState.Stopped, session.State);
        Assert.Equal(1, observedStates.Count(s => s == VpnSessionState.Stopped));
    }

    [Fact]
    public async Task AndroidVpnBackend_HandlesIpv6DisableAndSilentStopAndStartFailure()
    {
        var bridge = new FakeAndroidVpnBridge { EmitStoppedOnStop = false };
        var backend = new AndroidVpnBackend(bridge);
        var (priv, _) = Ed25519.GenerateKeyPair();
        var request = new VpnSessionRequest
        {
            Profile = new Profile
            {
                Name = "Tokyo",
                Endpoint = new EndpointConfig
                {
                    CustomSni = "jp.example.com",
                    Addresses = ["203.0.113.20:443"],
                    DevicePrivateKey = priv,
                    HasIpv6 = false,
                },
            },
            Settings = new AppSettings { Mode = ConnectionMode.Tun, TunAllowIpv6 = true },
            Mode = ConnectionMode.Tun,
            Rules = [],
            Routing = new RoutingSettings { FinalAction = RuleAction.Proxy },
        };

        await using var session = backend.CreateSession(request);
        var stoppedEvents = 0;
        session.StateChanged += s => { if (s == VpnSessionState.Stopped) stoppedEvents++; };
        await session.StartAsync();
        Assert.False(bridge.LastConfig!.AllowIpv6);
        Assert.DoesNotContain(bridge.LastConfig.IncludedRoutes, r => r.Contains(':'));
        Assert.DoesNotContain(bridge.LastConfig.ExcludedRoutes, r => r.Contains(':'));

        await session.StopAsync();
        Assert.Equal(VpnSessionState.Stopped, session.State);
        Assert.Equal(1, stoppedEvents);

        var failingBridge = new FakeAndroidVpnBridge { StartFailure = new InvalidOperationException("dial failed") };
        var failingSession = new AndroidVpnBackend(failingBridge).CreateSession(request);
        await Assert.ThrowsAsync<VpnSessionException>(() => failingSession.StartAsync());
        Assert.Equal(VpnSessionState.Failed, failingSession.State);
        Assert.Contains("dial failed", failingSession.LastError);
        await failingSession.DisposeAsync();
    }

    [Fact]
    public void AndroidAdapters_ReportMobileCapabilities()
    {
        Assert.False(new AndroidPrivilegeService().IsElevationSupported);
        Assert.False(new AndroidStartupService().IsSupported);
        Assert.True(new AndroidProtocolService().IsSupported);

        var fallbackPaths = AndroidAppPaths.Create("");
        Assert.Contains("SaturnAndroid", fallbackPaths.Root);

        var engine = new AndroidEmbeddedEngineManager("1.0.0").Find();
        Assert.NotNull(engine);
        Assert.True(engine!.IsBundled);
        Assert.Equal("libsaturn_android.so", new AndroidEmbeddedEngineManager().ExecutableFileName);

        var meter = new AndroidTrafficMeter(() => (500, 300));
        Assert.Equal(new AdapterCounters(500, 300), meter.Read("tun0"));
    }

    [Fact]
    public void AndroidMainViewModel_SupportsSettingsPropertiesAndDispose()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "saturn-android-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = AndroidAppPaths.Create(tempRoot);
            paths.EnsureRoot();
            var state = new AppState(paths, new AndroidSecretProtector());
            var bridge = new FakeAndroidVpnBridge();
            var backend = new AndroidVpnBackend(bridge);
            var dispatcher = new ImmediateUiDispatcher();
            var connection = new ConnectionController(state, backend, paths,
                new UnsupportedSystemProxy(), new AndroidPrivilegeService(), new NetworkProbe(), dispatcher);
            using var main = new MainViewModel(new PresentationServices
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
                Dialogs = new TestDialogService(),
                Clipboard = NullClipboardService.Instance,
                Shell = NullShellLauncher.Instance,
                Theme = NullThemeService.Instance,
                Lifecycle = new TestAppLifecycle("2.0.0", "Android"),
            });

            main.Settings.ThemeIndex = (int)AppTheme.System;
            main.Settings.AutoReconnect = false;
            main.Settings.StealthMode = false;
            main.Settings.DefaultTransportIndex = 1;
            main.Settings.TunAllowIpv6 = false;
            main.Settings.MtuText = "1280";

            Assert.Equal(AppTheme.System, state.Settings.Theme);
            Assert.False(state.Settings.AutoReconnect);
            Assert.False(state.Settings.StealthMode);
            Assert.Equal(SaturnTransport.Quic, state.Settings.DefaultTransport);
            Assert.False(state.Settings.TunAllowIpv6);
            Assert.Equal(1280, state.Settings.TunMtu);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }
}
