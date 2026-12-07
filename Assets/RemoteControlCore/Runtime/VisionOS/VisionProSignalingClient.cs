using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace SuperAnretan.RemoteControl
{
    // Host-side signaling client (Vision Pro -> server) on ClientWebSocket: registers the device and
    // heart-beats, relays SDP offer/answer and ICE, and reconnects with exponential back-off.
    // Vercel force-closes every socket after <=300 s; the server keeps registry and pairing across
    // the gap, so an established WebRTC session is unaffected. All events are raised on the main
    // thread (Update pumps an inbox). Pure C#, so it also runs in the Editor.
    public class VisionProSignalingClient : MonoBehaviour
    {
        // Stable per-install id so the host keeps its identity across restarts.
        private const string DeviceIdPrefKey = "RemoteControl.DeviceId";

        [Header("Config")]
        [SerializeField] private NetworkConfig _networkConfig;
        [SerializeField] private bool _autoConnect = true;

        [Tooltip("Override NetworkConfig.DeviceName for this instance. Leave empty to use the config value.")]
        [SerializeField] private string _deviceNameOverride;

        [Tooltip("Seconds without a main-thread Update after which the heartbeat pauses, so the server drops this host " +
                 "from the list instead of advertising one that cannot answer (offers are dispatched from Update). " +
                 "Resumes with the next Update.")]
        [SerializeField] private float _mainLoopStallSeconds = 3f;

        [Header("Logging")]
        [SerializeField] private StringEventChannel _logChannel;

        public string DeviceId { get; private set; }
        public string DeviceName => string.IsNullOrWhiteSpace(_deviceNameOverride) ? _networkConfig?.DeviceName : _deviceNameOverride;
        public bool IsConnected { get; private set; }
        public string Status { get; private set; } = "available";

        public event Action OnConnected;
        public event Action OnDisconnected;
        public event Action<SignalingMessage> OnOffer;
        public event Action<SignalingMessage> OnIceCandidate;
        // "disconnect" from the paired controller, or from the server on its behalf.
        public event Action<SignalingMessage> OnPeerDisconnect;

        private readonly ConcurrentQueue<SignalingMessage> _inbox = new();
        private readonly SemaphoreSlim _sendLock = new(1, 1);
        private CancellationTokenSource _cts;
        private ClientWebSocket _socket;
        // Incremented per Connect(); events from an older run loop are ignored on dispatch.
        private int _generation;
        // Milliseconds (monotonic) of the last Update; read from the connection loop's threads.
        private long _lastMainLoopTick;

        private const int RegistrationTimeoutMs = 10000;
        // A socket that registered and held this long counts as healthy and resets the reconnect back-off.
        private const int StableSocketMs = 10000;

        // Per socket, so a run loop that is still unwinding cannot mark its successor registered.
        private sealed class Registration
        {
            public volatile bool Acked;
        }

        private static long NowMs => Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency;

        // The heartbeat and the reconnect run on thread-pool threads and keep going while the player loop is
        // paused (background) or blocked (no frames rendered): the server would list a host that never
        // dispatches its inbox, and every offer would time out.
        private bool MainLoopAlive =>
            NowMs - Volatile.Read(ref _lastMainLoopTick) < (long)(Math.Max(_mainLoopStallSeconds, 1f) * 1000f);

        private void Awake()
        {
            DeviceId = PlayerPrefs.GetString(DeviceIdPrefKey, string.Empty);
            if (string.IsNullOrEmpty(DeviceId))
            {
                DeviceId = Guid.NewGuid().ToString("N");
                PlayerPrefs.SetString(DeviceIdPrefKey, DeviceId);
                PlayerPrefs.Save();
            }
        }

        private void Start()
        {
            if (_autoConnect) Connect();
        }

        private void OnDisable() => Disconnect();

        private void Update()
        {
            Volatile.Write(ref _lastMainLoopTick, NowMs);
            while (_inbox.TryDequeue(out var msg)) Dispatch(msg);
        }

        // ───────── Public API ─────────

        public void Connect()
        {
            if (_cts != null) return;
            if (_networkConfig == null || string.IsNullOrWhiteSpace(_networkConfig.SignalingServerUrl))
            {
                Log("[Signaling] ERROR — NetworkConfig.SignalingServerUrl not set.");
                return;
            }

            _cts = new CancellationTokenSource();
            _generation++;
            Volatile.Write(ref _lastMainLoopTick, NowMs);
            _ = RunAsync(_cts.Token, _generation);
        }

        public void Disconnect()
        {
            if (_cts == null) return;
            _cts.Cancel();
            _cts.Dispose();
            _cts = null;
            try { _socket?.Abort(); } catch { /* ignore */ }
            _socket = null;
            if (IsConnected)
            {
                IsConnected = false;
                OnDisconnected?.Invoke();
            }
        }

        public void SetStatus(string status)
        {
            Status = status;
            Send(new SignalingMessage { type = "set-status", status = status });
        }

        public void SendAnswer(string targetId, string sessionId, string sdp)
        {
            Log("[Signaling] SDP answer sent");
            Send(new SignalingMessage { type = "answer", targetId = targetId, sessionId = sessionId, sdp = sdp });
        }

        public void SendIceCandidate(string targetId, string sessionId, string candidate, string sdpMid, int sdpMLineIndex)
        {
            Send(new SignalingMessage
            {
                type = "ice-candidate", targetId = targetId, sessionId = sessionId,
                candidate = candidate, sdpMid = sdpMid ?? string.Empty, sdpMLineIndex = sdpMLineIndex
            });
        }

        public void SendDisconnect(string targetId, string reason)
        {
            Send(new SignalingMessage { type = "disconnect", targetId = targetId, reason = reason });
        }

        // ───────── Connection loop (background) ─────────

        private async Task RunAsync(CancellationToken ct, int generation)
        {
            // The token is a shared secret, so log the URL without it.
            var uri = new Uri(_networkConfig.SignalingConnectUrl);
            string displayUrl = _networkConfig.SignalingServerUrl;
            float heartbeat = Mathf.Max(0.5f, _networkConfig.HeartbeatInterval);
            float deviceTimeout = _networkConfig.DeviceTimeout;
            int delayMs = 1000;

            while (!ct.IsCancellationRequested)
            {
                // Registering from a stalled loop would only advertise a deaf host.
                while (!MainLoopAlive && !ct.IsCancellationRequested)
                {
                    try { await Task.Delay(500, ct); } catch (OperationCanceledException) { break; }
                }
                if (ct.IsCancellationRequested) break;

                var ws = new ClientWebSocket();
                var registration = new Registration();
                long openedAt = 0;
                _socket = ws;
                try
                {
                    Enqueue("__log", $"[Signaling] Connecting to {displayUrl}", generation);
                    await ws.ConnectAsync(uri, ct);
                    openedAt = NowMs;
                    Enqueue("__open", null, generation);

                    await SendAsync(ws, new SignalingMessage
                    {
                        type = "register-device",
                        deviceId = DeviceId,
                        deviceName = DeviceName,
                        platform = PlatformName(),
                        status = Status,
                        deviceTimeout = deviceTimeout
                    }, ct);

                    using var loopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var heartbeatTask = HeartbeatAsync(ws, registration, heartbeat, loopCts.Token, generation);
                    await ReceiveLoopAsync(ws, registration, loopCts.Token, generation);
                    loopCts.Cancel();
                    try { await heartbeatTask; } catch { /* cancelled */ }
                }
                catch (OperationCanceledException) { }
                catch (Exception e)
                {
                    Enqueue("__log", $"[Signaling] Connection error: {e.Message}", generation);
                }
                finally
                {
                    try { ws.Dispose(); } catch { /* ignore */ }
                    if (_socket == ws) _socket = null;
                    Enqueue("__closed", null, generation);
                }

                if (ct.IsCancellationRequested) break;
                // Back-off resets only after a socket that registered and held: a server that accepts the
                // socket and then fails or drops the registration would otherwise be retried every second.
                if (registration.Acked && NowMs - openedAt >= StableSocketMs) delayMs = 1000;
                Enqueue("__log", $"[Signaling] Reconnect in {delayMs / 1000f:0.#}s", generation);
                try { await Task.Delay(delayMs, ct); } catch (OperationCanceledException) { break; }
                delayMs = Math.Min(delayMs * 2, 10000);
            }
        }

        private async Task ReceiveLoopAsync(ClientWebSocket ws, Registration registration, CancellationToken ct, int generation)
        {
            var buffer = new byte[16 * 1024];
            using var accumulator = new MemoryStream();

            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                accumulator.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        // Server-initiated close: surface the reason ("replaced", "unauthorized", ...).
                        string why = string.IsNullOrEmpty(ws.CloseStatusDescription) ? ws.CloseStatus?.ToString() : ws.CloseStatusDescription;
                        if (!string.IsNullOrEmpty(why)) Enqueue("__log", $"[Signaling] Server closed the socket: {why}", generation);
                        return;
                    }
                    accumulator.Write(buffer, 0, result.Count);
                    if (accumulator.Length > 1024 * 1024) throw new InvalidDataException("Signaling message too large");
                }
                while (!result.EndOfMessage);

                var json = Encoding.UTF8.GetString(accumulator.GetBuffer(), 0, (int)accumulator.Length);
                var msg = SignalingMessage.FromJson(json);
                if (msg != null && !string.IsNullOrEmpty(msg.type))
                {
                    msg.generation = generation;
                    _inbox.Enqueue(msg);

                    if (msg.type == "registered") registration.Acked = true;
                    else if (msg.type == "error" && RegistrationLost(registration, msg.message))
                    {
                        // Registration happens once per socket: an unregistered one is invisible to
                        // controllers and its paired controller is told the host timed out.
                        Enqueue("__log", "[Signaling] Not registered on this socket — reconnecting to register again.", generation);
                        return;
                    }
                }
            }
        }

        private static bool RegistrationLost(Registration registration, string error) =>
            error == "not-registered" || (error == "server-unavailable" && !registration.Acked);

        private async Task HeartbeatAsync(ClientWebSocket ws, Registration registration, float intervalSeconds, CancellationToken ct, int generation)
        {
            var hb = new SignalingMessage { type = "heartbeat" };
            bool paused = false;
            long openedAt = NowMs;
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                await Task.Delay(TimeSpan.FromSeconds(intervalSeconds), ct);
                if (!registration.Acked && NowMs - openedAt > RegistrationTimeoutMs)
                {
                    Enqueue("__log", "[Signaling] No registration ack from the server — reconnecting.", generation);
                    try { ws.Abort(); } catch { /* ignore */ }
                    return;
                }
                if (!MainLoopAlive)
                {
                    // The socket stays open; the server drops the registry entry after deviceTimeout and the
                    // first heartbeat after the stall puts it back.
                    if (!paused) Enqueue("__log", "[Signaling] Main loop stalled — heartbeat paused until it runs again.", generation);
                    paused = true;
                    continue;
                }
                if (paused) Enqueue("__log", "[Signaling] Main loop running again — heartbeat resumed.", generation);
                paused = false;
                await SendAsync(ws, hb, ct);
            }
        }

        private void Send(SignalingMessage msg)
        {
            var ws = _socket;
            if (ws == null || ws.State != WebSocketState.Open)
            {
                Log($"[Signaling] Cannot send '{msg.type}' — not connected.");
                return;
            }
            _ = SendAsync(ws, msg, _cts?.Token ?? CancellationToken.None);
        }

        private async Task SendAsync(ClientWebSocket ws, SignalingMessage msg, CancellationToken ct)
        {
            var bytes = Encoding.UTF8.GetBytes(msg.ToJson());
            await _sendLock.WaitAsync(ct);
            try
            {
                if (ws.State == WebSocketState.Open)
                    await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, ct);
            }
            catch (Exception e)
            {
                Enqueue("__log", $"[Signaling] Send failed: {e.Message}", _generation);
            }
            finally
            {
                _sendLock.Release();
            }
        }

        // ───────── Main-thread dispatch ─────────

        private void Enqueue(string type, string payload, int generation) =>
            _inbox.Enqueue(new SignalingMessage { type = type, message = payload, generation = generation });

        private void Dispatch(SignalingMessage msg)
        {
            // A cancelled run loop may still flush its "__closed"/messages after a newer Connect().
            if (msg.generation != _generation) return;

            switch (msg.type)
            {
                case "__log":
                    Log(msg.message);
                    break;

                case "__open":
                    IsConnected = true;
                    Log($"[Signaling] Connected — registering \"{DeviceName}\" ({DeviceId})");
                    OnConnected?.Invoke();
                    break;

                case "__closed":
                    if (!IsConnected) break;
                    IsConnected = false;
                    Log("[Signaling] Disconnected.");
                    OnDisconnected?.Invoke();
                    break;

                case "registered":
                    Log($"[Signaling] Registered as \"{DeviceName}\" — waiting for controller.");
                    break;

                case "offer":
                    Log($"[Signaling] SDP offer received from {msg.fromId}");
                    OnOffer?.Invoke(msg);
                    break;

                case "ice-candidate":
                    OnIceCandidate?.Invoke(msg);
                    break;

                case "disconnect":
                    Log($"[Signaling] Peer disconnect from {msg.fromId} ({msg.reason})");
                    OnPeerDisconnect?.Invoke(msg);
                    break;

                case "error":
                    Log(msg.message == "unauthorized"
                        ? "[Signaling] ERROR — server rejected the connection: unauthorized. Check NetworkConfig.SignalingToken against the server's ROOM_TOKEN."
                        : $"[Signaling] Server error: {msg.message}");
                    break;
            }
        }

        private static string PlatformName()
        {
#if UNITY_VISIONOS
            return "visionOS";
#else
            return Application.platform.ToString();
#endif
        }

        private void Log(string message) => _logChannel?.Raise(message);
    }
}
