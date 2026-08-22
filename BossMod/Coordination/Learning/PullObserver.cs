using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

// OpBuffer is exercised directly from BossMod.Tests (Task 14 brief: "extract as internal sealed
// class... test begin/add/take"); this is the only cross-assembly internals grant in the codebase
// so far, scoped to the test project only.
[assembly: InternalsVisibleTo("BossMod.Tests")]

namespace BossMod.Coordination.Learning;

// pure op-collection buffer for one pull: seeded with the world's CompareToInitial() snapshot at
// ModuleActivated (the ReplayRecorder.cs:327-335 idiom), then every live op until ModuleDeactivated
// hands the whole run to PullObserver for background replay. No policy here - just ordering.
internal sealed class OpBuffer
{
    private readonly List<WorldState.Operation> _ops = [];

    public bool Active { get; private set; }

    public void Begin(IEnumerable<WorldState.Operation> initialOps)
    {
        _ops.Clear();
        _ops.AddRange(initialOps);
        Active = true;
    }

    public void Add(WorldState.Operation op)
    {
        if (Active)
            _ops.Add(op);
    }

    public List<WorldState.Operation> TakeAll()
    {
        var result = new List<WorldState.Operation>(_ops);
        _ops.Clear();
        Active = false;
        return result;
    }
}

// integration glue for the coordination-learning pipeline (spec 2026-07-17-coordination-learning-
// design.md par.2): buffers one pull's ops, then off the main thread rebuilds a Replay and runs it
// through WipeAnalyzer/HintCoverageAnalyzer/PlanPatcher - the tested Phase A units make every
// decision, this class only wires them together and owns the threading contract (par.4):
//   - buffering runs on the main/framework thread (ModuleActivated/ModuleDeactivated/ws.Modified
//     handlers); a failure there logs, drops the buffer and disables learning for the rest of the
//     session (a bad buffer must never be analyzed).
//   - analysis runs on a background Task; any exception is caught, logged and the pull's
//     observations are lost - the plugin keeps running.
//   - the result is handed back to the main thread through a single Interlocked-swapped pending
//     slot; Update() (polled by the framework tick - wired in Task 15) is the only place that ever
//     touches CoordinationManager/Database, and it re-checks the selected plan reference (CAS)
//     before patching, since the plan can change while analysis was running.
public sealed class PullObserver : IDisposable
{
    private sealed record class PullContext(Type ModuleType, uint OID, List<WorldState.Operation> Ops,
        Dictionary<ulong, int> RoleByInstance, Dictionary<ulong, PartyRolesConfig.Assignment> AssignmentByInstance,
        WPos ArenaCenter, float ArenaRadius, ulong QPF, string GameVersion, CoordinationPlan? PlanSnapshot);

    private sealed record class PendingResult(Type ModuleType, CoordinationPlan? PlanSnapshot, AnalysisResult Result);

    private readonly WorldState _ws;
    private readonly EventSubscriptions _subscriptions;
    private readonly OpBuffer _buffer = new();
    private readonly SheetShapeProvider _shapes = new();

    private Type? _activeModuleType;
    private uint _activeOID;
    private Dictionary<ulong, int> _roleByInstance = [];
    private Dictionary<ulong, PartyRolesConfig.Assignment> _assignmentByInstance = [];
    private WPos _arenaCenter;
    private float _arenaRadius;
    private bool _sessionDisabled;

    private PendingResult? _pending;
    private int _analysisInFlight; // 0/1 via Interlocked: at most one background analysis at a time

    // fired on the MAIN thread (from Update()) once per analysed pull, so the host can surface what
    // learning did. The plan argument is non-null only when a patch actually landed, which is also
    // when Task 15 pushes it to multibox alts the way the editor's manual patches are synced.
    public event Action<CoordinationPlan?, LearningReport>? PullAnalyzed;

