#if UNITY_EDITOR
using System;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace UnityMcp.Editor.Networking
{
    public class HttpServer
    {
        private HttpListener _listener;
        private readonly string _url;
        private volatile bool _isRunning;
        private int _inFlight;

        public bool IsRunning => _isRunning;

        public HttpServer(int port = 17890)
        {
            _url = $"http://localhost:{port}/mcp/rpc/";
        }

        /// <summary>Start the listener. Returns false if the port could not be bound (caller may retry).</summary>
        public bool Start()
        {
            if (_isRunning) return true;

            try
            {
                _listener = new HttpListener();
                _listener.Prefixes.Add(_url);
                _listener.Start();
                _isRunning = true;

                Debug.Log($"[MCP] HTTP Server started at {_url}");

                var listener = _listener;
                Task.Run(() => HandleConnections(listener));
                return true;
            }
            catch (Exception ex)
            {
                try { _listener?.Close(); } catch { }
                _listener = null;
                Debug.LogWarning($"[MCP] Failed to start HTTP server: {ex.Message}");
                return false;
            }
        }

        public void Stop()
        {
            if (!_isRunning && _listener == null) return;
            _isRunning = false;

            // Give in-flight responses (already computed or just resolved by the dispatcher shutdown)
            // a brief chance to flush before the listener and domain go away.
            var waitUntil = DateTime.UtcNow.AddMilliseconds(1500);
            while (Volatile.Read(ref _inFlight) > 0 && DateTime.UtcNow < waitUntil)
            {
                Thread.Sleep(20);
            }

            try { _listener?.Stop(); } catch { }
            try { _listener?.Close(); } catch { }
            _listener = null;

            Debug.Log("[MCP] HTTP Server stopped.");
        }

        private async Task HandleConnections(HttpListener listener)
        {
            while (_isRunning && listener.IsListening)
            {
                try
                {
                    var ctx = await listener.GetContextAsync().ConfigureAwait(false);
                    _ = ProcessRequestAsync(ctx);
                }
                catch (HttpListenerException) { if (!_isRunning) break; }
                catch (ObjectDisposedException) { break; }
                catch (InvalidOperationException) { break; }
                catch (Exception ex)
                {
                    if (_isRunning) Debug.LogWarning($"[MCP] Error accepting connection: {ex.Message}");
                    await Task.Delay(100).ConfigureAwait(false);
                }
            }
        }

        private async Task ProcessRequestAsync(HttpListenerContext ctx)
        {
            Interlocked.Increment(ref _inFlight);
            try
            {
                string path = ctx.Request.Url.AbsolutePath.TrimEnd('/');

                // Lightweight health check answered off the main thread so clients can distinguish
                // "Unity busy/reloading" from "Unity not running".
                if (ctx.Request.HttpMethod == "GET" && path.EndsWith("/health", StringComparison.OrdinalIgnoreCase))
                {
                    string health =
                        "{\"status\":\"" + (MainThreadDispatcher.IsAccepting ? "ok" : "reloading") + "\"," +
                        "\"compiling\":" + (MainThreadDispatcher.IsCompiling ? "true" : "false") + "," +
                        "\"pending\":" + MainThreadDispatcher.PendingCount + "}";
                    await WriteJson(ctx, 200, health).ConfigureAwait(false);
                    return;
                }

                if (ctx.Request.HttpMethod != "POST")
                {
                    ctx.Response.StatusCode = 405;
                    ctx.Response.Close();
                    return;
                }

                string body;
                using (var reader = new System.IO.StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding ?? Encoding.UTF8))
                {
                    body = await reader.ReadToEndAsync().ConfigureAwait(false);
                }

                string responseJson = await MainThreadDispatcher.EnqueueAsync(body).ConfigureAwait(false);
                await WriteJson(ctx, 200, responseJson).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Client disconnects / listener shutdown are expected; don't spam the console.
                if (_isRunning && !(ex is HttpListenerException) && !(ex is ObjectDisposedException))
                    Debug.LogWarning($"[MCP] Error processing request: {ex.Message}");
                try
                {
                    ctx.Response.StatusCode = 500;
                    ctx.Response.Close();
                }
                catch { }
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }

        private static async Task WriteJson(HttpListenerContext ctx, int status, string json)
        {
            byte[] buffer = Encoding.UTF8.GetBytes(json);
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = "application/json";
            ctx.Response.ContentLength64 = buffer.Length;
            ctx.Response.KeepAlive = false;
            await ctx.Response.OutputStream.WriteAsync(buffer, 0, buffer.Length).ConfigureAwait(false);
            ctx.Response.OutputStream.Close();
        }
    }
}
#endif
