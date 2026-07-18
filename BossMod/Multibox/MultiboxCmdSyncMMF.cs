using System.IO.MemoryMappedFiles;

namespace BossMod;

// MMF side channel for one-shot in-game text commands (Main -> alts). Same torn-read-safe
// layout as plan sync: [long sequence][int length][utf8 command]; the sequence is written last
// so a reader never observes a new sequence with a stale payload.
// Unlike plan sync, a reader that (re)opens the channel skips whatever is already present, so
// an alt that reloads (or joins late) never re-executes the last command.
static class MultiboxCmdSyncLayout
{
    public const int TotalSize = 4096;
    public const int HeaderSize = 12; // long sequence + int length
    public const int MaxPayload = TotalSize - HeaderSize;

    public static string MmfName(string groupName) => $"Global\\BossModReborn_CmdSync_{groupName}";
}

// Main client side: creates the MMF and publishes the latest command
sealed class MultiboxCmdSyncWriter : IMultiboxCmdSyncWriter
{
    private readonly MemoryMappedFile _mmf;
    private readonly MemoryMappedViewAccessor _accessor;
    private long _sequence;

    public MultiboxCmdSyncWriter(string groupName)
    {
        _mmf = MemoryMappedFile.CreateOrOpen(MultiboxCmdSyncLayout.MmfName(groupName), MultiboxCmdSyncLayout.TotalSize);
        _accessor = _mmf.CreateViewAccessor(0, MultiboxCmdSyncLayout.TotalSize);
        _sequence = _accessor.ReadInt64(0); // continue from existing sequence so a plugin reload doesn't reuse numbers alts already consumed
        Service.Log($"[MultiboxSync] Command sync writer created for group '{groupName}'");
    }

    public void WriteCommand(string command)
    {
        var payload = Encoding.UTF8.GetBytes(command);
        if (payload.Length > MultiboxCmdSyncLayout.MaxPayload)
        {
            Service.Log($"[MultiboxSync] Command too large to sync ({payload.Length} bytes, max {MultiboxCmdSyncLayout.MaxPayload})");
            return;
        }
        _accessor.Write(8, payload.Length);
        _accessor.WriteArray(MultiboxCmdSyncLayout.HeaderSize, payload, 0, payload.Length);
        _accessor.Write(0, ++_sequence);
    }

    public void Dispose()
    {
        _accessor.Dispose();
        _mmf.Dispose();
        Service.Log("[MultiboxSync] Command sync writer disposed");
    }
}

// Alt client side: opens the MMF and reports each new command exactly once
sealed class MultiboxCmdSyncReader : IMultiboxCmdSyncReader
{
    private MemoryMappedFile? _mmf;
    private MemoryMappedViewAccessor? _accessor;
    private readonly string _groupName;
    private long _lastSequence;
    private DateTime _nextRetry;

    public MultiboxCmdSyncReader(string groupName)
    {
        _groupName = groupName;
        TryOpen();
    }

    public bool TryReadCommand(out string command)
    {
        command = "";

        if (_accessor == null)
        {
            if (DateTime.UtcNow < _nextRetry)
                return false;
            TryOpen();
            if (_accessor == null)
                return false;
        }

        try
        {
            var sequence = _accessor.ReadInt64(0);
            if (sequence == _lastSequence)
                return false;

            var length = _accessor.ReadInt32(8);
            if (length <= 0 || length > MultiboxCmdSyncLayout.MaxPayload)
            {
                _lastSequence = sequence; // malformed, don't retry it every frame
                return false;
            }

            var payload = new byte[length];
            _accessor.ReadArray(MultiboxCmdSyncLayout.HeaderSize, payload, 0, length);
            if (_accessor.ReadInt64(0) != sequence)
                return false; // torn read: writer replaced the command mid-read, retry next frame

            _lastSequence = sequence;
            command = Encoding.UTF8.GetString(payload);
            return true;
        }
        catch
        {
            Close();
            return false;
        }
    }

    public void Dispose()
    {
        Close();
        Service.Log("[MultiboxSync] Command sync reader disposed");
    }

    private void TryOpen()
    {
        try
        {
            _mmf = MemoryMappedFile.OpenExisting(MultiboxCmdSyncLayout.MmfName(_groupName));
            _accessor = _mmf.CreateViewAccessor(0, MultiboxCmdSyncLayout.TotalSize);
            _lastSequence = _accessor.ReadInt64(0); // skip any command published before we connected
            Service.Log($"[MultiboxSync] Command sync reader connected to group '{_groupName}'");
        }
        catch
        {
            Close();
            _nextRetry = DateTime.UtcNow.AddSeconds(2);
        }
    }

    private void Close()
    {
        _accessor?.Dispose();
        _accessor = null;
        _mmf?.Dispose();
        _mmf = null;
    }
}