    public PullObserver(WorldState ws, BossModuleManager mgr)
    {
        _ws = ws;
        _subscriptions = new(
            mgr.ModuleActivated.Subscribe(OnActivated),
            mgr.ModuleDeactivated.Subscribe(OnDeactivated),
            ws.Modified.Subscribe(OnOp));
    }

    public void Dispose() => _subscriptions.Dispose();

    // polled by the framework tick (Task 15); applies at most one completed background analysis
    // per call, entirely on the calling (main) thread
    public void Update()
    {
        var pending = Interlocked.Exchange(ref _pending, null);
        if (pending == null)
            return;
        try
        {
            ApplyPending(pending);
        }
        catch (Exception ex)
        {
            Service.Log($"[Learning] failed to apply learned patch for {pending.ModuleType}: {ex}");
        }
    }

    private void OnActivated(BossModule module)
    {
        if (_sessionDisabled || !Service.Config.Get<CoordinationConfig>().EnableLearning)
            return;
        try
        {
            var (roles, assignmentByInstance) = CaptureRoles(module);
            var initialOps = _ws.CompareToInitial();
            foreach (var op in initialOps)
                op.Timestamp = _ws.CurrentTime;

            _activeModuleType = module.GetType();
            _activeOID = module.PrimaryActor.OID;
            _roleByInstance = roles;
            _assignmentByInstance = assignmentByInstance;
            _arenaCenter = module.Center;
            _arenaRadius = module.Bounds.Radius;
            _buffer.Begin(initialOps);
        }
        catch (Exception ex)
        {
            Service.Log($"[Learning] failed to start buffering for {module.GetType()}: {ex}");
            _buffer.TakeAll();
            _sessionDisabled = true;
        }
    }

    private void OnOp(WorldState.Operation op)
    {
        try
        {
            _buffer.Add(op);
        }
        catch (Exception ex)
        {
            Service.Log($"[Learning] failed to buffer op for {_activeModuleType}: {ex}");
            _buffer.TakeAll();
            _sessionDisabled = true;
        }
    }

    private void OnDeactivated(BossModule module)
    {
        if (!_buffer.Active || module.GetType() != _activeModuleType)
            return;
        var ops = _buffer.TakeAll();
        if (ops.Count == 0)
            return;

        // serialize analyses: a fast re-pull while the previous analysis is still running (or its
        // result unconsumed) would race two Load/mutate/Save cycles on the same store JSON and
        // silently drop one _pending result - drop THIS pull's buffer instead (re-pulls take
        // minutes, analysis takes seconds, so this is rare; one pull's observations are acceptable
        // to lose). Pending is checked first so the in-flight flag is only claimed when we proceed.
        if (Volatile.Read(ref _pending) != null || Interlocked.CompareExchange(ref _analysisInFlight, 1, 0) != 0)
        {
            Service.Log($"[Learning] skipping analysis for this pull of {_activeModuleType} (previous still pending)");
            return;
        }

        var ctx = new PullContext(_activeModuleType!, _activeOID, ops, _roleByInstance, _assignmentByInstance,
            _arenaCenter, _arenaRadius, _ws.QPF, _ws.GameVersion, CoordinationManager.SelectedPlan(_activeModuleType!));
        Task.Run(() => RunAnalysis(ctx));
    }

