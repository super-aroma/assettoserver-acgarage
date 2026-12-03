using AssettoServer.Server.Configuration;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AssettoServer.Server.Navi;

/// <summary>
/// ACGarage (Navi radio relay): which addresses the relay may fetch. http and https only, no host of the deny
/// list, and (unless the owner allows it for the owner's own stations) only public addresses: no loopback,
/// private, shared (CGN), link-local, multicast, reserved or documentation ranges, and none of this server's own
/// addresses. The address is checked as it is connected to, so a name can't resolve to one thing for the check and
/// another for the connection.
/// </summary>
public sealed class NaviRadioAddressPolicy
{
    private readonly Regex[] _deny;
    private readonly Func<IEnumerable<IPAddress>> _ownAddresses;

    /// <param name="allowLocal">The owner's stations with RadioRelayLocalStations: any address</param>
    public NaviRadioAddressPolicy(IEnumerable<string> denyHosts, bool allowLocal, Func<IEnumerable<IPAddress>>? ownAddresses = null)
    {
        // NHK and radiko whatever the owner's list says: their terms don't allow relaying
        _deny = NaviParams.BuiltInRelayDenyHosts.Concat(denyHosts).Where(h => !string.IsNullOrWhiteSpace(h)).Select(DenyPattern).ToArray();
        AllowLocal = allowLocal;
        _ownAddresses = ownAddresses ?? (() => []);
    }

    public bool AllowLocal { get; }
    /// <summary>For tests: an address treated as public (the test servers are on loopback)</summary>
    internal Func<IPAddress, bool>? TreatAsPublic { get; init; }

    /// <summary>"example.com": the host and every host under it; "*.example.com": the same; with * elsewhere a pattern of the whole host</summary>
    private static Regex DenyPattern(string entry)
    {
        string e = entry.Trim().TrimEnd('.').ToLowerInvariant();
        if (e.StartsWith("*.", StringComparison.Ordinal) && !e[2..].Contains('*')) e = e[2..];
        string pattern = e.Contains('*')
            ? "^" + Regex.Escape(e).Replace("\\*", ".*") + "$"
            : "^(.*\\.)?" + Regex.Escape(e) + "$";
        return new Regex(pattern, RegexOptions.CultureInvariant | RegexOptions.Compiled);
    }

    public bool IsDenied(string host)
    {
        string h = host.Trim().TrimEnd('.').ToLowerInvariant();
        return _deny.Any(r => r.IsMatch(h));
    }

    /// <summary>Null when the address may be fetched as far as its text tells, else why not</summary>
    public NaviRadioException? Check(Uri uri)
    {
        if (!uri.IsAbsoluteUri || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return new NaviRadioException(NaviRadioProblem.Denied, "only http and https addresses are relayed");
        if (IsDenied(uri.IdnHost)) return new NaviRadioException(NaviRadioProblem.Denied, $"host {uri.IdnHost} is on the relay's deny list (RadioRelayDenyHosts)");
        return null;
    }

    public bool Allows(IPAddress address)
    {
        if (AllowLocal) return true;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (TreatAsPublic?.Invoke(address) == true) return true;
        if (!IsPublic(address)) return false;
        foreach (var own in _ownAddresses())
        {
            if (own.Equals(address) || (own.IsIPv4MappedToIPv6 && own.MapToIPv4().Equals(address))) return false;
        }

        return true;
    }

    /// <summary>A public unicast address: anything else could reach the server's own machine or its network</summary>
    public static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        Span<byte> b = stackalloc byte[16];
        if (!address.TryWriteBytes(b, out int length)) return false;
        if (length == 4) return IsPublicV4(b[..4]);

        // IPv6
        if (b[..15].IndexOfAnyExcept((byte)0) < 0) return false; // :: and ::1
        if (b[0] == 0xFF) return false; // multicast
        if (b[0] == 0xFE && (b[1] & 0xC0) is 0x80 or 0xC0) return false; // link-local, site-local
        if ((b[0] & 0xFE) == 0xFC) return false; // unique local
        if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0D && b[3] == 0xB8) return false; // documentation
        if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x00 && b[3] == 0x00) return false; // Teredo
        if (b[0] == 0x01 && b[1] == 0x00 && b[2..8].IndexOfAnyExcept((byte)0) < 0) return false; // discard
        if (b[..10].IndexOfAnyExcept((byte)0) < 0) return false; // IPv4-compatible and other ::/80 forms
        if (b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xFF && b[3] == 0x9B) return IsPublicV4(b[12..16]); // NAT64
        if (b[0] == 0x20 && b[1] == 0x02) return IsPublicV4(b[2..6]); // 6to4
        return (b[0] & 0xE0) == 0x20; // global unicast 2000::/3
    }

    private static bool IsPublicV4(ReadOnlySpan<byte> a) => !(
        a[0] == 0 || a[0] == 10 || a[0] == 127 || a[0] >= 224 // this network, private, loopback, multicast and reserved
        || (a[0] == 100 && (a[1] & 0xC0) == 64) // shared address space (carrier-grade NAT)
        || (a[0] == 169 && a[1] == 254) // link-local
        || (a[0] == 172 && (a[1] & 0xF0) == 16) // private
        || (a[0] == 192 && a[1] == 168) // private
        || (a[0] == 192 && a[1] == 0 && a[2] is 0 or 2) // protocol assignments, documentation
        || (a[0] == 198 && (a[1] & 0xFE) == 18) // benchmarking
        || (a[0] == 198 && a[1] == 51 && a[2] == 100) // documentation
        || (a[0] == 203 && a[1] == 0 && a[2] == 113)); // documentation

    /// <summary>The addresses of this machine's network interfaces</summary>
    public static IEnumerable<IPAddress> InterfaceAddresses()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces().SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address).ToList();
        }
        catch (Exception)
        {
            return [];
        }
    }
}

