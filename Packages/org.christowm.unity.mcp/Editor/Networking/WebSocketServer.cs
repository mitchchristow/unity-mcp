#if UNITY_EDITOR
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using Newtonsoft.Json;

namespace UnityMcp.Editor.Networking
{
    /// <summary>
    /// Simple WebSocket server using raw TCP sockets to avoid HttpListener WebSocket issues on Windows.
    /// Listens on both IPv4 and IPv6 loopback so "localhost" works regardless of resolver order,
    /// sends periodic pings to detect dead clients, and parses frames correctly across TCP reads.
    /// </summary>
    public class WebSocketServer
    {
        private const int HandshakeTimeoutMs = 5000;
        private const int PingIntervalMs = 20000;
        private const int ClientIdleTimeoutMs = 65000;

        private readonly List<TcpListener> _listeners = new List<TcpListener>();
        private readonly int _port;
        private volatile bool _isRunning;
        private readonly ConcurrentDictionary<int, WebSocketClient> _clients = new ConcurrentDictionary<int, WebSocketClient>();
        private int _clientIdCounter;
        private CancellationTokenSource _cts;

        public bool IsRunning => _isRunning;
        public int ClientCount => _clients.Count;

        public WebSocketServer(int port = 17891)
        {
            _port = port;
        }

        /// <summary>Start listening. Returns false if no listener could be bound (caller may retry).</summary>
        public bool Start()
        {
            if (_isRunning) return true;

            _cts = new CancellationTokenSource();
            var token = _cts.Token;

            TryAddListener(IPAddress.Loopback, required: true);
            if (Socket.OSSupportsIPv6) TryAddListener(IPAddress.IPv6Loopback, required: false);

            if (_listeners.Count == 0)
            {
                _cts.Dispose();
                _cts = null;
                return false;
            }

            _isRunning = true;
            foreach (var l in _listeners)
            {
                var listener = l;
                Task.Run(() => AcceptClients(listener, token));
            }
            Task.Run(() => KeepAliveLoop(token));

            Debug.Log($"[MCP] WebSocket Event Server started at ws://localhost:{_port}/mcp/events/");
            return true;
        }

        private void TryAddListener(IPAddress address, bool required)
        {
            try
            {
                var l = new TcpListener(address, _port);
                if (address.AddressFamily == AddressFamily.InterNetworkV6)
                    l.Server.SetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.IPv6Only, true);
                l.Start();
                _listeners.Add(l);
            }
            catch (Exception ex)
            {
                if (required) Debug.LogWarning($"[MCP] Failed to start WebSocket server on {address}: {ex.Message}");
            }
        }

        public void Stop()
        {
            _isRunning = false;
            try { _cts?.Cancel(); } catch { }

            foreach (var client in _clients.Values)
            {
                client.Close(sendCloseFrame: true);
            }
            _clients.Clear();

            foreach (var l in _listeners)
            {
                try { l.Stop(); } catch { }
            }
            _listeners.Clear();
        }

        /// <summary>
        /// Broadcast an event to all clients. Serialization happens on the caller thread; network
        /// writes happen on the thread pool so the Unity main thread is never blocked by slow clients.
        /// </summary>
        public Task BroadcastEvent(string eventName, object data)
        {
            if (_clients.IsEmpty || !_isRunning) return Task.CompletedTask;

            string json;
            try
            {
                json = JsonConvert.SerializeObject(new
                {
                    type = "event",
                    @event = eventName,
                    data = data,
                    timestamp = DateTime.UtcNow
                });
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[MCP WebSocket] Failed to serialize event '{eventName}': {ex.Message}");
                return Task.CompletedTask;
            }

            var targets = new List<KeyValuePair<int, WebSocketClient>>(_clients);
            return Task.Run(async () =>
            {
                foreach (var kvp in targets)
                {
                    bool ok = await kvp.Value.TrySendTextAsync(json).ConfigureAwait(false);
                    if (!ok && _clients.TryRemove(kvp.Key, out var dead))
                    {
                        dead.Close(sendCloseFrame: false);
                    }
                }
            });
        }

        private async Task KeepAliveLoop(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try { await Task.Delay(PingIntervalMs, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }

                foreach (var kvp in _clients)
                {
                    var client = kvp.Value;
                    bool stale = (DateTime.UtcNow - client.LastActivityUtc).TotalMilliseconds > ClientIdleTimeoutMs;
                    bool ok = !stale && await client.TrySendPingAsync().ConfigureAwait(false);
                    if (!ok && _clients.TryRemove(kvp.Key, out var dead))
                    {
                        dead.Close(sendCloseFrame: false);
                    }
                }
            }
        }

        private async Task AcceptClients(TcpListener listener, CancellationToken ct)
        {
            while (_isRunning && !ct.IsCancellationRequested)
            {
                try
                {
                    var tcpClient = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    _ = Task.Run(() => HandleClient(tcpClient, ct));
                }
                catch (ObjectDisposedException) { break; }
                catch (InvalidOperationException) { break; }
                catch (SocketException) { if (!_isRunning) break; }
                catch (Exception ex)
                {
                    if (_isRunning)
                        Debug.LogWarning($"[MCP WebSocket] Accept error: {ex.Message}");
                    await Task.Delay(100).ConfigureAwait(false);
                }
            }
        }

