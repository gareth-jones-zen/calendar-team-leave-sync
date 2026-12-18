using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;

namespace TeamLeave;

/// <summary>
/// How the delegation setting is saved (1.18.0): People First's web app saves it with a <b>PUT</b> to the record's own
/// link, and PeopleFirstClient's Api writes only with a POST (never resent, every failure classified). So a People First
/// opened to change the setting gets this HttpClient, and the PUT goes through the Api's PostAsync carrying
/// <see cref="Marker"/>: this handler takes the marker off and sends the same request as a PUT. Everything else the Api
/// does is unchanged: the same headers, the one try, and what each failure means (a 4xx refused; never sent; a 5xx, a
/// timeout or a dropped connection "may or may not have happened", never resent).
/// <para>Only <c>delegate set</c> and <c>clear</c>, and a sync with <c>[delegation] return_check</c> on, open People First
/// with it; every other run uses the Api's own client, as before. A People First opened without it refuses a PUT
/// (<see cref="PeopleFirstApi.Put"/>), so a PUT can never go out as a POST. The client is otherwise the Api's own:
/// 60 seconds, IPv4 tried first (as PeopleFirstClient's Api.CreateHttpClient, which can't be wrapped), no cookies. A
/// PutAsync in background-tools-lib's PeopleFirstClient would replace this.</para>
/// </summary>
public static class DelegationHttp
{
    /// <summary>The header that turns the Api's POST into a PUT here. Never sent to People First.</summary>
    public const string Marker = "X-Calendar-Team-Leave-Sync-Method";

    public static HttpClient Create()
    {
        var sockets = new SocketsHttpHandler
        {
            ConnectCallback = ConnectIpv4FirstAsync,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AutomaticDecompression = DecompressionMethods.All,
            UseCookies = false,
        };
        var client = new HttpClient(new MethodSwap { InnerHandler = sockets }, disposeHandler: true) { Timeout = TimeSpan.FromSeconds(60) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("background-tools-lib-peoplefirst", "0.1"));
        return client;
    }

    /// <summary>Turns a request carrying the marker into a PUT, and takes the marker off; any other request is sent as it
    /// is.</summary>
    public sealed class MethodSwap : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Swap(request);
            return base.SendAsync(request, cancellationToken);
        }

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Swap(request);
            return base.Send(request, cancellationToken);
        }

        /// <summary>The swap itself (for tests): PUT only when the request is a POST carrying exactly "PUT".</summary>
        public static void Swap(HttpRequestMessage request)
        {
            if (!request.Headers.TryGetValues(Marker, out var values))
                return;
            request.Headers.Remove(Marker);
            var method = values.SingleOrDefault();
            if (request.Method != HttpMethod.Post || method != "PUT")
                throw new InvalidOperationException($"{Marker} asked for {method ?? "nothing"} on a {request.Method}: not sent.");
            request.Method = HttpMethod.Put;
        }
    }

    /// <summary>As PeopleFirstClient's Api: each address in turn, IPv4 first, 20 seconds each (on the owner's network IPv6
    /// to some hosts goes nowhere).</summary>
    private static async ValueTask<Stream> ConnectIpv4FirstAsync(SocketsHttpConnectionContext context, CancellationToken cancel)
    {
        var endpoint = context.DnsEndPoint;
        var addresses = IPAddress.TryParse(endpoint.Host, out var literal)
            ? [literal]
            : (await Dns.GetHostAddressesAsync(endpoint.Host, cancel).ConfigureAwait(false))
                .OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1).ToArray();
        Exception? last = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                using var oneAddress = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                oneAddress.CancelAfter(TimeSpan.FromSeconds(20));
                await socket.ConnectAsync(new IPEndPoint(address, endpoint.Port), oneAddress.Token).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception error) when (error is SocketException or OperationCanceledException && !cancel.IsCancellationRequested)
            {
                socket.Dispose();
                last = error;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
        throw new HttpRequestException(HttpRequestError.ConnectionError,
            $"Couldn't connect to {endpoint.Host}:{endpoint.Port} on any of its {addresses.Length} addresses.", last);
    }
}
