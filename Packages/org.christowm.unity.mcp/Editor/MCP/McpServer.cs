#if UNITY_EDITOR
using UnityEditor;
using UnityEngine;
using UnityMcp.Editor.Networking;
using UnityMcp.Editor.MCP.Events;

namespace UnityMcp.Editor.MCP
{
    [InitializeOnLoad]
    public static class McpServer
    {
        private const int HttpPort = 17890;
        private const int WsPort = 17891;
        private const int MaxStartAttempts = 20;
        private const double RetryDelaySeconds = 0.5;

        private static HttpServer _httpServer;
        private static WebSocketServer _wsServer;
#if UNITY_EDITOR_WIN
        private static UnityMcp.Editor.IPC.NamedPipeServer _pipeServer;
#elif UNITY_EDITOR_OSX || UNITY_EDITOR_LINUX
        private static UnityMcp.Editor.IPC.UnixSocketServer _unixServer;
#endif
        private static bool _initialized;
        private static bool _shuttingDown;
        private static int _startAttempts;
        private static double _nextRetryTime;

        public static WebSocketServer WebSocketServer => _wsServer;

        static McpServer()
        {
            // Hook shutdown first so we always clean up, even if startup is still retrying.
            AssemblyReloadEvents.beforeAssemblyReload += OnBeforeAssemblyReload;
            EditorApplication.quitting += OnBeforeAssemblyReload;

            // Start as soon as the new domain is ready (static ctor runs right after reload).
            EditorApplication.delayCall += Initialize;
        }

        private static void Initialize()
        {
            if (_initialized || _shuttingDown) return;
            _initialized = true;

            Debug.Log("[MCP] Initializing Unity MCP Server...");

            // Ensure Unity runs in background to keep server responsive
            Application.runInBackground = true;

            McpControllerRegistry.RegisterAll();

            _httpServer = new HttpServer(HttpPort);
            _wsServer = new WebSocketServer(WsPort);

            // Start IPC Server (does not bind a TCP port, cannot conflict)
#if UNITY_EDITOR_WIN
            _pipeServer = new UnityMcp.Editor.IPC.NamedPipeServer();
            _pipeServer.Start();
#elif UNITY_EDITOR_OSX || UNITY_EDITOR_LINUX
            _unixServer = new UnityMcp.Editor.IPC.UnixSocketServer();
            _unixServer.Start();
#endif

            // Initialize Event Broadcaster (for real-time events via WebSocket)
            EventBroadcaster.Initialize();

            // Ports can still be held briefly by the previous domain's sockets after a reload.
            // Retry binding instead of failing permanently.
            _startAttempts = 0;
            TryStartNetworkServers();
            if (!AllNetworkServersRunning())
            {
                EditorApplication.update += RetryStartNetworkServers;
            }
        }

        private static bool AllNetworkServersRunning()
        {
            return (_httpServer?.IsRunning ?? false) && (_wsServer?.IsRunning ?? false);
        }

        private static void TryStartNetworkServers()
        {
            _startAttempts++;
            if (_httpServer != null && !_httpServer.IsRunning) _httpServer.Start();
            if (_wsServer != null && !_wsServer.IsRunning) _wsServer.Start();
            _nextRetryTime = EditorApplication.timeSinceStartup + RetryDelaySeconds;
        }

        private static void RetryStartNetworkServers()
        {
            if (_shuttingDown || AllNetworkServersRunning())
            {
                EditorApplication.update -= RetryStartNetworkServers;
                return;
            }
            if (EditorApplication.timeSinceStartup < _nextRetryTime) return;

            if (_startAttempts >= MaxStartAttempts)
            {
                EditorApplication.update -= RetryStartNetworkServers;
                Debug.LogError($"[MCP] Could not bind MCP ports {HttpPort}/{WsPort} after {_startAttempts} attempts. " +
                               "Another Unity instance or process may be using them.");
                return;
            }

            TryStartNetworkServers();
        }

        private static void OnBeforeAssemblyReload()
        {
            if (_shuttingDown) return;
            _shuttingDown = true;

            Debug.Log("[MCP] Stopping server before assembly reload...");
            EditorApplication.update -= RetryStartNetworkServers;

            // 1) Answer every queued request with a retryable "reloading" error so clients know
            //    the request was not executed (instead of seeing a dropped connection).
            MainThreadDispatcher.Shutdown("Unity is reloading scripts; request was not executed. Retry shortly.");

            // 2) Stop producing events.
            EventBroadcaster.Shutdown();

            // 3) Stop transports (HTTP waits briefly for in-flight responses to flush).
            _httpServer?.Stop();
            _httpServer = null;

            _wsServer?.Stop();
            _wsServer = null;

#if UNITY_EDITOR_WIN
            _pipeServer?.Stop();
            _pipeServer = null;
#elif UNITY_EDITOR_OSX || UNITY_EDITOR_LINUX
            _unixServer?.Stop();
            _unixServer = null;
#endif
        }
    }
}
#endif