    // background thread: never touches CoordinationManager/Database, never throws
    private void RunAnalysis(PullContext ctx)
    {
        try
        {
            using var builder = new ReplayBuilder("pending-pull");
            builder.Start(ctx.QPF, ctx.GameVersion);
            foreach (var op in ctx.Ops)
                builder.AddOp(op);
            var replay = builder.Finish();

            var enc = replay.Encounters.Find(e => e.OID == ctx.OID);
            if (enc == null)
            {
                Service.Log($"[Learning] no encounter reconstructed for {ctx.ModuleType} - dropping this pull's observations");
                return;
            }

            // FindDeaths/Extract run twice per pull (here for the coverage queries, again inside
            // WipeAnalyzer.Analyze) - inherited from WipeAnalyzer's API, which takes no
            // precomputed observations; follow-up candidate if profiling ever shows it matters
            var deaths = DeathAnalysis.FindDeaths(replay, enc, ctx.RoleByInstance);
            var observations = CastExtraction.Extract(replay, enc, ctx.RoleByInstance, deaths, ctx.ArenaCenter);
            var queries = BuildCoverageQueries(observations, ctx.RoleByInstance);
            var moduleCovered = HintCoverageAnalyzer.Reconstruct(ctx.Ops, ctx.QPF, ctx.GameVersion, queries,
                ctx.AssignmentByInstance);

            var storePath = StorePathFor(ctx.ModuleType);
            var store = LearningStore.Load(storePath);
            var input = new AnalysisInput(replay, enc, ctx.PlanSnapshot, ctx.RoleByInstance, moduleCovered,
                _shapes, ctx.ArenaCenter, ctx.ArenaRadius);
            var result = WipeAnalyzer.Analyze(input, store);

            if (!store.Save(storePath))
            {
                Service.Log($"[Learning] failed to save learning store for {ctx.ModuleType} - skipping patch application");
                return;
            }

            Interlocked.Exchange(ref _pending, new PendingResult(ctx.ModuleType, ctx.PlanSnapshot, result));
        }
        catch (Exception ex)
        {
            Service.Log($"[Learning] background analysis failed for {ctx.ModuleType}: {ex}");
        }
        finally
        {
            Volatile.Write(ref _analysisInFlight, 0);
        }
    }

    // main thread only: CAS against the live selected plan, then persist -> sync-notify (par.2.4).
    // Every pull leaves a changelog entry and fires PullAnalyzed, including the pulls that change
    // nothing - a silent no-op was indistinguishable from learning being switched off.
    private void ApplyPending(PendingResult pending)
    {
        Service.Log($"[Learning] applying analysis result for {pending.ModuleType}: " +
            $"{pending.Result.Adjustments.Count} adjustments, {pending.Result.Warnings.Count} warnings, {pending.Result.MechanicsObserving} observing");

        var rejected = new List<string>();
        var patched = TryPatch(pending, rejected);
        var report = LearningReport.From(pending.Result, rejected);
        RecordChangelog(pending, report, patched != null, rejected);
        PullAnalyzed?.Invoke(patched, report);
    }

    private CoordinationPlan? TryPatch(PendingResult pending, List<string> rejected)
    {
        var current = CoordinationManager.SelectedPlan(pending.ModuleType);
        if (!ReferenceEquals(current, pending.PlanSnapshot))
        {
            rejected.Add("the selected plan changed while analysis was running - patch dropped, observations kept");
            return null;
        }
        if (current == null)
        {
            if (pending.Result.Adjustments.Count > 0)
                rejected.Add($"no coordination plan is selected for {pending.ModuleType.Name} - nothing to patch (select one via /bmr coord)");
            return null;
        }
        if (pending.Result.Adjustments.Count == 0)
            return null;

        var patched = PlanPatcher.Apply(current, pending.Result.Adjustments, _ws, rejected);
        if (patched == null)
        {
            Service.Log($"[Learning] patch rejected for {pending.ModuleType}: {string.Join("; ", rejected)}");
            return null;
        }
        if (CoordinationManager.Database is not { } db || !db.TryModifyPlan(current, patched))
        {
            rejected.Add($"failed to persist the patched plan for {pending.ModuleType.Name}");
            Service.Log($"[Learning] failed to persist learned patch for {pending.ModuleType}");
            return null;
        }
        return patched;
    }