        private async Task HandleClient(TcpClient tcpClient, CancellationToken ct)
        {
            WebSocketClient wsClient = null;
            int clientId = -1;

            try
            {
                tcpClient.NoDelay = true;
                var stream = tcpClient.GetStream();

                string request;
                using (var hsCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    hsCts.CancelAfter(HandshakeTimeoutMs);
                    request = await ReadHttpRequest(stream, hsCts.Token).ConfigureAwait(false);
                }

                if (request == null || !request.StartsWith("GET", StringComparison.Ordinal))
                {
                    await SendHttpResponse(stream, 400, "Bad Request").ConfigureAwait(false);
                    return;
                }

                var pathMatch = Regex.Match(request, @"GET\s+(/[^\s?]*)");
                string path = pathMatch.Success ? pathMatch.Groups[1].Value.TrimEnd('/') : "";
                if (path != "/mcp/events")
                {
                    await SendHttpResponse(stream, 404, "Not Found").ConfigureAwait(false);
                    return;
                }

                if (!Regex.IsMatch(request, @"^Upgrade:\s*websocket\s*$", RegexOptions.IgnoreCase | RegexOptions.Multiline))
                {
                    await SendHttpResponse(stream, 400, "WebSocket upgrade required").ConfigureAwait(false);
                    return;
                }

                var keyMatch = Regex.Match(request, @"^Sec-WebSocket-Key:\s*(\S+)\s*$", RegexOptions.IgnoreCase | RegexOptions.Multiline);
                if (!keyMatch.Success)
                {
                    await SendHttpResponse(stream, 400, "Missing WebSocket key").ConfigureAwait(false);
                    return;
                }

                string acceptKey = ComputeWebSocketAcceptKey(keyMatch.Groups[1].Value.Trim());
                string response =
                    "HTTP/1.1 101 Switching Protocols\r\n" +
                    "Upgrade: websocket\r\n" +
                    "Connection: Upgrade\r\n" +
                    $"Sec-WebSocket-Accept: {acceptKey}\r\n" +
                    "\r\n";

                byte[] responseBytes = Encoding.ASCII.GetBytes(response);
                await stream.WriteAsync(responseBytes, 0, responseBytes.Length, ct).ConfigureAwait(false);

                wsClient = new WebSocketClient(tcpClient, stream);
                clientId = Interlocked.Increment(ref _clientIdCounter);
                _clients[clientId] = wsClient;

                Debug.Log($"[MCP WebSocket] Client {clientId} connected");

                await wsClient.ReceiveLoop(ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (_isRunning && !ct.IsCancellationRequested && !(ex is OperationCanceledException))
                    Debug.LogWarning($"[MCP WebSocket] Client error: {ex.Message}");
            }
            finally
            {
                if (clientId >= 0)
                {
                    _clients.TryRemove(clientId, out _);
                    Debug.Log($"[MCP WebSocket] Client {clientId} disconnected");
                }
                wsClient?.Close(sendCloseFrame: false);
                try { tcpClient?.Close(); } catch { }
            }
        }

        /// <summary>Read until the end of the HTTP headers (\r\n\r\n), up to 16KB.</summary>
        private static async Task<string> ReadHttpRequest(NetworkStream stream, CancellationToken ct)
        {
            var buffer = new byte[16384];
            int total = 0;
            while (total < buffer.Length)
            {
                int n = await stream.ReadAsync(buffer, total, buffer.Length - total, ct).ConfigureAwait(false);
                if (n == 0) return null;
                total += n;
                string text = Encoding.ASCII.GetString(buffer, 0, total);
                if (text.Contains("\r\n\r\n")) return text;
            }
            return null;
        }

        private static async Task SendHttpResponse(NetworkStream stream, int statusCode, string message)
        {
            string status = statusCode switch
            {
                400 => "Bad Request",
                404 => "Not Found",
                _ => "Error"
            };

            string response = $"HTTP/1.1 {statusCode} {status}\r\nContent-Length: {message.Length}\r\nConnection: close\r\n\r\n{message}";
            byte[] bytes = Encoding.ASCII.GetBytes(response);
            try { await stream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false); } catch { }
        }

