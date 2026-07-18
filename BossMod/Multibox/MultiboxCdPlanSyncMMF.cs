using System.IO.MemoryMappedFiles;

namespace BossMod;

// MMF side channel for cd-plan batch sync. Layout: [long sequence][int length][utf8 json].
// The sequence is written last so a reader never observes a new sequence with a stale payload;
// the reader re-checks it after reading the payload to reject torn reads.
static class MultiboxCdPlanSyncLayout
{
    public const int TotalSize = 512 * 1024;
    public const int HeaderSize = 12; // long sequence + int length
    public const int MaxPayload = TotalSize - HeaderSize;

    public static string MmfName(string groupName) => $"Global\\BossModReborn_CdPlan_{groupName}";
}

// Main client side: creates the MMF and publishes the latest cd-plan batch
sealed class MultiboxCdPlanSyncMMFWriter : IMultiboxCdPlanSyncWriter
{
    private readonly MemoryMappedFile _mmf;
    private readonly MemoryMappedViewAccessor _accessor;
    private long _sequence;

    public MultiboxCdPlanSyncMMFWriter(string groupName)
    {
        _mmf = MemoryMappedFile.CreateOrOpen(
            MultiboxCdPlanSyncLayout.MmfName(groupName), MultiboxCdPlanSyncLayout.TotalSize);
        _accessor = _mmf.CreateViewAccessor(0, MultiboxCdPlanSyncLayout.TotalSize);
        // continue from existing sequence so a reload doesn't reuse numbers alts already consumed
        _sequence = _accessor.ReadInt64(0);
        Service.Log($"[MultiboxSync] CD-plan sync writer created for group '{groupName}'");
    }

    public bool WriteCdPlanBatch(string batchJson)
    {
        var payload = Encoding.UTF8.GetBytes(batchJson);
        if (payload.Length > MultiboxCdPlanSyncLayout.MaxPayload)
        {
            Service.Log($"[MultiboxSync] CD-plan batch too large to sync " +
                $"({payload.Length} bytes, max {MultiboxCdPlanSyncLayout.MaxPayload})");
            return false;
        }
        _accessor.Write(8, payload.Length);
        _accessor.WriteArray(MultiboxCdPlanSyncLayout.HeaderSize, payload, 0, payload.Length);
        _accessor.Write(0, ++_sequence);
        return true;
    }

    public void Dispose()
    {
        _accessor.Dispose();
        _mmf.Dispose();
        Service.Log("[MultiboxSync] CD-plan sync writer disposed");
    }
}

// Alt client side: opens the MMF and reports each new cd-plan batch exactly once. Unlike the
// command channel, a reader that (re)connects does NOT skip pre-existing content: a late-joining
// alt (or one that reloads) must still receive the current batch.
sealed class MultiboxCdPlanSyncMMFReader : IMultiboxCdPlanSyncReader
{
    private MemoryMappedFile? _mmf;
    private MemoryMappedViewAccessor? _accessor;
    private readonly string _groupName;
    private long _lastSequence;
    private DateTime _nextRetry;

    public MultiboxCdPlanSyncMMFReader(string groupName)
    {
        _groupName = groupName;
        TryOpen();
    }

    public bool TryReadCdPlanBatch(out string batchJson)
    {
        batchJson = "";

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
            if (length <= 0 || length > MultiboxCdPlanSyncLayout.MaxPayload)
            {
                _lastSequence = sequence; // malformed, don't retry it every frame
                return false;
            }

            var payload = new byte[length];
            _accessor.ReadArray(MultiboxCdPlanSyncLayout.HeaderSize, payload, 0, length);
            if (_accessor.ReadInt64(0) != sequence)
                return false; // torn read: writer replaced the batch mid-read, retry next frame

            _lastSequence = sequence;
            batchJson = Encoding.UTF8.GetString(payload);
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
        Service.Log("[MultiboxSync] CD-plan sync reader disposed");
    }

    private void TryOpen()
    {
        try
        {
            _mmf = MemoryMappedFile.OpenExisting(MultiboxCdPlanSyncLayout.MmfName(_groupName));
            _accessor = _mmf.CreateViewAccessor(0, MultiboxCdPlanSyncLayout.TotalSize);
            Service.Log($"[MultiboxSync] CD-plan sync reader connected to group '{_groupName}'");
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
