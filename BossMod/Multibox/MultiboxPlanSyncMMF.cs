using System.IO.MemoryMappedFiles;

namespace BossMod;

// MMF side channel for coordination plan sync. Layout: [long sequence][int length][utf8 json].
// The sequence is written last so a reader never observes a new sequence with a stale payload;
// the reader re-checks it after reading the payload to reject torn reads.
static class MultiboxPlanSyncLayout
{
    public const int TotalSize = 64 * 1024;
    public const int HeaderSize = 12; // long sequence + int length
    public const int MaxPayload = TotalSize - HeaderSize;

    public static string MmfName(string groupName) => $"Global\\BossModReborn_CoordPlan_{groupName}";
}

// Main client side: creates the MMF and publishes the latest plan
sealed class MultiboxPlanSyncWriter : IMultiboxPlanSyncWriter
{
    private readonly MemoryMappedFile _mmf;
    private readonly MemoryMappedViewAccessor _accessor;
    private long _sequence;

    public MultiboxPlanSyncWriter(string groupName)
    {
        _mmf = MemoryMappedFile.CreateOrOpen(MultiboxPlanSyncLayout.MmfName(groupName), MultiboxPlanSyncLayout.TotalSize);
        _accessor = _mmf.CreateViewAccessor(0, MultiboxPlanSyncLayout.TotalSize);
        _sequence = _accessor.ReadInt64(0); // continue from existing sequence so a plugin reload doesn't reuse numbers alts already consumed
        Service.Log($"[MultiboxSync] Plan sync writer created for group '{groupName}'");
    }

    public void Write(string planJson)
    {
        var payload = Encoding.UTF8.GetBytes(planJson);
        if (payload.Length > MultiboxPlanSyncLayout.MaxPayload)
        {
            Service.Log($"[MultiboxSync] Coordination plan too large to sync ({payload.Length} bytes, max {MultiboxPlanSyncLayout.MaxPayload})");
            return;
        }
        _accessor.Write(8, payload.Length);
        _accessor.WriteArray(MultiboxPlanSyncLayout.HeaderSize, payload, 0, payload.Length);
        _accessor.Write(0, ++_sequence);
    }

    public void Dispose()
    {
        _accessor.Dispose();
        _mmf.Dispose();
        Service.Log("[MultiboxSync] Plan sync writer disposed");
    }
}

// Alt client side: opens the MMF and reports each new plan exactly once
sealed class MultiboxPlanSyncReader : IMultiboxPlanSyncReader
{
    private MemoryMappedFile? _mmf;
    private MemoryMappedViewAccessor? _accessor;
    private readonly string _groupName;
    private long _lastSequence;
    private DateTime _nextRetry;

    public MultiboxPlanSyncReader(string groupName)
    {
        _groupName = groupName;
        TryOpen();
    }

    public bool TryRead(out string planJson)
    {
        planJson = "";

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
            if (length <= 0 || length > MultiboxPlanSyncLayout.MaxPayload)
            {
                _lastSequence = sequence; // malformed, don't retry it every frame
                return false;
            }

            var payload = new byte[length];
            _accessor.ReadArray(MultiboxPlanSyncLayout.HeaderSize, payload, 0, length);
            if (_accessor.ReadInt64(0) != sequence)
                return false; // torn read: writer replaced the plan mid-read, retry next frame

            _lastSequence = sequence;
            planJson = Encoding.UTF8.GetString(payload);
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
        Service.Log("[MultiboxSync] Plan sync reader disposed");
    }

    private void TryOpen()
    {
        try
        {
            _mmf = MemoryMappedFile.OpenExisting(MultiboxPlanSyncLayout.MmfName(_groupName));
            _accessor = _mmf.CreateViewAccessor(0, MultiboxPlanSyncLayout.TotalSize);
            Service.Log($"[MultiboxSync] Plan sync reader connected to group '{_groupName}'");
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