        private static string ComputeWebSocketAcceptKey(string key)
        {
            const string GUID = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
            using (var sha1 = SHA1.Create())
            {
                byte[] hash = sha1.ComputeHash(Encoding.ASCII.GetBytes(key + GUID));
                return Convert.ToBase64String(hash);
            }
        }
    }

    /// <summary>
    /// Represents a connected WebSocket client with frame encoding/decoding.
    /// </summary>
    internal class WebSocketClient
    {
        private const int SendTimeoutMs = 5000;
        private const int MaxIncomingPayload = 1 << 20; // 1 MB; we don't expect client data

        private readonly TcpClient _tcp;
        private readonly NetworkStream _stream;
        private readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);
        private volatile bool _closed;
        private long _lastActivityTicks = DateTime.UtcNow.Ticks;

        public DateTime LastActivityUtc => new DateTime(Interlocked.Read(ref _lastActivityTicks), DateTimeKind.Utc);

        public WebSocketClient(TcpClient tcp, NetworkStream stream)
        {
            _tcp = tcp;
            _stream = stream;
        }

        public Task<bool> TrySendTextAsync(string message) => TrySendFrameAsync(0x1, Encoding.UTF8.GetBytes(message));
        public Task<bool> TrySendPingAsync() => TrySendFrameAsync(0x9, Array.Empty<byte>());

        private async Task<bool> TrySendFrameAsync(byte opcode, byte[] payload)
        {
            if (_closed) return false;
            byte[] frame = EncodeFrame(payload, opcode);

            if (!await _sendLock.WaitAsync(SendTimeoutMs).ConfigureAwait(false)) return false;
            try
            {
                using (var cts = new CancellationTokenSource(SendTimeoutMs))
                {
                    await _stream.WriteAsync(frame, 0, frame.Length, cts.Token).ConfigureAwait(false);
                }
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                _sendLock.Release();
            }
        }

        public async Task ReceiveLoop(CancellationToken ct)
        {
            var header = new byte[14];

            while (!_closed && !ct.IsCancellationRequested)
            {
                if (!await ReadExact(header, 0, 2, ct).ConfigureAwait(false)) break;

                byte opcode = (byte)(header[0] & 0x0F);
                bool masked = (header[1] & 0x80) != 0;
                long len = header[1] & 0x7F;

                if (len == 126)
                {
                    if (!await ReadExact(header, 2, 2, ct).ConfigureAwait(false)) break;
                    len = (header[2] << 8) | header[3];
                }
                else if (len == 127)
                {
                    if (!await ReadExact(header, 2, 8, ct).ConfigureAwait(false)) break;
                    len = 0;
                    for (int i = 0; i < 8; i++) len = (len << 8) | header[2 + i];
                }

                if (len < 0 || len > MaxIncomingPayload) break; // protocol violation / abuse

                byte[] mask = null;
                if (masked)
                {
                    mask = new byte[4];
                    if (!await ReadExact(mask, 0, 4, ct).ConfigureAwait(false)) break;
                }

                var payload = new byte[len];
                if (len > 0 && !await ReadExact(payload, 0, (int)len, ct).ConfigureAwait(false)) break;
                if (mask != null)
                {
                    for (int i = 0; i < payload.Length; i++) payload[i] ^= mask[i % 4];
                }

                Interlocked.Exchange(ref _lastActivityTicks, DateTime.UtcNow.Ticks);

                switch (opcode)
                {
                    case 0x8: // Close
                        await TrySendFrameAsync(0x8, Array.Empty<byte>()).ConfigureAwait(false);
                        return;
                    case 0x9: // Ping -> Pong
                        await TrySendFrameAsync(0xA, payload).ConfigureAwait(false);
                        break;
                    default:
                        // Pong (0xA), text/binary/continuation frames are ignored - we only broadcast.
                        break;
                }
            }
        }

        private async Task<bool> ReadExact(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            while (count > 0)
            {
                int n;
                try
                {
                    n = await _stream.ReadAsync(buffer, offset, count, ct).ConfigureAwait(false);
                }
                catch
                {
                    return false;
                }
                if (n == 0) return false;
                offset += n;
                count -= n;
            }
            return true;
        }

        public void Close(bool sendCloseFrame)
        {
            if (_closed) return;
            if (sendCloseFrame)
            {
                // Best effort, synchronous and short: tells clients this is an intentional shutdown.
                try
                {
                    if (_sendLock.Wait(200))
                    {
                        try
                        {
                            _stream.WriteTimeout = 200;
                            _stream.Write(new byte[] { 0x88, 0x00 }, 0, 2);
                        }
                        finally { _sendLock.Release(); }
                    }
                }
                catch { }
            }

            _closed = true;
            try
            {
                _stream?.Close();
                _tcp?.Close();
            }
            catch { }
        }

        private static byte[] EncodeFrame(byte[] payload, byte opcode)
        {
            int length = payload.Length;
            byte[] frame;

            if (length < 126)
            {
                frame = new byte[2 + length];
                frame[0] = (byte)(0x80 | opcode);
                frame[1] = (byte)length;
                Array.Copy(payload, 0, frame, 2, length);
            }
            else if (length < 65536)
            {
                frame = new byte[4 + length];
                frame[0] = (byte)(0x80 | opcode);
                frame[1] = 126;
                frame[2] = (byte)(length >> 8);
                frame[3] = (byte)(length & 0xFF);
                Array.Copy(payload, 0, frame, 4, length);
            }
            else
            {
                frame = new byte[10 + length];
                frame[0] = (byte)(0x80 | opcode);
                frame[1] = 127;
                long l = length;
                for (int i = 0; i < 8; i++)
                {
                    frame[9 - i] = (byte)(l >> (8 * i));
                }
                Array.Copy(payload, 0, frame, 10, length);
            }

            return frame;
        }
    }
}
#endif
