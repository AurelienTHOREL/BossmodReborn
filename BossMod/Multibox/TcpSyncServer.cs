using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;

namespace BossMod;

// Main client TCP server: broadcasts MultiboxSyncState to all connected alt clients.
// Main thread cost is near-zero: Write() just memcpy's the latest state into a buffer and
// wakes a background sender thread, which handles all blocking socket I/O off the UI thread.
// Latest-wins semantics — if the sender is slower than the producer, intermediate frames are
// dropped (safe for state sync since only the newest frame matters).
sealed class TcpSyncServer :
    IMultiboxSyncWriter, IMultiboxAltReportReader, IMultiboxPlanSyncWriter, IMultiboxCmdSyncWriter,
    IMultiboxCdPlanSyncWriter, IMultiboxEncounterConfigSyncWriter
{
    private sealed class ClientEntry(TcpClient client, long cmdVersion)
    {
        public readonly TcpClient Client = client;
        public long SentPlanVersion; // last plan version delivered to this client (0 = none)
        public long SentCmdVersion = cmdVersion; // starts at current version: late joiners never replay old commands
        public long SentCdPlanVersion; // last cd-plan version delivered (0 = none == late joiner)
        public long SentEncCfgVersion; // last encounter-config version delivered (0 = none == late joiner)
    }

    private readonly TcpListener _listener;
    private readonly List<ClientEntry> _clients = [];
    private readonly CancellationTokenSource _cts = new();
    private readonly Thread _acceptThread;
    private readonly Thread _senderThread;
    // Latest-wins mailbox: main thread writes here, sender thread drains
    private readonly byte[] _latestBuffer = new byte[4 + MultiboxSyncState.TotalSize]; // length prefix + payload
    private readonly byte[] _sendBuffer = new byte[4 + MultiboxSyncState.TotalSize];
    private readonly object _latestLock = new();
    private readonly ManualResetEventSlim _latestReady = new(false);
    private bool _latestDirty;
    // Rate limit: cap broadcasts to ~60 Hz so sender thread doesn't hog cycles at high frame rates
    private const int MinSendIntervalTicks = (int)(TimeSpan.TicksPerMillisecond * 16); // ~60 Hz
    private long _lastSendTicks;
    private readonly object _reportLock = new();
    private MultiboxAltReport _altReport;
    // Latest coordination plan message (framed: length prefix + type byte + utf8 json).
    // Versioned so the sender delivers it once per client, including clients that connect later.
    private byte[]? _latestPlanMessage;
    private long _planVersion;
    // Latest one-shot text command (same framing). Versioned so the sender delivers it once per
    // client, but unlike the plan it is never delivered to clients that connect after it was sent.
    private byte[]? _latestCmdMessage;
    private long _cmdVersion;
    // Latest cd-plan batch message (same framing as the plan message). Versioned so the sender
    // delivers it once per client, including clients that connect later (late joiners get the
    // current batch, same semantics as the coordination plan).
    private byte[]? _latestCdPlanMessage;
    private long _cdPlanVersion;
    // Latest encounter-config message (same framing as the plan message). Versioned so the sender
    // delivers it once per client, including clients that connect later - an alt that joins after
    // main entered the fight still lands on main's config.
    private byte[]? _latestEncCfgMessage;
    private long _encCfgVersion;

    public event Action<TcpClient>? OnClientConnected;

    public TcpSyncServer(string address, int port)
    {
        var ip = IPAddress.Parse(address);
        _listener = new TcpListener(ip, port);
        _listener.Start();

        // Write length prefix (constant) into both buffers
        BitConverter.TryWriteBytes(_latestBuffer.AsSpan(0, 4), (uint)MultiboxSyncState.TotalSize);
        BitConverter.TryWriteBytes(_sendBuffer.AsSpan(0, 4), (uint)MultiboxSyncState.TotalSize);

        _acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "MboxTcpAccept" };
        _acceptThread.Start();

        _senderThread = new Thread(SenderLoop) { IsBackground = true, Name = "MboxTcpSender" };
        _senderThread.Start();

        Service.Log($"[MultiboxSync] TCP server listening on {address}:{port}");
    }

    // Called from the main (UI) thread every frame. Must be near-zero cost: never touches sockets.
    public void Write(ref MultiboxSyncState state)
    {
        lock (_latestLock)
        {
            // OR pulse flags from any previously-buffered-but-unsent frame so the rate-limited
            // sender can't coalesce a one-frame pulse away.
            if (_latestDirty)
            {
                ref var pending = ref MemoryMarshal.AsRef<MultiboxSyncState>(_latestBuffer.AsSpan(4));
                state.DiveEndFlags |= pending.DiveEndFlags;
                state.CommandFlags |= pending.CommandFlags;
            }
            MemoryMarshal.Write(_latestBuffer.AsSpan(4), in state);
            _latestDirty = true;
        }
        _latestReady.Set();
    }

    // Called from the main (UI) thread when a coordination plan should be pushed to alts.
    public void Write(string planJson)
    {
        // The client parses a payload of exactly MultiboxSyncState.TotalSize bytes as a legacy
        // raw state frame; pad the json so a typed message can never collide with that size.
        if (1 + Encoding.UTF8.GetByteCount(planJson) == MultiboxSyncState.TotalSize)
            planJson += " ";

        var payload = Encoding.UTF8.GetBytes(planJson);
        var message = new byte[4 + 1 + payload.Length];
        BitConverter.TryWriteBytes(message.AsSpan(0, 4), (uint)(1 + payload.Length));
        message[4] = MultiboxMessageType.CoordinationPlan;
        payload.CopyTo(message.AsSpan(5));

        lock (_latestLock)
        {
            _latestPlanMessage = message;
            ++_planVersion;
        }
        _latestReady.Set();
    }

    // Called from the main (UI) thread when a one-shot text command should be executed on alts.
    public void WriteCommand(string command)
    {
        // Same padding guard as plans: a payload of exactly MultiboxSyncState.TotalSize bytes
        // would be parsed by the client as a legacy raw state frame.
        if (1 + Encoding.UTF8.GetByteCount(command) == MultiboxSyncState.TotalSize)
            command += " ";

        var payload = Encoding.UTF8.GetBytes(command);
        var message = new byte[4 + 1 + payload.Length];
        BitConverter.TryWriteBytes(message.AsSpan(0, 4), (uint)(1 + payload.Length));
        message[4] = MultiboxMessageType.TextCommand;
        payload.CopyTo(message.AsSpan(5));

        lock (_latestLock)
        {
            _latestCmdMessage = message;
            ++_cmdVersion;
        }
        _latestReady.Set();
    }

    // Called from the main (UI) thread when a cd-plan batch should be pushed to alts.
    public bool WriteCdPlanBatch(string batchJson)
    {
        // Same padding guard as plans: a payload of exactly MultiboxSyncState.TotalSize bytes
        // would be parsed by the client as a legacy raw state frame.
        if (1 + Encoding.UTF8.GetByteCount(batchJson) == MultiboxSyncState.TotalSize)
            batchJson += " ";

        var payload = Encoding.UTF8.GetBytes(batchJson);
        const int maxClientFrame = 1024 * 1024; // client rejects/misparses typed frames above this
        if (5 + payload.Length > maxClientFrame)
        {
            Service.Log($"[MultiboxSync] CD-plan batch too large to broadcast " +
                $"({payload.Length} bytes, max {maxClientFrame - 5})");
            return false;
        }

        var message = new byte[4 + 1 + payload.Length];
        BitConverter.TryWriteBytes(message.AsSpan(0, 4), (uint)(1 + payload.Length));
        message[4] = MultiboxMessageType.CdPlanBatch;
        payload.CopyTo(message.AsSpan(5));

        lock (_latestLock)
        {
            _latestCdPlanMessage = message;
            ++_cdPlanVersion;
        }
        _latestReady.Set();
        return true;
    }

    // Called from the main (UI) thread when an encounter config should be pushed to alts.
    public void WriteEncounterConfig(string configJson)
    {
        // Same padding guard as plans: a payload of exactly MultiboxSyncState.TotalSize bytes
        // would be parsed by the client as a legacy raw state frame.
        if (1 + Encoding.UTF8.GetByteCount(configJson) == MultiboxSyncState.TotalSize)
            configJson += " ";

        var payload = Encoding.UTF8.GetBytes(configJson);
        var message = new byte[4 + 1 + payload.Length];
        BitConverter.TryWriteBytes(message.AsSpan(0, 4), (uint)(1 + payload.Length));
        message[4] = MultiboxMessageType.EncounterConfig;
        payload.CopyTo(message.AsSpan(5));

        lock (_latestLock)
        {
            _latestEncCfgMessage = message;
            ++_encCfgVersion;
        }
        _latestReady.Set();
    }

    private void SenderLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                _latestReady.Wait(_cts.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            // Rate limit: if we sent recently, wait out the remainder before consuming
            var elapsedTicks = DateTime.UtcNow.Ticks - _lastSendTicks;
            if (elapsedTicks < MinSendIntervalTicks)
            {
                var remainingMs = (int)((MinSendIntervalTicks - elapsedTicks) / TimeSpan.TicksPerMillisecond);
                if (remainingMs > 0)
                {
                    try { Thread.Sleep(remainingMs); }
                    catch { /* shutdown race */ }
                    if (_cts.IsCancellationRequested)
                        break;
                }
            }

            // Drain latest state atomically into our sender-owned buffer
            bool sendState;
            byte[]? planMessage;
            long planVersion;
            byte[]? cmdMessage;
            long cmdVersion;
            byte[]? cdPlanMessage;
            long cdPlanVersion;
            byte[]? encCfgMessage;
            long encCfgVersion;
            lock (_latestLock)
            {
                sendState = _latestDirty;
                if (sendState)
                {
                    _latestBuffer.AsSpan().CopyTo(_sendBuffer);
                    _latestDirty = false;
                }
                planMessage = _latestPlanMessage;
                planVersion = _planVersion;
                cmdMessage = _latestCmdMessage;
                cmdVersion = _cmdVersion;
                cdPlanMessage = _latestCdPlanMessage;
                cdPlanVersion = _cdPlanVersion;
                encCfgMessage = _latestEncCfgMessage;
                encCfgVersion = _encCfgVersion;
                _latestReady.Reset();
            }
            if (!sendState && planMessage == null && cmdMessage == null && cdPlanMessage == null && encCfgMessage == null)
                continue;

            lock (_clients)
            {
                for (var i = _clients.Count - 1; i >= 0; --i)
                {
                    var entry = _clients[i];
                    try
                    {
                        var stream = entry.Client.GetStream();
                        if (sendState)
                            stream.Write(_sendBuffer);
                        if (planMessage != null && entry.SentPlanVersion != planVersion)
                        {
                            stream.Write(planMessage);
                            entry.SentPlanVersion = planVersion;
                        }
                        if (cmdMessage != null && entry.SentCmdVersion != cmdVersion)
                        {
                            stream.Write(cmdMessage);
                            entry.SentCmdVersion = cmdVersion;
                        }
                        if (cdPlanMessage != null && entry.SentCdPlanVersion != cdPlanVersion)
                        {
                            stream.Write(cdPlanMessage);
                            entry.SentCdPlanVersion = cdPlanVersion;
                        }
                        if (encCfgMessage != null && entry.SentEncCfgVersion != encCfgVersion)
                        {
                            stream.Write(encCfgMessage);
                            entry.SentEncCfgVersion = encCfgVersion;
                        }
                        // Non-blocking read of alt reports from this client
                        ReadAltReport(entry.Client);
                    }
                    catch
                    {
                        try { entry.Client.Dispose(); } catch { }
                        _clients.RemoveAt(i);
                    }
                }
            }

            _lastSendTicks = DateTime.UtcNow.Ticks;
        }
    }

    public bool TryRead(out MultiboxAltReport report)
    {
        lock (_reportLock)
            report = _altReport;
        return true;
    }

    private void ReadAltReport(TcpClient client)
    {
        const int headerSize = 4;
        var slotSize = Marshal.SizeOf<MultiboxAltReportSlot>();
        var expectedPayload = 1 + slotSize; // 1 byte slot index + slot data

        if (client.Available < headerSize + expectedPayload)
            return;

        var stream = client.GetStream();
        Span<byte> lenBuf = stackalloc byte[headerSize];
        stream.ReadExactly(lenBuf);
        var payloadLen = BitConverter.ToUInt32(lenBuf);

        if (payloadLen != (uint)expectedPayload)
        {
            // Unexpected size, drain and skip
            if (payloadLen > 0 && payloadLen < 4096)
            {
                var drain = new byte[(int)payloadLen];
                stream.ReadExactly(drain);
            }
            return;
        }

        Span<byte> payload = stackalloc byte[expectedPayload];
        stream.ReadExactly(payload);

        var slotIndex = payload[0];
        if (slotIndex < MultiboxAltReport.MaxSlots)
        {
            var slot = MemoryMarshal.Read<MultiboxAltReportSlot>(payload[1..]);
            lock (_reportLock)
                _altReport.Slot(slotIndex) = slot;
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
        // Wake the sender thread so it observes cancellation and exits
        _latestReady.Set();

        lock (_clients)
        {
            foreach (var c in _clients)
            {
                try { c.Client.Dispose(); } catch { }
            }
            _clients.Clear();
        }

        _acceptThread.Join(2000);
        _senderThread.Join(2000);
        _latestReady.Dispose();
        _cts.Dispose();
        Service.Log("[MultiboxSync] TCP server disposed");
    }

    private void AcceptLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                var client = _listener.AcceptTcpClient();
                client.NoDelay = true;
                client.SendTimeout = 10; // ms — drop frame rather than stall UI thread
                long cmdVersion;
                lock (_latestLock)
                    cmdVersion = _cmdVersion;
                lock (_clients)
                    _clients.Add(new(client, cmdVersion));
                _latestReady.Set(); // wake the sender so a pending plan message reaches the new client
                OnClientConnected?.Invoke(client);
                Service.Log($"[MultiboxSync] TCP client connected: {client.Client.RemoteEndPoint}");
            }
            catch when (_cts.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Service.Log($"[MultiboxSync] TCP accept error: {ex.Message}");
            }
        }
    }
}