/// <summary>A resource as the relay fetched it</summary>
public sealed record NaviRadioBody(byte[] Bytes, Uri Address);

/// <summary>
/// ACGarage (Navi radio relay): GETs for the relay with the rules of a <see cref="NaviRadioAddressPolicy"/>: no proxy,
/// redirects followed by hand (a few, each one checked again), a size limit and a time limit for each resource.
/// </summary>
public sealed class NaviRadioFetcher : IDisposable
{
    public const int MaxRedirects = 5;

    private readonly HttpClient _http;

    public NaviRadioFetcher(NaviRadioAddressPolicy policy)
    {
        Policy = policy;
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            // A proxy would be checked instead of the station
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
            MaxResponseHeadersLength = 64,
            ConnectCallback = ConnectAsync
        };
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("AssettoServer-NaviRadio", "1.0"));
    }

    public NaviRadioAddressPolicy Policy { get; }

    private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken token)
    {
        string host = context.DnsEndPoint.Host;
        IPAddress[] addresses = IPAddress.TryParse(host.Trim('[', ']'), out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, token);
        if (addresses.Length == 0) throw new NaviRadioException(NaviRadioProblem.Upstream, $"{host} has no address");
        // All of them: a name that also points inside is refused as a whole
        if (!addresses.All(Policy.Allows)) throw new NaviRadioException(NaviRadioProblem.PrivateAddress, $"{host} is a local, private or this server's own address");

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, token);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The resource at <paramref name="uri"/>, at most <paramref name="maxBytes"/> long, within <paramref name="timeout"/>.
    /// Failures are <see cref="NaviRadioException"/>s without the whole address.
    /// </summary>
    public async Task<NaviRadioBody> GetAsync(Uri uri, long maxBytes, TimeSpan timeout, HlsRange? range, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        try
        {
            for (int hop = 0; ; hop++)
            {
                if (Policy.Check(uri) is { } refused) throw refused;
                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                if (range is { } r) request.Headers.Range = new RangeHeaderValue(r.Offset, r.Offset + r.Length - 1);
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                int status = (int)response.StatusCode;
                if (status is 301 or 302 or 303 or 307 or 308)
                {
                    if (hop >= MaxRedirects) throw new NaviRadioException(NaviRadioProblem.Upstream, $"more than {MaxRedirects} redirects at {uri.IdnHost}");
                    if (response.Headers.Location is not { } location) throw new NaviRadioException(NaviRadioProblem.Upstream, $"a redirect without an address at {uri.IdnHost}");
                    uri = location.IsAbsoluteUri ? location : new Uri(uri, location);
                    continue;
                }

                if (!response.IsSuccessStatusCode) throw new NaviRadioException(NaviRadioProblem.Upstream, $"HTTP {status} from {uri.IdnHost}");
                if (response.Content.Headers.ContentLength is { } announced && announced > maxBytes)
                    throw new NaviRadioException(NaviRadioProblem.TooLarge, $"{announced} bytes from {uri.IdnHost}, more than the limit of {maxBytes}");

                await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
                var buffer = new ArrayBufferWriter<byte>((int)Math.Min(maxBytes, response.Content.Headers.ContentLength ?? 64 * 1024) + 1);
                while (true)
                {
                    var memory = buffer.GetMemory(16 * 1024);
                    int read = await stream.ReadAsync(memory, deadline.Token);
                    if (read == 0) break;
                    buffer.Advance(read);
                    if (buffer.WrittenCount > maxBytes) throw new NaviRadioException(NaviRadioProblem.TooLarge, $"more than {maxBytes} bytes from {uri.IdnHost}");
                }

                // A server that ignores the range sends the whole resource
                byte[] bytes = buffer.WrittenSpan.ToArray();
                if (range is { } whole && status == 200 && bytes.Length >= whole.Offset + whole.Length) bytes = bytes.AsSpan((int)whole.Offset, (int)whole.Length).ToArray();
                return new NaviRadioBody(bytes, uri);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new NaviRadioException(NaviRadioProblem.Upstream, $"no answer from {uri.IdnHost} within {timeout.TotalSeconds:0} s");
        }
        catch (HttpRequestException ex)
        {
            if (Find<NaviRadioException>(ex) is { } inner) throw inner;
            throw new NaviRadioException(NaviRadioProblem.Upstream, $"{uri.IdnHost}: {ex.Message}", ex);
        }
    }

    private static T? Find<T>(Exception? ex) where T : Exception
    {
        for (; ex != null; ex = ex.InnerException)
            if (ex is T found)
                return found;
        return null;
    }

    public void Dispose() => _http.Dispose();
}
