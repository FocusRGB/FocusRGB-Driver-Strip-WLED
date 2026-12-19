using System.Net;
using FocusRgb.PluginSdk;
using FocusRgb.Contracts;
using Xunit;

namespace FocusRgb.Driver.Wled.Tests
{
    public sealed class DriverTests : IDisposable
    {
        private const string Desk = "mac:001122aabbcc";
        private const string Other = "mac:001122aabbdd";
        private readonly FakeHttp _network = new();
        private readonly FakeHost _host = new();
        private readonly HttpClient _http;
        private readonly List<(IPEndPoint Target, byte[] Data)> _sent = [];
        private readonly WledDriver _driver;
        private static CancellationToken Token => TestContext.Current.CancellationToken;

        public DriverTests()
        {
            _http = new HttpClient(_network);
            var discovery = new Discovery(_http, "192.168.1.1, 192.168.1.2", _network.BrowseAsync);
            _driver = new WledDriver(discovery, SendAsync);
            _driver.Connect(_host);
        }

        private async ValueTask<int> SendAsync(ReadOnlyMemory<byte> packet, IPEndPoint target, CancellationToken token)
        {
            if (_network.Slow == target.Address.ToString())
            {
                await Task.Delay(Timeout.Infinite, token);
            }
            _sent.Add((target, packet.ToArray()));
            return packet.Length;
        }

        private async Task<IReadOnlyList<DriverDevice>> StartAsync()
        {
            var init = await _driver.InitializeAsync(new InitializeParameters
            {
                ContractVersion = "1.5", Host = new() { Name = "test", Version = "1.0.0" }
            }, Token);
            Assert.Equal("driver-wled", init.PluginId);
            Assert.Equal("0.1.1", init.PluginVersion);
            Assert.Equal(["driver.devices", "driver.frames", "driver.status"], init.Capabilities.Select(c => c.Id));
            return (await _driver.ListDriverDevicesAsync(Token)).Devices;
        }

        private Task<DriverFrameResult> FrameAsync(byte[] pixels, params string[] ids) =>
            _driver.WriteDriverFrameAsync(new DriverFrameParameters
            {
                Sequence = 1,
                Devices = ids.Select(id => new DriverFrameDevice
                {
                    DeviceId = id,
                    Zones = [new DriverFrameZone { ZoneId = "main", Rgb = Convert.ToBase64String(pixels) }]
                }).ToArray()
            }, Token);

        [Fact]
        public async Task Discovery_CombinesManualAndMulticast_WhenAddressesOverlap()
        {
            _network.Multicast = ["192.168.1.1", "192.168.1.3", "8.8.8.8"];
            _network.Info["192.168.1.3"] = """{"name":"Bed","mac":"001122aabbdd","leds":{"count":1},"udpport":3000}""";
            var devices = await StartAsync();
            Assert.Equal("_wled._tcp.local.", _network.Service);
            Assert.Equal(3, _network.Probes.Count);
            Assert.Equal([Desk, Other], devices.Select(d => d.PhysicalId));
            Assert.Equal("Desk", devices[0].DisplayName);
            Assert.Equal(1, Assert.Single(devices[0].Zones).LedCount);
            await FrameAsync([1, 2, 3], Desk, Other);
            Assert.Equal([21324, 3000], _sent.Select(p => p.Target.Port));
        }

        [Fact]
        public async Task Discovery_BlocksAmbiguousOutput_WhenTwoAddressesClaimOneMac()
        {
            _network.Info["192.168.1.2"] = _network.Info["192.168.1.1"];
            Assert.False(Assert.Single(await StartAsync()).Online);
            Assert.Equal("offline", Assert.Single((await FrameAsync([0, 0, 0], Desk)).Outcomes).Outcome);
            Assert.Empty(_sent);
        }

        [Fact]
        public async Task Discovery_PreservesIdentity_WhenDeviceGoesOfflineAndMoves()
        {
            var original = Assert.Single(await StartAsync());
            await _driver.RefreshAsync(Token);
            Assert.Equal(0, _host.Changes);
            var info = _network.Info["192.168.1.1"];
            _network.Info.Clear();
            await _driver.RefreshAsync(Token);
            Assert.False(Assert.Single((await _driver.ListDriverDevicesAsync(Token)).Devices).Online);
            _network.Info["192.168.1.2"] = info;
            await _driver.RefreshAsync(Token);
            Assert.Equal(2, _host.Changes);
            var moved = Assert.Single((await _driver.ListDriverDevicesAsync(Token)).Devices);
            Assert.Equal(original.DeviceId, moved.DeviceId);
            Assert.True(moved.Online);
            await FrameAsync([0, 0, 0], Desk);
            Assert.Equal("192.168.1.2", Assert.Single(_sent).Target.Address.ToString());
        }

