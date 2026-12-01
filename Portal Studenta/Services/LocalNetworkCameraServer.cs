using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Portal_Studenta.Services
{
    /// <summary>
    /// Lekki, lokalny serwer HTTP do bezpośredniego przesyłania zdjęć tablicy ze smartfona na komputer przez lokalną sieć Wi-Fi (P2P direct) bez chmury i bez kabla.
    /// </summary>
    public class LocalNetworkCameraServer : IDisposable, IAsyncDisposable
    {
        private static readonly HashSet<string> AllowedImageContentTypes = new(StringComparer.OrdinalIgnoreCase)
        {
            "image/jpeg",
            "image/png",
            "image/webp"
        };

        private TcpListener? _listener;
        private CancellationTokenSource? _cts;
        private Task? _acceptLoopTask;
        private volatile bool _isRunning;
        private int _stopRequested;
        private int _disposed;
        private readonly SemaphoreSlim _lock = new(1, 1);
        private readonly SemaphoreSlim _connectionLimit = new(4, 4);

        public event Func<byte[], string, Task>? OnPhotoReceived;

        public int Port { get; private set; } = 5273;
        public string? LocalIpAddress { get; private set; }
        public string AuthToken { get; set; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        public string? EndpointUrl => !string.IsNullOrEmpty(LocalIpAddress) && _isRunning ? $"http://{LocalIpAddress}:{Port}" : null;
        public bool IsRunning => _isRunning;
        public volatile bool IsAcceptingPhotos = false;

        /// <summary>
        /// Weryfikuje, czy adres IPv4 należy do prywatnych zakresów RFC 1918 (10.0.0.0/8, 172.16.0.0/12, 192.168.0.0/16).
        /// </summary>
        public static bool IsPrivateIpv4(IPAddress? ip)
        {
            if (ip == null || ip.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ip))
            {
                return false;
            }

            var bytes = ip.GetAddressBytes();
            if (bytes.Length != 4) return false;

            if (bytes[0] == 10) return true;
            if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) return true;
            if (bytes[0] == 192 && bytes[1] == 168) return true;

            return false;
        }

        /// <summary>
        /// Waliduje adres endpointu lokalnego serwera Wi-Fi (wyłącznie schemat http:// i literalny prywatny IPv4 RFC 1918).
        /// Chroni przed atakami SSRF i wyciekiem AuthToken poza sieć LAN.
        /// </summary>
        public static bool IsValidPrivateEndpointUrl(string? endpointUrl)
        {
            if (string.IsNullOrWhiteSpace(endpointUrl)) return false;

            if (!Uri.TryCreate(endpointUrl.Trim(), UriKind.Absolute, out var uri))
            {
                return false;
            }

            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
                !string.IsNullOrEmpty(uri.UserInfo) ||
                uri.HostNameType != UriHostNameType.IPv4 ||
                uri.Port <= 0 || uri.Port > 65535)
            {
                return false;
            }

            return IPAddress.TryParse(uri.Host, out var ip) && IsPrivateIpv4(ip);
        }

        /// <summary>
        /// Sprawdza, czy typ MIME obrazu znajduje się na ścisłej białej liście.
        /// </summary>
        public static bool IsAllowedImageContentType(string? contentType)
        {
            if (string.IsNullOrWhiteSpace(contentType)) return false;
            return AllowedImageContentTypes.Contains(contentType.Trim());
        }

        private static bool AreTokensEqual(string? provided, string? expected)
        {
            if (string.IsNullOrEmpty(provided) || string.IsNullOrEmpty(expected)) return false;
            var providedHash = SHA256.HashData(Encoding.UTF8.GetBytes(provided));
            var expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
            return CryptographicOperations.FixedTimeEquals(providedHash, expectedHash);
        }

        public static string? GetLocalIpAddress()
        {
            try
            {
                // Preferuj interfejsy Wi-Fi (en0 / en1 na Macu) lub aktywne interfejsy Ethernet w sieci prywatnej RFC 1918
                var interfaces = NetworkInterface.GetAllNetworkInterfaces()
                    .Where(ni => ni.OperationalStatus == OperationalStatus.Up &&
                                 ni.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                                 !ni.Description.Contains("Virtual", StringComparison.OrdinalIgnoreCase) &&
                                 !ni.Description.Contains("VPN", StringComparison.OrdinalIgnoreCase));

                foreach (var ni in interfaces)
                {
                    var props = ni.GetIPProperties();
                    foreach (var ip in props.UnicastAddresses)
                    {
                        if (IsPrivateIpv4(ip.Address))
                        {
                            return ip.Address.ToString();
                        }
                    }
                }

                // Fallback na DNS host name (również wyłącznie prywatny RFC 1918)
                var host = Dns.GetHostEntry(Dns.GetHostName());
                foreach (var ip in host.AddressList)
                {
                    if (IsPrivateIpv4(ip))
                    {
                        return ip.ToString();
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[LocalNetworkCameraServer] Błąd pobierania IP: {ex.Message}");
            }
            return null;
        }

        public async Task<bool> StartAsync(int preferredPort = 5273)
        {
            if (Volatile.Read(ref _disposed) != 0) return false;

            bool lockAcquired = false;
            try
            {
                await _lock.WaitAsync().ConfigureAwait(false);
                lockAcquired = true;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }

            try
            {
                if (Volatile.Read(ref _disposed) != 0) return false;
                if (_isRunning) return true;

                Interlocked.Exchange(ref _stopRequested, 0);

                LocalIpAddress = GetLocalIpAddress();
                if (string.IsNullOrEmpty(LocalIpAddress) ||
                    !IPAddress.TryParse(LocalIpAddress, out var bindIp) ||
                    !IsPrivateIpv4(bindIp))
                {
                    Console.WriteLine("[LocalNetworkCameraServer] Brak aktywnego prywatnego adresu IP w sieci lokalnej.");
                    return false;
                }

                // Binduj wyłącznie do prywatnego interfejsu LAN (zamiast IPAddress.Any)
                for (int port = preferredPort; port < preferredPort + 5; port++)
                {
                    try
                    {
                        var candidate = new TcpListener(bindIp, port);
                        candidate.Start();
                        _listener = candidate;
                        Port = port;
                        _isRunning = true;
                        break;
                    }
                    catch (SocketException)
                    {
                        // Port zajęty, spróbuj następnego
                        _listener = null;
                    }
                }

                if (_listener == null || !_isRunning)
                {
                    Console.WriteLine("[LocalNetworkCameraServer] Nie udało się otworzyć portu nasłuchującego.");
                    return false;
                }

                var cts = new CancellationTokenSource();
                if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _stopRequested) != 0)
                {
                    _isRunning = false;
                    var listenerToStop = Interlocked.Exchange(ref _listener, null);
                    try { listenerToStop?.Stop(); } catch { }
                    cts.Dispose();
                    return false;
                }

                _cts = cts;
                _acceptLoopTask = Task.Run(() => AcceptLoopAsync(cts.Token));
                Console.WriteLine($"[LocalNetworkCameraServer] Uruchomiono serwer Wi-Fi: {EndpointUrl}");
                return true;
            }
            catch (ObjectDisposedException)
            {
                _isRunning = false;
                return false;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[LocalNetworkCameraServer] Błąd uruchamiania serwera: {ex.Message}");
                _isRunning = false;
                return false;
            }
            finally
            {
                if (lockAcquired)
                {
                    try { _lock.Release(); } catch (ObjectDisposedException) { }
                }
            }
        }

        public void Stop()
        {
            Interlocked.Exchange(ref _stopRequested, 1);
            _isRunning = false;

            var cts = Interlocked.Exchange(ref _cts, null);
            var listener = Interlocked.Exchange(ref _listener, null);

            if (cts == null && listener == null)
            {
                return;
            }

            try
            {
                if (cts != null)
                {
                    try { cts.Cancel(); } catch (ObjectDisposedException) { }
                    try { cts.Dispose(); } catch (ObjectDisposedException) { }
                }

                listener?.Stop();
                Console.WriteLine("[LocalNetworkCameraServer] Zatrzymano serwer Wi-Fi.");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[LocalNetworkCameraServer] Błąd zatrzymywania: {ex.Message}");
            }
        }

        public async Task StopAsync()
        {
            Stop();

            var acceptLoop = Interlocked.Exchange(ref _acceptLoopTask, null);
            if (acceptLoop != null)
            {
                try
                {
                    await acceptLoop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                }
                catch
                {
                }
            }

            bool lockAcquired = false;
            try
            {
                lockAcquired = await _lock.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                if (lockAcquired)
                {
                    try { _lock.Release(); } catch (ObjectDisposedException) { }
                }
            }
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                var listener = _listener;
                if (listener == null) break;
                try
                {
                    var client = await listener.AcceptTcpClientAsync(ct);
                    if (!await _connectionLimit.WaitAsync(0, ct))
                    {
                        client.Dispose();
                        continue;
                    }

                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await HandleClientAsync(client, ct);
                        }
                        catch (OperationCanceledException)
                        {
                            // Limit czasu klienta lub zatrzymanie serwera
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"[LocalNetworkCameraServer] Błąd obsługi klienta: {ex.Message}");
                        }
                        finally
                        {
                            try { _connectionLimit.Release(); } catch (ObjectDisposedException) { }
                        }
                    }, ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (!ct.IsCancellationRequested)
                    {
                        Console.WriteLine($"[LocalNetworkCameraServer] Błąd accept: {ex.Message}");
                    }
                    break;
                }
            }
        }

        internal readonly record struct ParsedHttpRequestHead(
            string Method,
            string Path,
            int ContentLength,
            string? AuthToken,
            string ContentType);

        private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
        {
            using var clientCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            clientCts.CancelAfter(TimeSpan.FromSeconds(10));
            var clientCt = clientCts.Token;

            using (client)
            using (var stream = client.GetStream())
            {
                stream.ReadTimeout = 5000;
                stream.WriteTimeout = 5000;

                // Odczytaj nagłówki HTTP do bufora dynamicznego z limitem czasu i rozmiaru (ochrona przed Slowloris)
                using var headerMs = new MemoryStream();
                int headerEndIndex = await ReadHttpHeadersAsync(stream, headerMs, clientCt);
                if (headerEndIndex < 0) return;

                var allHeaderBytes = headerMs.GetBuffer();
                var headersText = Encoding.UTF8.GetString(allHeaderBytes, 0, headerEndIndex);
                if (!TryParseHttpRequestHead(headersText, out var requestHead)) return;

                // Obsługa Ping / Health-check (bez Access-Control-Allow-Origin: *)
                if ((requestHead.Method == "GET" || requestHead.Method == "HEAD") &&
                    string.Equals(requestHead.Path, "/api/ping", StringComparison.OrdinalIgnoreCase))
                {
                    var pingJson = "{\"pong\":true,\"listening\":" + (IsAcceptingPhotos ? "true" : "false") + "}";
                    await WriteHttpResponseAsync(stream, "200 OK", pingJson, clientCt);
                    return;
                }

                // Odrzuć nieobsługiwane metody i ścieżki PRZED odczytem ciała żądania
                if (!string.Equals(requestHead.Method, "POST", StringComparison.Ordinal) ||
                    !string.Equals(requestHead.Path, "/api/upload_whiteboard", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteHttpResponseAsync(stream, "404 Not Found", null, clientCt);
                    return;
                }

                // Bezwzględna weryfikacja X-Auth-Token PRZED alokacją pamięci i odczytem ciała żądania (ochrona przed OOM DoS)
                if (!AreTokensEqual(requestHead.AuthToken, AuthToken))
                {
                    Console.WriteLine("[LocalNetworkCameraServer] Odrzucono nieautoryzowane żądanie Wi-Fi (brak lub niepoprawny X-Auth-Token).");
                    await WriteHttpResponseAsync(stream, "401 Unauthorized", "{\"error\":\"Invalid or missing session token\"}", clientCt);
                    return;
                }

                // Sprawdź czy PC aktywnie nasłuchuje (czy modal «Z telefonu» jest otwarty)
                if (!IsAcceptingPhotos)
                {
                    await WriteHttpResponseAsync(
                        stream,
                        "409 Conflict",
                        "{\"error\":\"PC_NOT_LISTENING\",\"message\":\"Komputer nie oczekuje obecnie na zdjęcie (kliknij «Z telefonu» na PC).\"}",
                        clientCt);
                    return;
                }

                if (requestHead.ContentLength <= 0 || requestHead.ContentLength > 25 * 1024 * 1024) // Maksymalnie 25 MB
                {
                    await WriteHttpResponseAsync(stream, "400 Bad Request", null, clientCt);
                    return;
                }

                var bodyBytes = await ReadHttpBodyAsync(stream, allHeaderBytes, (int)headerMs.Length, headerEndIndex, requestHead.ContentLength, clientCt);
                if (!TryExtractPhotoPayload(bodyBytes, requestHead.ContentType, out var finalPhotoBytes, out var contentType))
                {
                    await WriteHttpResponseAsync(stream, "400 Bad Request", null, clientCt);
                    return;
                }

                if (!IsAllowedImageContentType(contentType))
                {
                    await WriteHttpResponseAsync(stream, "415 Unsupported Media Type", "{\"error\":\"Unsupported contentType\"}", clientCt);
                    return;
                }

                if (finalPhotoBytes != null && finalPhotoBytes.Length > 0 && OnPhotoReceived != null)
                {
                    await OnPhotoReceived.Invoke(finalPhotoBytes, contentType);
                    await WriteHttpResponseAsync(stream, "200 OK", "{\"success\":true,\"message\":\"Photo received over Wi-Fi\"}", clientCt);
                }
                else
                {
                    await WriteHttpResponseAsync(stream, "400 Bad Request", null, clientCt);
                }
            }
        }

        private static async Task<int> ReadHttpHeadersAsync(NetworkStream stream, MemoryStream headerMs, CancellationToken ct)
        {
            var readChunk = new byte[4096];
            const int maxHeaderSize = 64 * 1024; // 64 KB limit na nagłówki HTTP

            while (!ct.IsCancellationRequested && headerMs.Length < maxHeaderSize)
            {
                var read = await stream.ReadAsync(readChunk.AsMemory(0, readChunk.Length), ct);
                if (read == 0) break;

                headerMs.Write(readChunk, 0, read);

                var headerEndIndex = FindHeaderEnd(headerMs.GetBuffer(), (int)headerMs.Length);
                if (headerEndIndex >= 0)
                {
                    return headerEndIndex;
                }
            }

            return -1;
        }

        internal static bool TryParseHttpRequestHead(string headersText, out ParsedHttpRequestHead request)
        {
            request = default;
            if (string.IsNullOrWhiteSpace(headersText)) return false;

            var lines = headersText.Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0) return false;

            var reqParts = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var method = reqParts.Length > 0 ? reqParts[0].ToUpperInvariant() : string.Empty;
            var rawPath = reqParts.Length > 1 ? reqParts[1] : string.Empty;
            var qIdx = rawPath.IndexOf('?');
            var path = qIdx >= 0 ? rawPath.Substring(0, qIdx) : rawPath;

            int contentLength = 0;
            string? receivedHeaderToken = null;
            string headerContentType = "image/jpeg";

            foreach (var line in lines.Skip(1))
            {
                var colonIdx = line.IndexOf(':');
                if (colonIdx <= 0) continue;
                var headerName = line.Substring(0, colonIdx).Trim();
                var headerVal = line.Substring(colonIdx + 1).Trim();

                if (headerName.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                {
                    int.TryParse(headerVal, out contentLength);
                }
                else if (headerName.Equals("X-Auth-Token", StringComparison.OrdinalIgnoreCase))
                {
                    receivedHeaderToken = headerVal;
                }
                else if (headerName.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                {
                    var semiIdx = headerVal.IndexOf(';');
                    headerContentType = (semiIdx >= 0 ? headerVal.Substring(0, semiIdx) : headerVal).Trim();
                }
            }

            request = new ParsedHttpRequestHead(method, path, contentLength, receivedHeaderToken, headerContentType);
            return true;
        }

        private static async Task<byte[]> ReadHttpBodyAsync(
            NetworkStream stream,
            byte[] initialBuffer,
            int totalInitialBytes,
            int headerEndIndex,
            int contentLength,
            CancellationToken ct)
        {
            using var bodyMs = new MemoryStream(contentLength);
            var initialBodyOffset = headerEndIndex + 4;
            var initialBodyBytes = totalInitialBytes - initialBodyOffset;
            if (initialBodyBytes > 0)
            {
                bodyMs.Write(initialBuffer, initialBodyOffset, Math.Min(initialBodyBytes, contentLength));
            }

            var remaining = contentLength - (int)bodyMs.Length;
            var chunk = new byte[8192];
            while (remaining > 0)
            {
                var read = await stream.ReadAsync(chunk.AsMemory(0, Math.Min(chunk.Length, remaining)), ct);
                if (read == 0) break;
                bodyMs.Write(chunk, 0, read);
                remaining -= read;
            }

            return bodyMs.ToArray();
        }

        internal static bool TryExtractPhotoPayload(
            byte[] bodyBytes,
            string headerContentType,
            out byte[]? photoBytes,
            out string resolvedContentType)
        {
            photoBytes = null;
            resolvedContentType = headerContentType.Equals("application/json", StringComparison.OrdinalIgnoreCase)
                ? "image/jpeg"
                : headerContentType;

            if (!headerContentType.Equals("application/json", StringComparison.OrdinalIgnoreCase))
            {
                photoBytes = bodyBytes;
                return true;
            }

            try
            {
                using var doc = JsonDocument.Parse(bodyBytes);
                if (doc.RootElement.TryGetProperty("base64", out var b64Prop))
                {
                    var b64 = b64Prop.GetString();
                    if (!string.IsNullOrEmpty(b64))
                    {
                        photoBytes = Convert.FromBase64String(b64);
                    }
                }
                if (doc.RootElement.TryGetProperty("contentType", out var ctProp))
                {
                    resolvedContentType = ctProp.GetString() ?? "image/jpeg";
                }
                return true;
            }
            catch
            {
                photoBytes = null;
                return false;
            }
        }

        private static Task WriteHttpResponseAsync(NetworkStream stream, string statusLine, string? jsonBody, CancellationToken ct)
        {
            var sb = new StringBuilder();
            sb.Append($"HTTP/1.1 {statusLine}\r\n");
            if (!string.IsNullOrEmpty(jsonBody))
            {
                sb.Append("Content-Type: application/json\r\n");
            }
            sb.Append("Connection: close\r\n\r\n");
            if (!string.IsNullOrEmpty(jsonBody))
            {
                sb.Append(jsonBody);
            }

            var bytes = Encoding.UTF8.GetBytes(sb.ToString());
            return stream.WriteAsync(bytes.AsMemory(0, bytes.Length), ct).AsTask();
        }

        private static readonly HttpClient SharedUploadClient = new(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        })
        {
            Timeout = TimeSpan.FromMilliseconds(5000)
        };

        private static readonly HttpClient SharedPingClient = new(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        })
        {
            Timeout = TimeSpan.FromMilliseconds(700)
        };

        /// <summary>
        /// Wysyła zdjęcie z telefonu bezpośrednio do serwera na komputerze przez sieć Wi-Fi.
        /// </summary>
        public static async Task<bool> SendPhotoOverWifiAsync(string endpointUrl, string base64Photo, string contentType = "image/jpeg", string? authToken = null)
        {
            if (string.IsNullOrWhiteSpace(endpointUrl) || string.IsNullOrWhiteSpace(base64Photo))
            {
                return false;
            }

            if (!IsValidPrivateEndpointUrl(endpointUrl) || !IsAllowedImageContentType(contentType))
            {
                return false;
            }

            try
            {
                var payload = JsonSerializer.Serialize(new
                {
                    base64 = base64Photo,
                    contentType = contentType,
                    token = authToken
                });

                var url = endpointUrl.Trim().TrimEnd('/') + "/api/upload_whiteboard";
                using var request = new HttpRequestMessage(HttpMethod.Post, url)
                {
                    Content = new StringContent(payload, Encoding.UTF8, "application/json")
                };
                if (!string.IsNullOrEmpty(authToken))
                {
                    request.Headers.TryAddWithoutValidation("X-Auth-Token", authToken);
                }

                using var response = await SharedUploadClient.SendAsync(request);
                return response.IsSuccessStatusCode;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[LocalNetworkCameraServer] Wi-Fi direct upload nie powiódł się (przejście na chmurę): {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Szybko sprawdza czy serwer na Macu jest włączony i czy aktywnie nasłuchuje na zdjęcia («Z telefonu»).
        /// </summary>
        public static async Task<(bool alive, bool isListening)> PingWithStatusAsync(string endpointUrl)
        {
            if (!IsValidPrivateEndpointUrl(endpointUrl)) return (false, false);
            try
            {
                var url = endpointUrl.Trim().TrimEnd('/') + "/api/ping";
                using var response = await SharedPingClient.GetAsync(url);
                if (!response.IsSuccessStatusCode) return (false, false);

                var json = await response.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(json);
                bool listening = false;
                if (doc.RootElement.TryGetProperty("listening", out var lProp))
                {
                    listening = lProp.GetBoolean();
                }
                return (true, listening);
            }
            catch
            {
                return (false, false);
            }
        }

        private static int FindHeaderEnd(byte[] buffer, int length)
        {
            for (int i = 0; i <= length - 4; i++)
            {
                if (buffer[i] == 13 && buffer[i + 1] == 10 && buffer[i + 2] == 13 && buffer[i + 3] == 10)
                {
                    return i;
                }
            }
            return -1;
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            await StopAsync().ConfigureAwait(false);
            try { _lock.Dispose(); } catch (ObjectDisposedException) { }
            try { _connectionLimit.Dispose(); } catch (ObjectDisposedException) { }
            GC.SuppressFinalize(this);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            Stop();
            try { _lock.Dispose(); } catch (ObjectDisposedException) { }
            try { _connectionLimit.Dispose(); } catch (ObjectDisposedException) { }
            GC.SuppressFinalize(this);
        }
    }
}
