#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using UnityMcp.Editor.MCP;

namespace UnityMcp.Editor.Networking
{
    /// <summary>
    /// Thread-safe queue that executes JSON-RPC requests on the Unity main thread.
    /// Shared by every transport (HTTP, named pipe, unix socket).
    ///
    /// Stability notes:
    /// - Unity APIs must never be called from background threads, so the queue is drained from
    ///   both EditorApplication.update and the editor SynchronizationContext (whichever ticks first).
    /// - While work is pending, the main thread requests extra editor ticks so requests are not
    ///   starved when the Editor is unfocused/throttled.
    /// - On domain reload, pending requests are answered with a retryable error (-32001) instead
    ///   of being dropped, so clients know the request was NOT executed and can safely retry.
    /// </summary>
    [InitializeOnLoad]
    public static class MainThreadDispatcher
    {
        /// <summary>JSON-RPC error code: Unity is reloading; the request was not executed and can be retried.</summary>
        public const int ErrorReloading = -32001;
        /// <summary>JSON-RPC error code: request timed out waiting for the main thread.</summary>
        public const int ErrorTimeout = -32002;

        public const int DefaultTimeoutMs = 120_000;
        public const int LongTimeoutMs = 600_000;

        private class Pending
        {
            public string Body;
            public string Method;
            public TaskCompletionSource<string> Tcs;
        }

        private static readonly Queue<Pending> _queue = new Queue<Pending>();
        private static readonly object _lock = new object();
        private static SynchronizationContext _mainContext;
        private static int _mainThreadId;
        private static volatile bool _accepting;
        private static volatile bool _isCompiling;
        private static int _drainPosted;

        private static readonly Regex MethodRegex = new Regex("\"method\"\\s*:\\s*\"([^\"]+)\"", RegexOptions.Compiled);
        private static readonly Regex IdRegex = new Regex("\"id\"\\s*:\\s*(\"[^\"]*\"|-?\\d+)", RegexOptions.Compiled);

        // Methods that can legitimately run for a long time on the main thread.
        private static readonly string[] LongRunningMarkers = { "build", "bake", "navmesh", "package", "import", "refresh", "lightmap" };

        public static bool IsAccepting => _accepting;
        public static bool IsCompiling => _isCompiling;
        public static int PendingCount { get { lock (_lock) return _queue.Count; } }

        static MainThreadDispatcher()
        {
            _mainContext = SynchronizationContext.Current;
            _mainThreadId = Thread.CurrentThread.ManagedThreadId;
            _accepting = true;
            EditorApplication.update += OnUpdate;
            AssemblyReloadEvents.beforeAssemblyReload += OnBeforeAssemblyReload;
            EditorApplication.quitting += OnBeforeAssemblyReload;
        }

        /// <summary>
        /// Queue a raw JSON-RPC request body for execution on the main thread.
        /// Never throws; always resolves to a JSON-RPC response string.
        /// </summary>
        public static async Task<string> EnqueueAsync(string body)
        {
            string method = ExtractMethod(body);
            string id = ExtractIdLiteral(body);

            if (!_accepting)
                return CreateError(id, ErrorReloading, "Unity is reloading scripts; request was not executed. Retry shortly.");

            var pending = new Pending
            {
                Body = body,
                Method = method,
                Tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously)
            };

            lock (_lock) _queue.Enqueue(pending);
            Wake();

            int timeoutMs = GetTimeoutMs(method);
            var completed = await Task.WhenAny(pending.Tcs.Task, Task.Delay(timeoutMs)).ConfigureAwait(false);
            if (completed == pending.Tcs.Task)
                return await pending.Tcs.Task.ConfigureAwait(false);

            // Timed out. If it never started, remove it so it doesn't run later unexpectedly.
            bool removed = false;
            lock (_lock)
            {
                if (_queue.Contains(pending))
                {
                    var keep = new Queue<Pending>();
                    while (_queue.Count > 0)
                    {
                        var p = _queue.Dequeue();
                        if (!ReferenceEquals(p, pending)) keep.Enqueue(p);
                    }
                    while (keep.Count > 0) _queue.Enqueue(keep.Dequeue());
                    removed = true;
                }
            }

