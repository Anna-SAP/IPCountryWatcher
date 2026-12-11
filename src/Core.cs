using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace IPCountryWatcher
{
    internal sealed class Snapshot
    {
        public string Ip;
        public string CountryCode;
        public string Country;
        public string Source;
        public string Error;
        public DateTime CheckedUtc;
        public bool CountryIsStale;
        public ConnectivitySnapshot Connectivity;
        public bool HasIp { get { return !String.IsNullOrEmpty(Ip); } }
        public bool HasCountry { get { return !String.IsNullOrEmpty(CountryCode); } }
    }

    internal interface ILookup
    {
        Task<Snapshot> QueryAsync(bool systemProxy, CancellationToken token);
    }

    internal interface ITransport
    {
        Task<string> GetAsync(string url, bool systemProxy, CancellationToken token);
    }

    internal sealed class RateLimitException : Exception
    {
        public readonly TimeSpan RetryAfter;
        public RateLimitException(TimeSpan retryAfter) : base("查询服务暂时限流")
        { RetryAfter = retryAfter; }
    }

    internal sealed class HttpStatusException : HttpRequestException
    {
        internal readonly int StatusCode;
        internal HttpStatusException(int statusCode) : base("查询服务返回 HTTP " + statusCode)
        { StatusCode = statusCode; }
    }

    internal interface IConnectionPool
    {
        // Closes kept-alive connections; the next request opens a fresh one on the current route.
        void Reset();
    }

    internal sealed class HttpTransport : ITransport, IConnectionPool, IDisposable
    {
        // A reused keep-alive connection costs one round trip instead of DNS+TCP+TLS; on a
        // lossy 350 ms tunnel the handshake is what times out. Reset on network/proxy changes
        // and a short client lifetime still pick up a new route, Windows proxy or DNS answer.
        internal static readonly TimeSpan ClientLifetime = TimeSpan.FromMinutes(2);
        // Callers enforce their own adaptive budgets; this only bounds a request without one.
        internal static readonly TimeSpan RequestLimit = TimeSpan.FromSeconds(8);
        private readonly object gate = new object();
        private readonly HttpClient[] clients = new HttpClient[2];
        private readonly DateTime[] created = new DateTime[2];
        private bool disposed;

        public async Task<string> GetAsync(string url, bool systemProxy, CancellationToken token)
        {
            HttpClient client = Acquire(systemProxy);
            using (var response = await client.GetAsync(url, token).ConfigureAwait(false))
            {
                if ((int)response.StatusCode == 429)
                {
                    var retry = response.Headers.RetryAfter;
                    var delay = retry != null && retry.Delta.HasValue ? retry.Delta.Value :
                        retry != null && retry.Date.HasValue ? retry.Date.Value.UtcDateTime - DateTime.UtcNow : TimeSpan.FromHours(24);
                    if (delay < TimeSpan.FromMinutes(1)) delay = TimeSpan.FromMinutes(1);
                    throw new RateLimitException(delay);
                }
                if (!response.IsSuccessStatusCode) throw new HttpStatusException((int)response.StatusCode);
                return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            }
        }

        // Requests still running on these connections were started for the previous route;
        // aborting them is intended.
        public void Reset() { Retire(false); }

        public void Dispose() { Retire(true); }

        private HttpClient Acquire(bool systemProxy)
        {
            int slot = systemProxy ? 1 : 0;
            HttpClient aged = null, client;
            lock (gate)
            {
                if (disposed) throw new ObjectDisposedException("HttpTransport");
                DateTime now = DateTime.UtcNow;
                if (clients[slot] != null && (now < created[slot] || now - created[slot] >= ClientLifetime))
                { aged = clients[slot]; clients[slot] = null; }
                if (clients[slot] == null) { clients[slot] = Create(systemProxy); created[slot] = now; }
                client = clients[slot];
            }
            // An aged client may still carry a request; RequestLimit bounds how long.
            if (aged != null)
                ConnectivityTasks.ObserveFault(Task.Delay(RequestLimit + RequestLimit).ContinueWith(t => aged.Dispose(), TaskScheduler.Default));
            return client;
        }

        private void Retire(bool final)
        {
            HttpClient[] old;
            lock (gate)
            {
                if (final) disposed = true;
                old = (HttpClient[])clients.Clone();
                Array.Clear(clients, 0, clients.Length);
            }
            foreach (HttpClient client in old) if (client != null) client.Dispose();
        }

        private static HttpClient Create(bool systemProxy)
        {
            var handler = new HttpClientHandler { UseProxy = systemProxy, AllowAutoRedirect = false };
            if (systemProxy) handler.Proxy = WebRequest.GetSystemWebProxy();
            // The client disposes the handler, which closes its own connection group.
            var client = new HttpClient(handler);
            client.Timeout = RequestLimit;
            client.MaxResponseContentBufferSize = 16384;
            client.DefaultRequestHeaders.UserAgent.ParseAdd("IPCountryWatcher/1.0");
            client.DefaultRequestHeaders.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true, NoStore = true };
            return client;
        }
    }

    // Recent successful request durations on the current path. A budget derived from them
    // keeps one lost packet on a slow tunnel from turning a slow success into a timeout,
    // while the floor keeps fast networks at the original deadline.
    internal sealed class LatencyTracker
    {
        internal const int Capacity = 20;
        private readonly object gate = new object();
        private readonly Queue<long> samples = new Queue<long>();

        internal void Record(long milliseconds)
        {
            lock (gate)
            {
                if (samples.Count >= Capacity) samples.Dequeue();
                samples.Enqueue(Math.Max(0, milliseconds));
            }
        }

        // -1 until three samples exist: one fast or slow request is not a property of the path.
        internal long Median()
        {
            long[] copy;
            lock (gate) copy = samples.ToArray();
            if (copy.Length < 3) return -1;
            Array.Sort(copy);
            return copy[copy.Length / 2];
        }

        // Room for four typical requests, never below the original deadline nor above twice it.
        internal int Budget(int minimum)
        {
            long median = Median();
            return median < 0 ? minimum : (int)Math.Max(minimum, Math.Min(2L * minimum, 4 * median));
        }
    }

    internal static class Validation
    {
        public static string PublicIp(string raw)
        {
            IPAddress address;
            string value = (raw ?? "").Trim();
            if (value.Length > 45 || !IPAddress.TryParse(value, out address) || IPAddress.IsLoopback(address))
                throw new FormatException("服务未返回有效的公网 IP");
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            byte[] b = address.GetAddressBytes();
            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                // Reject private, shared, loopback, link-local, multicast and documentation ranges.
                if (value.IndexOf('.') < 0 || value.Split('.').Length != 4 ||
                    b[0] == 0 || b[0] == 10 || b[0] == 127 || b[0] >= 224 ||
                    (b[0] == 100 && b[1] >= 64 && b[1] <= 127) ||
                    (b[0] == 169 && b[1] == 254) || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                    (b[0] == 192 && b[1] == 168) || (b[0] == 192 && b[1] == 0 && (b[2] == 0 || b[2] == 2)) ||
                    (b[0] == 198 && (b[1] == 18 || b[1] == 19)) ||
                    (b[0] == 198 && b[1] == 51 && b[2] == 100) || (b[0] == 203 && b[1] == 0 && b[2] == 113))
                    throw new FormatException("服务返回了非公网 IPv4 地址");
            }
            else if ((b[0] & 0xE0) != 0x20 || (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0D && b[3] == 0xB8))
                throw new FormatException("服务返回了非公网 IPv6 地址");
            return address.ToString();
        }

        // Plain-text services return only the address; Cloudflare's /cdn-cgi/trace returns key=value lines.
        public static string ResponseIp(string body)
        {
            foreach (string line in (body ?? "").Split('\n'))
                if (line.StartsWith("ip=", StringComparison.Ordinal)) return PublicIp(line.Substring(3));
            return PublicIp(body);
        }

        public static Snapshot CountryJson(string json, string expectedIp)
        { return CountryJson(json, expectedIp, false); }

        public static Snapshot CountryJson(string json, string expectedIp, bool ipapi)
        {
            var serializer = new JavaScriptSerializer { MaxJsonLength = 16384 };
            var data = serializer.Deserialize<Dictionary<string, object>>(json);
            object success;
            if (data == null || (ipapi ? data.ContainsKey("error") :
                !data.TryGetValue("success", out success) || !(success is bool) || !(bool)success))
                throw new FormatException("国家查询未成功");
            string ip = GetString(data, "ip");
            if (PublicIp(ip) != expectedIp) throw new FormatException("国家查询返回的 IP 不匹配");
            string code = GetString(data, "country_code").ToUpperInvariant();
            if (code.Length != 2 || code[0] < 'A' || code[0] > 'Z' || code[1] < 'A' || code[1] > 'Z')
                throw new FormatException("国家代码无效");
            string country = GetString(data, ipapi ? "country_name" : "country");
            try { country = new RegionInfo(code).DisplayName; } catch (ArgumentException) { }
            return new Snapshot { Ip = expectedIp, CountryCode = code, Country = country.Length == 0 ? code : country };
        }

        private static string GetString(Dictionary<string, object> data, string name)
        {
            object value;
            return data.TryGetValue(name, out value) && value is string ? (string)value : "";
        }
    }

    internal sealed class LookupService : ILookup
    {
        private readonly ITransport transport;
        private readonly Func<DateTime> clock;
        private readonly Dictionary<string, Snapshot> cache = new Dictionary<string, Snapshot>();
        private readonly Dictionary<string, DateTime> endpointCooldown = new Dictionary<string, DateTime>();
        private readonly object cooldownLock = new object();
        private readonly LatencyTracker latency = new LatencyTracker();
        internal const int HedgeMilliseconds = 200;
        internal const int MaximumHedgeMilliseconds = 1500;
        internal const int StageTimeoutMilliseconds = 4000;
        internal static readonly TimeSpan CountryCacheLifetime = TimeSpan.FromHours(24);
        internal static readonly TimeSpan CountryCacheFallbackLifetime = TimeSpan.FromDays(7);
        // Sources must report the TCP peer. HTTPS-inspecting proxies such as Zscaler insert X-Forwarded-For
        // with the pre-proxy address, and services that trust it (ipify) report that instead of the egress.
        // Both IPv4 URLs share one Cloudflare host so policy-routed networks send them through one egress.
        internal static readonly string[] IpUrls = { "https://ipv4.icanhazip.com", "https://ipv4.icanhazip.com/cdn-cgi/trace", "https://ifconfig.me/ip" };

        internal static string SourceName(string url)
        {
            var uri = new Uri(url);
            return uri.AbsolutePath == "/" ? uri.Host : uri.Host + uri.AbsolutePath;
        }

        public LookupService(ITransport transport, Func<DateTime> clock)
        { this.transport = transport; this.clock = clock; }

        // The UI serializes rounds. Only the winning, validated result may enter the cache.
        public async Task<Snapshot> QueryAsync(bool systemProxy, CancellationToken token)
        {
            Snapshot address = await RaceAsync(new[] { IpUrls[0], IpUrls[1] }, null, systemProxy, token).ConfigureAwait(false);
            // Preserve IPv4 preference; do not race IPv6 against a working IPv4 path.
            if (address == null)
                address = await RaceAsync(new[] { IpUrls[2] }, null, systemProxy, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (address == null) return new Snapshot { Error = "公网 IP 查询失败：请检查网络、代理或稍后重试", CheckedUtc = clock() };

            return await ResolveCountryAsync(address.Ip, systemProxy, token, address.Source).ConfigureAwait(false);
        }

        // Resolve an explicit observed IP; never query this monitor's own egress as a substitute.
        internal async Task<Snapshot> ResolveCountryAsync(string ip, bool systemProxy, CancellationToken token, string source)
        {
            var address = new Snapshot { Ip = Validation.PublicIp(ip), Source = source };
            token.ThrowIfCancellationRequested();
            Snapshot cached;
            if (cache.TryGetValue(address.Ip, out cached) && clock() >= cached.CheckedUtc &&
                clock() - cached.CheckedUtc < CountryCacheLifetime)
                return new Snapshot { Ip = address.Ip, CountryCode = cached.CountryCode, Country = cached.Country,
                    Source = address.Source, CheckedUtc = clock() };
            string escaped = Uri.EscapeDataString(address.Ip);
            Snapshot country = await RaceAsync(new[] {
                "https://ipwho.is/" + escaped + "?fields=ip,success,country,country_code,message",
                "https://ipapi.co/" + escaped + "/json/"
            }, address.Ip, systemProxy, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (country == null)
            {
                address.CheckedUtc = clock();
                // Only reuse the exact IP's country, with a hard age limit. Do not renew
                // the cache timestamp on failure, or repeated outages would extend it forever.
                if (cached != null && address.CheckedUtc >= cached.CheckedUtc &&
                    address.CheckedUtc - cached.CheckedUtc < CountryCacheFallbackLifetime)
                {
                    address.CountryCode = cached.CountryCode;
                    address.Country = cached.Country;
                    address.CountryIsStale = true;
                    address.Error = "公网 IP 已确认 · 国家服务暂不可用，沿用同一 IP 的缓存并重试";
                    return address;
                }
                address.Error = "国家暂未识别，将快速重试（限流服务等待 Retry-After）";
                return address;
            }
            country.Source = address.Source;
            country.CheckedUtc = clock();
            if (cache.Count >= 256) cache.Clear();
            cache[address.Ip] = country;
            return country;
        }

        // Hedge only once the primary is slower than this path usually is: a fixed 200 ms
        // duplicates every request on a tunnel whose round trip alone is 350 ms.
        internal int HedgeDelay()
        {
            long median = latency.Median();
            return median < 0 ? HedgeMilliseconds : (int)Math.Max(HedgeMilliseconds, Math.Min(MaximumHedgeMilliseconds, median * 3 / 2));
        }

        // Start a backup after the hedge delay, or immediately on failure. Return the first valid
        // response without waiting for losing requests or a transport that ignores cancellation.
        private async Task<Snapshot> RaceAsync(string[] urls, string expectedIp, bool proxy, CancellationToken token)
        {
            using (var race = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                race.CancelAfter(latency.Budget(StageTimeoutMilliseconds));
                int hedgeDelay = HedgeDelay();
                var pending = new List<Task<Snapshot>>();
                Task canceled = Task.Delay(Timeout.Infinite, race.Token);
                Task hedge = Task.Delay(hedgeDelay, race.Token);
                int next = 0;
                try
                {
                    while (true)
                    {
                        token.ThrowIfCancellationRequested();
                        if (race.IsCancellationRequested) return null;
                        if (next < urls.Length && (pending.Count == 0 || hedge.IsCompleted))
                        {
                            string url = urls[next++];
                            string key = new Uri(url).Host;
                            DateTime until;
                            bool cooling;
                            lock (cooldownLock) cooling = endpointCooldown.TryGetValue(key, out until) && clock() < until;
                            if (cooling) continue;
                            // HttpClient's proxy/DNS setup can execute synchronously on .NET Framework.
                            CancellationToken attemptToken = race.Token;
                            var task = Task.Run(() => AttemptAsync(url, expectedIp, proxy, attemptToken));
                            ObserveFault(task);
                            pending.Add(task);
                            hedge = Task.Delay(hedgeDelay, race.Token);
                        }
                        if (pending.Count == 0 && next == urls.Length) return null;
                        var waits = new List<Task>();
                        foreach (var task in pending) waits.Add(task);
                        waits.Add(canceled);
                        if (next < urls.Length) waits.Add(hedge);
                        Task done = await Task.WhenAny(waits).ConfigureAwait(false);
                        token.ThrowIfCancellationRequested();
                        if (race.IsCancellationRequested) return null;
                        var completed = done as Task<Snapshot>;
                        if (completed == null) continue;
                        pending.Remove(completed);
                        Snapshot result = await completed.ConfigureAwait(false);
                        if (result != null) return result;
                        // A failed primary should not consume the hedge delay.
                        hedge = Task.FromResult(0);
                    }
                }
                finally { race.Cancel(); }
            }
        }

        private static void ObserveFault(Task task)
        {
            task.ContinueWith(t => { t.Exception.Handle(ex => true); }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        private async Task<Snapshot> AttemptAsync(string url, string expectedIp, bool proxy, CancellationToken token)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                string text = await transport.GetAsync(url, proxy, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                Snapshot result = expectedIp == null ? new Snapshot { Ip = Validation.ResponseIp(text), Source = SourceName(url) } :
                    Validation.CountryJson(text, expectedIp, new Uri(url).Host == "ipapi.co");
                // Losing and invalid responses never reach here, so only real path latency is learned.
                latency.Record(watch.ElapsedMilliseconds);
                return result;
            }
            catch (RateLimitException ex)
            {
                // Cooldown belongs to the service, so one limited provider cannot block its backup.
                Cooldown(url, ex.RetryAfter);
            }
            catch (OperationCanceledException)
            {
                if (!token.IsCancellationRequested && expectedIp != null) Cooldown(url, TimeSpan.FromSeconds(5));
            }
            catch (Exception ex)
            {
                if (!(ex is HttpRequestException || ex is WebException || ex is FormatException ||
                    ex is ArgumentException || ex is InvalidOperationException)) throw;
                if (!token.IsCancellationRequested && expectedIp != null) Cooldown(url, TimeSpan.FromSeconds(5));
            }
            return null;
        }

        private void Cooldown(string url, TimeSpan delay)
        {
            lock (cooldownLock) endpointCooldown[new Uri(url).Host] = clock().Add(delay);
        }
    }
    // Generation tokens prevent a request started before a network change overwriting newer state.
    internal sealed class RefreshSchedule
    {
        public int Generation { get; private set; }
        public bool Running { get; private set; }
        public DateTime DueUtc { get; private set; }
        public RefreshSchedule() { DueUtc = DateTime.MinValue; }
        public void Request(DateTime now, TimeSpan debounce)
        {
            Generation++;
            DateTime due = now.Add(debounce);
            DueUtc = DueUtc < now || due < DueUtc ? due : DueUtc;
        }
        public int Begin(DateTime now)
        {
            if (Running || now < DueUtc) return -1;
            Running = true;
            return Generation;
        }
        // Brings the next round forward without discarding the one in flight.
        public void Expedite(DateTime now) { if (now < DueUtc) DueUtc = now; }
        public bool IsCurrent(int generation) { return generation == Generation; }
        public void Complete(int generation, DateTime now, TimeSpan interval)
        {
            Running = false;
            if (IsCurrent(generation)) DueUtc = now.Add(interval);
        }
    }
}
