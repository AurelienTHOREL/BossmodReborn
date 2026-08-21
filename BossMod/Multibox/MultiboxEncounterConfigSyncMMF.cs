using System.IO.MemoryMappedFiles;

namespace BossMod;

// MMF side channel for encounter-specific config sync (Main -> alts). Same torn-read-safe layout
// as plan sync: [long sequence][int length][utf8 json]; the sequence is written last so a reader
// never observes a new sequence with a stale payload, and is re-checked after the payload read.
// Like plan sync (and unlike the command channel), a reader that (re)opens the channel consumes
// whatever is already present, so an alt that joins late or reloads still lands on Main's config.
static class MultiboxEncounterConfigSyncLayout
{
    public const int TotalSize = 64 * 1024;
    public const int HeaderSize = 12; // long sequence + int length
    public const int MaxPayload = TotalSize - HeaderSize;

    public static string MmfName(string groupName) => $"Global\\BossModReborn_EncCfg_{groupName}";
}

// Main client side: creates the MMF and publishes the latest encounter config
sealed class MultiboxEncounterConfigSyncWriter : IMultiboxEncounterConfigSyncWriter
{
    private readonly MemoryMappedFile _mmf;
    private readonly MemoryMappedViewAccessor _accessor;
    private long _sequence;

    public MultiboxEncounterConfigSyncWriter(string groupName)
    {
        _mmf = MemoryMappedFile.CreateOrOpen(MultiboxEncounterConfigSyncLayout.MmfName(groupName), MultiboxEncounterConfigSyncLayout.TotalSize);
        _accessor = _mmf.CreateViewAccessor(0, MultiboxEncounterConfigSyncLayout.TotalSize);
        _sequence = _accessor.ReadInt64(0); // continue from existing sequence so a plugin reload doesn't reuse numbers alts already consumed
        Service.Log($"[MultiboxSync] Encounter config sync writer created for group '{groupName}'");
    }

    public void WriteEncounterConfig(string configJson)
    {
        var payload = Encoding.UTF8.GetBytes(configJson);
        if (payload.Length > MultiboxEncounterConfigSyncLayout.MaxPayload)
        {
            Service.Log($"[MultiboxSync] Encounter config too large to sync ({payload.Length} bytes, max {MultiboxEncounterConfigSyncLayout.MaxPayload})");
            return;
        }
        _accessor.Write(8, payload.Length);
        _accessor.WriteArray(MultiboxEncounterConfigSyncLayout.HeaderSize, payload, 0, payload.Length);
        _accessor.Write(0, ++_sequence);
    }

    public void Dispose()
    {
        _accessor.Dispose();
        _mmf.Dispose();
        Service.Log("[MultiboxSync] Encounter config sync writer disposed");
    }
}

// Alt client side: opens the MMF and reports each new config exactly once
sealed class MultiboxEncounterConfigSyncReader : IMultiboxEncounterConfigSyncReader
{
    private MemoryMappedFile? _mmf;
    private MemoryMappedViewAccessor? _accessor;
    private readonly string _groupName;
    private long _lastSequence;
    private DateTime _nextRetry;

    public MultiboxEncounterConfigSyncReader(string groupName)
    {
        _groupName = groupName;
        TryOpen();
    }

    public bool TryReadEncounterConfig(out string configJson)
    {
        configJson = "";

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
            if (length <= 0 || length > MultiboxEncounterConfigSyncLayout.MaxPayload)
            {
                _lastSequence = sequence; // malformed, don't retry it every frame
                return false;
            }

            var payload = new byte[length];
            _accessor.ReadArray(MultiboxEncounterConfigSyncLayout.HeaderSize, payload, 0, length);
            if (_accessor.ReadInt64(0) != sequence)
                return false; // torn read: writer replaced the config mid-read, retry next frame

            _lastSequence = sequence;
            configJson = Encoding.UTF8.GetString(payload);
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
        Service.Log("[MultiboxSync] Encounter config sync reader disposed");
    }

    private void TryOpen()
    {
        try
        {
            _mmf = MemoryMappedFile.OpenExisting(MultiboxEncounterConfigSyncLayout.MmfName(_groupName));
            _accessor = _mmf.CreateViewAccessor(0, MultiboxEncounterConfigSyncLayout.TotalSize);
            Service.Log($"[MultiboxSync] Encounter config sync reader connected to group '{_groupName}'");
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
