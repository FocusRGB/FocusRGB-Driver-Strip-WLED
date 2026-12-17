using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Zeroconf;

namespace FocusRgb.Driver.Wled
{
    internal sealed record Strip(string Id, string Name, int Count, IPEndPoint? Endpoint);

    internal sealed class Discovery(HttpClient http, string addresses,
        Func<string, CancellationToken, Task<IEnumerable<string>>> browse)
    {
        public static string LoadAddresses(string? directory)
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                return "";
            }

            try
            {
                var file = new FileInfo(Path.Combine(directory, "settings.json"));
                if (file.Exists && file.Length <= 1024 * 1024)
                {
                    using var json = JsonDocument.Parse(File.ReadAllText(file.FullName));
                    return json.RootElement.GetProperty("addresses").GetString() ?? "";
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                or KeyNotFoundException or InvalidOperationException)
            {
                Console.Error.WriteLine("Cannot read manual addresses. Check WLED settings.");
            }
            return "";
        }

        public static async Task<IEnumerable<string>> BrowseAsync(string service, CancellationToken token)
        {
            var results = await ZeroconfResolver.ResolveAsync(service, TimeSpan.FromSeconds(1),
                retries: 1, cancellationToken: token);
            return results.SelectMany(host => host.IPAddresses).ToArray();
        }

        public async Task<Dictionary<string, Strip>> ScanAsync(CancellationToken token)
        {
            IEnumerable<string> discovered = [];
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(1500);
            try
            {
                discovered = await browse("_wled._tcp.local.", timeout.Token).WaitAsync(timeout.Token);
            }
            catch (Exception) when (!token.IsCancellationRequested)
            {
                // A failed multicast scan must leave manual discovery available.
                Console.Error.WriteLine("WLED multicast discovery failed.");
            }

            var hosts = addresses.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Concat(discovered).Distinct(StringComparer.OrdinalIgnoreCase).Take(64);
            var results = await Task.WhenAll(hosts.Select(host => ProbeAsync(host, token)));
            var devices = new Dictionary<string, Strip>();
            foreach (var strip in results.OfType<Strip>())
            {
                if (devices.TryGetValue(strip.Id, out var previous) && !Equals(previous.Endpoint, strip.Endpoint))
                {
                    // Different endpoints claiming one MAC cannot safely receive output.
                    devices[strip.Id] = previous with { Endpoint = null };
                    continue;
                }
                devices[strip.Id] = strip;
            }
            return devices;
        }

        private sealed record Info(string? Name, string? Mac, LedInfo? Leds, [property: JsonPropertyName("udpport")] int? Port);
        private sealed record LedInfo(int Count);

        private async Task<Strip?> ProbeAsync(string host, CancellationToken token)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(1200);
            try
            {
                if (!IPAddress.TryParse(host, out var address))
                {
                    if (Uri.CheckHostName(host) != UriHostNameType.Dns)
                    {
                        return null;
                    }
                    address = (await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, deadline.Token))
                        .FirstOrDefault(IsLan);
                }
                if (address is null || !IsLan(address))
                {
                    return null;
                }

                using var response = await http.GetAsync($"http://{address}/json/info", deadline.Token);
                response.EnsureSuccessStatusCode();
                var info = JsonSerializer.Deserialize<Info>(await response.Content.ReadAsByteArrayAsync(deadline.Token),
                    JsonSerializerOptions.Web);
                if (info?.Mac is not { Length: 12 or 17 } raw ||
                    !Regex.IsMatch(raw, @"\A(?:[0-9a-fA-F]{12}|(?:[0-9a-fA-F]{2}[:-]){5}[0-9a-fA-F]{2})\z")
                    || info.Leds?.Count is not (>= 1 and <= 65536) || info.Port is < 1 or > 65535)
                {
                    return null;
                }
                var mac = raw.Replace(":", "").Replace("-", "").ToLowerInvariant();
                if (mac is "000000000000" or "ffffffffffff")
                {
                    return null;
                }
                var name = info.Name?.Trim();
                return new Strip("mac:" + mac, name is { Length: > 0 and <= 128 } ? name : "WLED " + mac,
                    info.Leds.Count, new IPEndPoint(address, info.Port ?? 21324));
            }
            catch (Exception ex) when (ex is HttpRequestException or SocketException or JsonException
                or OperationCanceledException or ArgumentException or IOException)
            {
                token.ThrowIfCancellationRequested();
                return null;
            }
        }

        private static bool IsLan(IPAddress address) => address.GetAddressBytes() is
            [10, _, _, _] or [172, >= 16 and <= 31, _, _] or [192, 168, _, _] or [169, 254, _, _];
    }
}
