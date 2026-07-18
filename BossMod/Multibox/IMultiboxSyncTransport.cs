namespace BossMod;

interface IMultiboxSyncWriter : IDisposable
{
    void Write(ref MultiboxSyncState state);
}

interface IMultiboxSyncReader : IDisposable
{
    bool TryRead(out MultiboxSyncState state);
}

interface IMultiboxAltReportWriter : IDisposable
{
    void Write(ref MultiboxAltReportSlot slot, int slotIndex);
}

interface IMultiboxAltReportReader : IDisposable
{
    bool TryRead(out MultiboxAltReport report);
}

// side channel for variable-size payloads (coordination plan JSON) that don't fit the
// fixed-size per-frame sync state; latest-wins semantics, delivered at most once per Write
interface IMultiboxPlanSyncWriter : IDisposable
{
    void Write(string planJson);
}

interface IMultiboxPlanSyncReader : IDisposable
{
    bool TryRead(out string planJson);
}

// side channel for one-shot in-game text commands (Main -> alts); latest-wins, delivered at
// most once, and never replayed to alts that connect (or reload) after the command was sent
interface IMultiboxCmdSyncWriter : IDisposable
{
    void WriteCommand(string command);
}

interface IMultiboxCmdSyncReader : IDisposable
{
    bool TryReadCommand(out string command);
}

// cd-plan batches: latest-wins like plans, delivered to late joiners (SentCdPlanVersion starts 0)
public interface IMultiboxCdPlanSyncWriter : IDisposable
{
    // returns false when the batch was rejected (oversize for the transport) instead of queued
    bool WriteCdPlanBatch(string batchJson);
}

public interface IMultiboxCdPlanSyncReader : IDisposable
{
    bool TryReadCdPlanBatch(out string batchJson);
}

public static class MultiboxMessageType
{
    public const byte SyncState = 0x00;
    public const byte CoordinationPlan = 0x01;
    public const byte TextCommand = 0x02;
    public const byte CdPlanBatch = 0x03;
}
