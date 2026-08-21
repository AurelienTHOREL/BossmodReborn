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

// encounter-specific config nodes (Main -> alts): latest-wins, delivered to late joiners so an
// alt that connects or reloads mid-session picks up the config Main is currently running
interface IMultiboxEncounterConfigSyncWriter : IDisposable
{
    void WriteEncounterConfig(string configJson);
}

interface IMultiboxEncounterConfigSyncReader : IDisposable
{
    bool TryReadEncounterConfig(out string configJson);
}

public static class MultiboxMessageType
{
    public const byte SyncState = 0x00;
    public const byte CoordinationPlan = 0x01;
    public const byte TextCommand = 0x02;
    public const byte CdPlanBatch = 0x03;
    public const byte EncounterConfig = 0x04;
}
