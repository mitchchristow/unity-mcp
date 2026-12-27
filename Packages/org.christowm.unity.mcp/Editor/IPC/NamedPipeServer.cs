#if UNITY_EDITOR && UNITY_EDITOR_WIN
using System;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityMcp.Editor.Networking;

namespace UnityMcp.Editor.IPC
{
    public class NamedPipeServer
    {
        private readonly string _pipeName = "unity-mcp";
        private volatile bool _isRunning;
        private CancellationTokenSource _cts;
        private readonly ConcurrentDictionary<NamedPipeServerStream, byte> _streams = new ConcurrentDictionary<NamedPipeServerStream, byte>();

        public void Start()
        {
            if (_isRunning) return;
            _isRunning = true;
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            Task.Run(() => ListenLoop(token));
            Debug.Log($"[MCP] Named Pipe Server started at \\\\.\\pipe\\{_pipeName}");
        }

        public void Stop()
        {
            _isRunning = false;
            try { _cts?.Cancel(); } catch { }
            foreach (var s in _streams.Keys)
            {
                try { s.Dispose(); } catch { }
            }
            _streams.Clear();
            _cts = null;
        }

        private async Task ListenLoop(CancellationToken ct)
        {
            while (_isRunning && !ct.IsCancellationRequested)
            {
                NamedPipeServerStream stream = null;
                try
                {
                    // Allow multiple concurrent clients so one stuck client can't block others.
                    stream = new NamedPipeServerStream(_pipeName, PipeDirection.InOut,
                        NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    _streams[stream] = 0;

                    await stream.WaitForConnectionAsync(ct).ConfigureAwait(false);

                    var connected = stream;
                    stream = null; // ownership handed to HandleConnection
                    _ = Task.Run(() => HandleConnection(connected, ct));
                }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { if (!_isRunning) break; }
                catch (IOException)
                {
                    await Task.Delay(250).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    if (_isRunning) Debug.LogWarning($"[MCP] Named Pipe error: {ex.Message}");
                    await Task.Delay(1000).ConfigureAwait(false);
                }
                finally
                {
                    if (stream != null)
                    {
                        _streams.TryRemove(stream, out _);
                        try { stream.Dispose(); } catch { }
                    }
                }
            }
        }

        private async Task HandleConnection(NamedPipeServerStream stream, CancellationToken ct)
        {
            try
            {
                using (var reader = new StreamReader(stream, Encoding.UTF8, false, 4096, true))
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false), 4096, true) { AutoFlush = true })
                {
                    while (stream.IsConnected && _isRunning && !ct.IsCancellationRequested)
                    {
                        string line = await reader.ReadLineAsync().ConfigureAwait(false);
                        if (line == null) break;
                        if (line.Length == 0) continue;

                        // Dispatcher always resolves (result, timeout, or retryable reload error).
                        string response = await MainThreadDispatcher.EnqueueAsync(line).ConfigureAwait(false);
                        await writer.WriteLineAsync(response).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception)
            {
                // Client disconnected or server stopping
            }
            finally
            {
                _streams.TryRemove(stream, out _);
                try { if (stream.IsConnected) stream.Disconnect(); } catch { }
                try { stream.Dispose(); } catch { }
            }
        }
    }
}
#endif