            string msg = removed
                ? $"Request timeout after {timeoutMs / 1000}s - Unity main thread busy or throttled; request was not executed."
                : $"Request timeout after {timeoutMs / 1000}s - '{method}' is still running in Unity and may complete later.";
            return CreateError(id, removed ? ErrorReloading : ErrorTimeout, msg);
        }

        /// <summary>Resolve all pending requests with a retryable error and stop accepting new ones.</summary>
        public static void Shutdown(string reason)
        {
            _accepting = false;
            List<Pending> drained;
            lock (_lock)
            {
                drained = new List<Pending>(_queue);
                _queue.Clear();
            }
            foreach (var p in drained)
            {
                p.Tcs.TrySetResult(CreateError(ExtractIdLiteral(p.Body), ErrorReloading, reason));
            }
        }

        private static void OnBeforeAssemblyReload()
        {
            Shutdown("Unity is reloading scripts; request was not executed. Retry shortly.");
        }

        private static void Wake()
        {
            // Called from background threads. Post to the editor sync context which is pumped on the
            // main thread every editor tick. Only keep one post in flight.
            var ctx = _mainContext;
            if (ctx != null && Interlocked.CompareExchange(ref _drainPosted, 1, 0) == 0)
            {
                try
                {
                    ctx.Post(_ => { Interlocked.Exchange(ref _drainPosted, 0); Drain(); }, null);
                }
                catch
                {
                    Interlocked.Exchange(ref _drainPosted, 0);
                }
            }
        }

        private static void OnUpdate()
        {
            _isCompiling = EditorApplication.isCompiling || EditorApplication.isUpdating;
            Drain();
        }

        private static void Drain()
        {
            if (Thread.CurrentThread.ManagedThreadId != _mainThreadId) return;

            // Bound the work per tick so the editor stays responsive.
            var deadline = DateTime.UtcNow.AddMilliseconds(250);
            while (DateTime.UtcNow < deadline)
            {
                Pending p;
                lock (_lock)
                {
                    if (_queue.Count == 0) break;
                    p = _queue.Dequeue();
                }

                try
                {
                    p.Tcs.TrySetResult(JsonRpcDispatcher.Handle(p.Body));
                }
                catch (Exception ex)
                {
                    p.Tcs.TrySetResult(CreateError(ExtractIdLiteral(p.Body), -32603, "Internal error: " + ex.Message));
                }
            }

            // Keep the editor ticking while work remains (helps when the editor is unfocused).
            if (PendingCount > 0)
            {
                EditorApplication.QueuePlayerLoopUpdate();
            }
        }

        private static int GetTimeoutMs(string method)
        {
            if (string.IsNullOrEmpty(method)) return DefaultTimeoutMs;
            string m = method.ToLowerInvariant();
            foreach (var marker in LongRunningMarkers)
            {
                if (m.Contains(marker)) return LongTimeoutMs;
            }
            return DefaultTimeoutMs;
        }

        public static string ExtractMethod(string body)
        {
            if (string.IsNullOrEmpty(body)) return null;
            var m = MethodRegex.Match(body);
            return m.Success ? m.Groups[1].Value : null;
        }

        private static string ExtractIdLiteral(string body)
        {
            if (string.IsNullOrEmpty(body)) return "null";
            var m = IdRegex.Match(body);
            return m.Success ? m.Groups[1].Value : "null";
        }

        public static string CreateError(string idLiteral, int code, string message)
        {
            string escaped = message.Replace("\\", "\\\\").Replace("\"", "\\\"");
            return $"{{\"jsonrpc\":\"2.0\",\"error\":{{\"code\":{code},\"message\":\"{escaped}\"}},\"id\":{idLiteral ?? "null"}}}";
        }
    }
}
#endif