    // `rejected` rather than report.Messages: Messages already contains the warnings, which the
    // changelog renders in their own section
    private static void RecordChangelog(PendingResult pending, LearningReport report, bool applied, List<string> rejected)
    {
        var entry = new ChangelogEntry(DateTime.Now, "live pull", pending.ModuleType.Name, applied,
            report.NewEntries, report.Refined, report.Disabled, report.Observing,
            pending.Result.DeathsObserved, pending.Result.DeathsAttributed,
            pending.Result.Notes, pending.Result.Warnings, rejected);
        LearningChangelog.Append(LearningPaths.ChangelogFor(LearningDir(), pending.ModuleType), entry);
    }

    // spec par.2.1: one coverage query per role that died to an observed cast, so
    // HintCoverageAnalyzer can classify each death as module-covered or a genuine plan gap.
    // Cast.Time.End (the cast's real animation-end timestamp) stands in for the exact resolve time -
    // within HintCoverageAnalyzer's match window (CastExtraction.ResolveMatchEarlySec/LateSec) of it -
    // since CastObservation only carries state-relative floats for the resolve itself.
    private static List<CoverageQuery> BuildCoverageQueries(List<CastObservation> observations,
        Dictionary<ulong, int> roleByInstance)
    {
        var instanceByRole = new Dictionary<int, ulong>();
        foreach (var (instanceId, role) in roleByInstance)
            instanceByRole.TryAdd(role, instanceId);

        var queries = new List<CoverageQuery>();
        foreach (var obs in observations)
        {
            if (!obs.AnyDeath)
                continue;
            foreach (var r in obs.Sample.Roles)
            {
                if (r.Died && instanceByRole.TryGetValue(r.Role, out var instanceId))
                    queries.Add(new(obs.Fingerprint, obs.Cast.Time.End, instanceId));
            }
        }
        return queries;
    }

    // controller adjudication: capture via the layered resolver (Assignments.EffectiveAssignments),
    // never PartyRolesConfig directly - matches the live per-frame lookup (AIHintsBuilder.Update).
    // Runs on the MAIN thread only (ModuleActivated), one pass building both maps: the role map for
    // the death/cast analyzers, and an instance-keyed assignment snapshot so the background analysis
    // thread (RunAnalysis/HintCoverageAnalyzer.Reconstruct) never has to call back into
    // EffectiveAssignments itself - that resolver mutates CoordinationManager's execution cache
    // (RemapProvider -> CoordinationManager.GetExecution), which is unsynchronized and only safe from
    // the main/framework thread (final-review C1: background access there raced per-frame Apply()).
    private (Dictionary<ulong, int> RoleByInstance, Dictionary<ulong, PartyRolesConfig.Assignment> AssignmentByInstance)
        CaptureRoles(BossModule module)
    {
        var roles = new Dictionary<ulong, int>();
        var assignments = new Dictionary<ulong, PartyRolesConfig.Assignment>();
        var members = _ws.Party.Members;
        for (var slot = 0; slot < PartyState.MaxPartySize; ++slot)
        {
            ref readonly var m = ref members[slot];
            if (!m.IsValid() || m.InstanceId == default)
                continue;
            var assignment = Assignments.EffectiveAssignments.For(m.ContentId, module);
            assignments[m.InstanceId] = assignment;
            if (assignment != PartyRolesConfig.Assignment.Unassigned)
                roles[m.InstanceId] = (int)assignment;
        }
        return (roles, assignments);
    }

    // uses CoordinationPlanDatabase.RootPath when available (matches Plugin.cs's
    // ConfigDirectory + "/coordination" exactly); falls back to re-deriving it only if the database
    // failed to initialize (CoordinationManager.Initialize logs and leaves Database null on error)
    private static string StorePathFor(Type moduleType) => LearningPaths.StoreFor(LearningDir(), moduleType);

    private static string LearningDir()
    {
        var root = CoordinationManager.Database?.RootPath
            ?? Path.Combine(Service.PluginInterface.ConfigDirectory.FullName, "coordination");
        return LearningPaths.DirectoryFor(root);
    }
}