        [Fact]
        public async Task Discovery_ReturnsManualDevices_WhenMulticastFailsAndHttpPeerStalls()
        {
            _network.Multicast = null;
            _network.StallProbe = true;
            Assert.Equal(Desk, Assert.Single(await StartAsync().WaitAsync(TimeSpan.FromSeconds(4), Token)).DeviceId);
            Assert.True(_network.ProbeCancelled);
        }

        [Theory]
        [InlineData("invalid")]
        [InlineData("""{"mac":"bad","leds":{"count":1}}""")]
        [InlineData("""{"mac":"001122aabbdd","leds":{"count":65537}}""")]
        [InlineData("""{"mac":"001122aabbdd","leds":{"count":1},"udpport":65536}""")]
        public async Task Discovery_KeepsHealthyTarget_WhenPeerReturnsBadInfo(string invalid)
        {
            _network.Info["192.168.1.2"] = invalid;
            Assert.Equal(Desk, Assert.Single(await StartAsync()).DeviceId);
        }

        [Fact]
        public async Task Frame_UsesIndexedPacketsWithTwoSecondExpiry_WhenStripExceeds489Leds()
        {
            _network.Info["192.168.1.1"] = """{"mac":"001122aabbcc","leds":{"count":490}}""";
            await StartAsync();
            var rgb = Enumerable.Range(0, 490 * 3).Select(i => (byte)i).ToArray();
            Assert.Equal("accepted", Assert.Single((await FrameAsync(rgb, Desk)).Outcomes).Outcome);
            Assert.Equal(2, _sent.Count);
            Assert.Equal<byte>([4, 2, 0, 0, .. rgb[..1467]], _sent[0].Data);
            Assert.Equal<byte>([4, 2, 1, 233, .. rgb[1467..]], _sent[1].Data);
        }

        [Fact]
        public async Task Release_LeavesNoPendingWrites_WhenOneTargetStalls()
        {
            _network.Slow = "192.168.1.1";
            _network.Info["192.168.1.2"] = """{"mac":"001122aabbdd","leds":{"count":1}}""";
            await StartAsync();
            var frame = FrameAsync([255, 0, 0], Desk, Other);
            Assert.Equal("192.168.1.2", Assert.Single(_sent).Target.Address.ToString());
            Assert.Equal(["unavailable", "accepted"], (await frame).Outcomes.Select(o => o.Outcome));
            var release = new DriverReleaseParameters { DeviceIds = [Other] };
            Assert.Equal("released", Assert.Single((await _driver.ReleaseDriverAsync(release, Token)).Outcomes).Outcome);
            Assert.Equal("nothing-to-release", Assert.Single((await _driver.ReleaseDriverAsync(release, Token)).Outcomes).Outcome);
            await _driver.ShutdownAsync(Token);
            Assert.Single(_sent);
        }

        [Fact]
        public void LoadAddresses_ReadsManualTargets_WhenSettingsExist()
        {
            var directory = Directory.CreateTempSubdirectory();
            try
            {
                File.WriteAllText(Path.Combine(directory.FullName, "settings.json"), """{"addresses":"desk.local,10.0.0.1"}""");
                Assert.Equal("desk.local,10.0.0.1", Discovery.LoadAddresses(directory.FullName));
            }
            finally
            {
                directory.Delete(true);
            }
        }

        public void Dispose()
        {
            _driver.Dispose();
            _http.Dispose();
        }

        private sealed class FakeHost : IPluginHost
        {
            public int Changes { get; private set; }

            public Task NotifyDriverStatusChangedAsync(CancellationToken cancellationToken)
            {
                Changes++;
                return Task.CompletedTask;
            }

            public Task NotifyStatusChangedAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
            public Task LogAsync(string message, CancellationToken cancellationToken) => throw new NotSupportedException();
        }

        private sealed class FakeHttp : HttpMessageHandler
        {
            public string? Service { get; private set; }
            public string? Slow { get; set; }
            public string[]? Multicast { get; set; } = [];
            public bool StallProbe { get; set; }
            public bool ProbeCancelled { get; private set; }
            public List<Uri> Probes { get; } = [];
            public Dictionary<string, string> Info { get; } = new()
            {
                ["192.168.1.1"] = """{"name":"Desk","mac":"00:11:22:AA:BB:CC","leds":{"count":1}}"""
            };

            public Task<IEnumerable<string>> BrowseAsync(string service, CancellationToken token)
            {
                Service = service;
                return Task.FromResult<IEnumerable<string>>(Multicast ?? throw new IOException());
            }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                Assert.Equal("/json/info", request.RequestUri!.PathAndQuery);
                Probes.Add(request.RequestUri);
                if (!Info.TryGetValue(request.RequestUri.Host, out var json))
                {
                    if (StallProbe)
                    {
                        try
                        {
                            await Task.Delay(Timeout.Infinite, token);
                        }
                        finally
                        {
                            ProbeCancelled = token.IsCancellationRequested;
                        }
                    }
                    throw new HttpRequestException();
                }
                return new HttpResponseMessage { Content = new StringContent(json) };
            }
        }
    }
}
