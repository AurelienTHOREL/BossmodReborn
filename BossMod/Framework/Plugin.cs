using BossMod.Autorotation;
using Dalamud.Bindings.ImGui;
using Dalamud.Common;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.Game.Fate;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace BossMod;

public sealed class Plugin : IAsyncDalamudPlugin
{
    public string Name => "BossMod Reborn";

    private readonly IDalamudPluginInterface _dalamud;
    public static readonly string BuildNumber = typeof(Plugin).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(a => a.Key == "BuildNumber")?.Value ?? "unknown";

    private readonly ICommandManager CommandManager;
    private readonly string _gameVersion = "unknown";

    private RotationDatabase _rotationDB = null!;
    private WorldState _ws = null!;
    private AIHints _hints = null!;
    private BossModuleManager _bossmod = null!;
    private Coordination.Learning.PullObserver _pullObserver = null!;
    private FightTimeline.FightTimelineRecorder _fightTimeline = null!;
    private ZoneModuleManager _zonemod = null!;
    private AIHintsBuilder _hintsBuilder = null!;
    private MovementOverride _movementOverride = null!;
    private ActionManagerEx _amex = null!;
    private WorldStateGameSync _wsSync = null!;
    private RotationModuleManager _rotation = null!;
    private AI.AIManager _ai = null!;
    private AI.Broadcast _broadcast = null!;
    private IPCProvider _ipc = null!;
    private DTRProvider _dtr = null!;
    private MultiboxManager _mbox = null!;
    private MultiboxConfig _mboxConfig = null!;
    private PartyRolesConfig _mboxPrc = null!;
    private IMultiboxSyncWriter? _mboxWriter;
    private IMultiboxSyncReader? _mboxReader;
    private IMultiboxAltReportReader? _mboxAltReportReader;
    private IMultiboxAltReportWriter? _mboxAltReportWriter;
    private IMultiboxPlanSyncWriter? _mboxPlanWriter;
    private IMultiboxPlanSyncReader? _mboxPlanReader;
    private IMultiboxCmdSyncWriter? _mboxCmdWriter;
    private IMultiboxCmdSyncReader? _mboxCmdReader;
    private IMultiboxCdPlanSyncWriter? _mboxCdPlanWriter;
    private IMultiboxCdPlanSyncReader? _mboxCdPlanReader;
    private IMultiboxEncounterConfigSyncWriter? _mboxEncCfgWriter;
    private IMultiboxEncounterConfigSyncReader? _mboxEncCfgReader;
    // encounter config node currently tracked for push on Main: the loaded boss module's
    // ConfigType. Edits to it mark a deadline rather than pushing immediately, so dragging a
    // slider (which fires Modified every frame) coalesces into a single message.
    private ConfigNode? _mboxEncCfgNode;
    private EventSubscription? _mboxEncCfgSub;
    private EventSubscription? _mboxModuleLoadedSub;
    private EventSubscription? _mboxModuleActivatedSub;
    private DateTime _mboxEncCfgPushDeadline; // default = nothing pending
    private static readonly TimeSpan MboxEncCfgDebounce = TimeSpan.FromSeconds(0.5);
    private long _mboxLastCdPlanBatchId;
    private byte _mboxLastCdPlanStatus;
    // batch drained from the reader but not yet applied because Party.Player() was transiently
    // null; retried every frame until a player exists. A newer batch read from the channel
    // replaces the stash (latest-wins), matching the channel's own semantics.
    private string? _mboxPendingCdPlanJson;
    private EventSubscription? _mboxPlanModifiedSub;
    private EventSubscription? _mboxPlanListSub;
    // coordination plan this alt last applied off the sync channel, echoed back in its report so
    // main's dashboard can confirm the push landed
    private string? _mboxLastCoordPlanName;
    private MultiboxAltReport _altReport;
    private MultiboxPositionEditor _mboxPosEditor = null!;
    private MultiboxPositionalTp _mboxPositionalTp = null!;
    private MultiboxSyncState _mboxState;
    private byte _mboxPrevDiveEndFlags;
    private bool _pendingDiveEndEnable;
    private byte _mboxPrevCommandFlags;
    private bool _pendingDiveEndDisable;
    private bool _mboxTpClickPrevLmb;
    private bool _mboxTpClickPrevRmb;
    private bool _mboxTpClickLoggedArm;
    // last time a fresh mbox state frame was successfully read; backs the alt-snapshot staleness
    // grace below (a stalled poll isn't proof the main died - see UpdateMultiboxSyncAlt)
    private DateTime _mboxLastFreshState;
    // After a click-TP fires, schedule a follow-up "TP-to-main" pulse N frames later, using
    // main's settled (post-terrain-snap) position. Corrects for height/snap drift between the
    // click target and where main actually ends up.
    private int _mboxTpFollowupFramesLeft;
    private const int MboxTpFollowupDelayFrames = 2;
    private DateTime _mboxModuleMismatchSince;
    private PartyRolesManager _partyRoles = null!;
    private CancelCastTweak _cancelCastTweak = null!;
    private TimeSpan _prevUpdateTime;
    private DateTime _throttleJump;
    private DateTime _throttleInteract;
    private DateTime _throttleFateSync;
    private DateTime _throttleLeaveDuty;

    // windows
    private ConfigUI _configUI = null!; // TODO: should be a proper window!
    private BossModuleMainWindow _wndBossmod = null!;
    private BossModuleHintsWindow _wndBossmodHints = null!;
    private ZoneModuleWindow _wndZone = null!;
    private ReplayManagementWindow _wndReplay = null!;
    private DirectoryInfo _replayDir = null!;
    private int _learnInFlight; // 0/1 via Interlocked: one replay-folder ingest at a time
    private UIRotationWindow _wndRotation = null!;
    private MainDebugWindow _wndDebug = null!;
    private RotationSolverRebornModule _rsr = null!;

    public Plugin(IDalamudPluginInterface dalamud, ICommandManager commandManager, ISigScanner sigScanner, IDataManager dataManager)
    {
        _dalamud = dalamud;
        CommandManager = commandManager;

        if (!dalamud.ConfigDirectory.Exists)
        {
            dalamud.ConfigDirectory.Create();
        }

        var dalamudRoot = dalamud.GetType().Assembly.
                GetType("Dalamud.Service`1", true)!.MakeGenericType(dalamud.GetType().Assembly.GetType("Dalamud.Dalamud", true)!).
                GetMethod("Get")!.Invoke(null, BindingFlags.Default, null, [], null);
        var dalamudStartInfo = dalamudRoot?.GetType().GetProperty("StartInfo", BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(dalamudRoot) as DalamudStartInfo;
        _gameVersion = dalamudStartInfo?.GameVersion?.ToString() ?? "unknown";

        InteropGenerator.Runtime.Resolver.GetInstance.Setup(sigScanner.SearchBase, _gameVersion, new(dalamud.ConfigDirectory.FullName + "/cs.json"));
        FFXIVClientStructs.Interop.Generated.Addresses.Register();

        dalamud.Create<Service>();
        Service.LogHandlerDebug = msg => Service.Logger.Debug(msg);
        Service.LogHandlerVerbose = msg => Service.Logger.Verbose(msg);
        Service.LuminaGameData = dataManager.GameData;
        Service.WindowSystem = new("bmr");
    }

    public async Task LoadAsync(CancellationToken cancellationToken)
    {
        await Task.Run(InteropGenerator.Runtime.Resolver.GetInstance.Resolve, cancellationToken);

        await Task.Run(() =>
        {
            Service.Config.Initialize();
            Service.Config.LoadFromFile(_dalamud.ConfigFile);

            _rotationDB = new(new(_dalamud.ConfigDirectory.FullName + "/autorot"),
                new(_dalamud.AssemblyLocation.DirectoryName! + "/RebornPresets.json"),
                new(_dalamud.AssemblyLocation.DirectoryName! + "/DefaultRotationPresets.json"));
        }, cancellationToken);

        await Service.Framework.RunOnFrameworkThread(InitOnFrameworkThread);
    }

    private unsafe void InitOnFrameworkThread()
    {
        //Service.Device = pluginInterface.UiBuilder.Device;
        Service.Condition.ConditionChange += OnConditionChanged;
        MultiboxUnlock.Exec();
        Camera.Instance = new();

        Service.Config.Modified.Subscribe(() => Task.Run(() => Service.Config.SaveToFile(_dalamud.ConfigFile)));

        CommandManager.AddHandler("/bmr", new CommandInfo(OnCommand) { HelpMessage = "Show boss mod settings UI" });

        ActionDefinitions.Instance.UnlockCheck = QuestUnlocked; // ensure action definitions are initialized and set unlock check functor (we don't really store the quest progress in clientstate, for now at least)

        var qpf = (ulong)FFXIVClientStructs.FFXIV.Client.System.Framework.Framework.Instance()->PerformanceCounterFrequency;
        Assignments.AssignmentManager.Initialize(_dalamud.ConfigDirectory.FullName + "/assignments");
        Coordination.CoordinationManager.Initialize(_dalamud.ConfigDirectory.FullName + "/coordination");
        _ws = new(qpf, _gameVersion);
        _rsr = new(_dalamud);
        _hints = new();
        _cancelCastTweak = new(_ws, _hints);
        _bossmod = new(_ws);
        // deliberately NOT phase-gated (unlike AIHintsBuilder's activeModule local): gating this
        // pre-pull hid the per-fight override from module-less consumers and the multibox
        // broadcast while module-full consumers already applied it, so clients diverged pre-pull
        Assignments.EffectiveAssignments.ActiveModuleProvider = () => _bossmod.ActiveModule;
        _pullObserver = new(_ws, _bossmod);
        // main thread only (fired from PullObserver.Update, polled in DrawUI): surface a toast +
        // log lines so the user sees what learning did without opening the editor. Deliberately NO
        // explicit sync push here: the learned patch lands via CoordinationPlanDatabase.TryModifyPlan,
        // which fires PlanModified, and the multibox auto-push subscription (InitMultiboxSync ->
        // SendCoordinationPlanToAlts) already forwards it to alts, gated by
        // _mboxConfig.SyncCoordinationPlans - a second write here would duplicate the push when
        // the toggle is on and bypass the user's setting when it's off.
        _pullObserver.PullAnalyzed += (patched, report) =>
        {
            Service.ChatGui.Print($"[BMR] Learning ({(patched != null ? "plan updated" : "no change")}): {report.Summary}");
            foreach (var msg in report.Messages)
                Service.Log($"[Learning] {msg}");
        };
        _fightTimeline = new(_ws, _bossmod);
        _zonemod = new(_ws);
        _hintsBuilder = new(_ws, _bossmod, _zonemod, _rsr);
        _movementOverride = new(_dalamud);
        _amex = new(_ws, _hints, _movementOverride);
        _wsSync = new(_ws, _amex);
        _rotation = new(_rotationDB, _bossmod, _hints);
        _ai = new(_rotation, _amex, _movementOverride);
        _broadcast = new();
        _ipc = new(_bossmod, _hints, _rotation, _amex, _movementOverride, _ai, _hintsBuilder.Obstacles);
        _dtr = new(_rotation, _ai);
        _mbox = new(_rotation, _ws);
        _mboxConfig = Service.Config.Get<MultiboxConfig>();
        _mboxPrc = Service.Config.Get<PartyRolesConfig>();
        InitMultiboxSync();
        _ws.Actors.InCombatChanged.Subscribe(OnCombatChangedMbox);
        _ws.CurrentZoneChanged.Subscribe(_ => _mboxPositionalTp?.Reset());
        _mboxPosEditor = new(_bossmod, _ws, _rotation,
            () => _altReport,
            () => _mboxState.FrameSequence,
            flags => _mboxState.CommandFlags |= flags,
            flags =>
            {
                _mboxState.DiveEndFlags |= flags;
                if ((flags & 1) != 0)
                    _pendingDiveEndEnable = true;
                if ((flags & 2) != 0)
                    _pendingDiveEndDisable = true;
            },
            cmd => _mboxCmdWriter?.WriteCommand(cmd),
            () => _rsr.TurnOff());
        _mboxPositionalTp = new(_ws, _hints, _amex, _mboxConfig);
        _partyRoles = new(_ws);
        _wndBossmod = new(_bossmod, _zonemod);
        Service.BossModWindow = _wndBossmod;
        _wndBossmodHints = new(_bossmod, _zonemod);
        _wndZone = new(_zonemod);
        var config = Service.Config.Get<ReplayManagementConfig>();
        var replayDir = string.IsNullOrEmpty(config.ReplayFolder) ? _dalamud.ConfigDirectory.FullName + "/replays" : config.ReplayFolder;
        _replayDir = new DirectoryInfo(replayDir);
        _wndReplay = new ReplayManagementWindow(_ws, _bossmod, _rotationDB, _replayDir);
        _configUI = new(Service.Config, _ws, _replayDir, _rotationDB);
        config.Modified.ExecuteAndSubscribe(() => _wndReplay.UpdateLogDirectory());
        _wndRotation = new(_rotation, _amex, () => OpenConfigUI("Autorotation presets"));
        _wndDebug = new(_ws, _rotation, _zonemod, _amex, _movementOverride, _hintsBuilder, _dalamud, _rsr);

        _dalamud.UiBuilder.DisableAutomaticUiHide = true;
        _dalamud.UiBuilder.Draw += DrawUI;
        _dalamud.UiBuilder.OpenMainUi += () => OpenConfigUI();
        _dalamud.UiBuilder.OpenConfigUi += () => OpenConfigUI();
    }

    public async ValueTask DisposeAsync()
    {
        await Service.Framework.RunOnFrameworkThread(() =>
        {
            _dalamud.UiBuilder.Draw -= DrawUI;
            Service.Condition.ConditionChange -= OnConditionChanged;
        });
        ReplayVisualization.GaugeVisualizer.Dispose();
        _wndDebug.Dispose();
        _wndRotation.Dispose();
        _wndReplay.Dispose();
        _wndZone.Dispose();
        _wndBossmodHints.Dispose();
        _wndBossmod.Dispose();
        _mboxPosEditor.Dispose();
        _configUI.Dispose();
        _mboxPlanModifiedSub?.Dispose();
        _mboxPlanListSub?.Dispose();
        _mboxModuleLoadedSub?.Dispose();
        _mboxModuleActivatedSub?.Dispose();
        _mboxEncCfgSub?.Dispose();
        _mboxWriter?.Dispose();
        _mboxReader?.Dispose();
        // plugin unload tears down the alt session (if any) — never leave a role snapshot behind
        Assignments.EffectiveAssignments.ClearAltSnapshot();
        if (_mboxAltReportReader is IDisposable altReader && altReader != _mboxWriter as IDisposable)
            altReader.Dispose();
        if (_mboxAltReportWriter is IDisposable altWriter && altWriter != _mboxReader as IDisposable)
            altWriter.Dispose();
        if (_mboxPlanWriter is IDisposable planWriter && planWriter != _mboxWriter as IDisposable)
            planWriter.Dispose();
        if (_mboxPlanReader is IDisposable planReader && planReader != _mboxReader as IDisposable)
            planReader.Dispose();
        if (_mboxCmdWriter is IDisposable cmdWriter && cmdWriter != _mboxWriter as IDisposable)
            cmdWriter.Dispose();
        if (_mboxCmdReader is IDisposable cmdReader && cmdReader != _mboxReader as IDisposable)
            cmdReader.Dispose();
        if (_mboxCdPlanWriter is IDisposable cdWriter && cdWriter != _mboxWriter as IDisposable)
            cdWriter.Dispose();
        if (_mboxEncCfgWriter is IDisposable encCfgWriter && encCfgWriter != _mboxWriter as IDisposable)
            encCfgWriter.Dispose();
        if (_mboxCdPlanReader is IDisposable cdReader && cdReader != _mboxReader as IDisposable)
            cdReader.Dispose();
        if (_mboxEncCfgReader is IDisposable encCfgReader && encCfgReader != _mboxReader as IDisposable)
            encCfgReader.Dispose();
        _partyRoles.Dispose();
        _mbox.Dispose();
        _dtr.Dispose();
        _ipc.Dispose();
        _ai.Dispose();
        _rotation.Dispose();
        _wsSync.Dispose();
        _amex.Dispose();
        _movementOverride.Dispose();
        _hintsBuilder.Dispose();
        _zonemod.Dispose();
        _fightTimeline.Dispose();
        _pullObserver.Dispose();
        _bossmod.Dispose();
        _rsr.Dispose();
        CommandManager.RemoveHandler("/bmr");
        GarbageCollection();
    }

    private void OnCommand(string cmd, string args)
    {
        Service.Log($"OnCommand: {cmd} {args}");
        var split = args.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (split.Length == 0)
        {
            OpenConfigUI();
            return;
        }

        switch (split[0].ToUpperInvariant())
        {
            case "D":
                _wndDebug.IsOpen = true;
                _wndDebug.BringToFront();
                break;
            case "CFG":
                var output = Service.Config.ConsoleCommand(new ArraySegment<string>(split, 1, split.Length - 1));
                foreach (var msg in output)
                {
                    Service.ChatGui.Print(msg);
                }

                break;
            case "GC":
                GarbageCollection();
                break;
            case "R":
                HandleReplayCommand(split);
                break;
            case "AR":
                ParseAutorotationCommands(split);
                break;
            case "RESETCOLORS":
                ResetColors();
                break;
            case "RESTOREROTATION":
                ToggleRestoreRotation();
                break;
            case "TOGGLEANTICHEAT":
                ToggleAnticheat();
                break;
            case "RADAR":
                ToggleRadar(split);
                break;
            case "MBOX":
                HandleMultiboxCommand(split);
                break;
            case "COORD":
                HandleCoordinationCommand();
                break;
            case "TL":
            case "TIMELINE":
                HandleFightTimelineCommand();
                break;
            case "LOGPLAN":
                HandleLogPlanCommand();
                break;
            case "MITPLAN":
                HandleMitPlanCommand(split);
                break;
            case "MOVEPLAN":
                HandleMovePlanCommand(split);
                break;
            case "LEARN":
                HandleLearnCommand(split);
                break;
        }
    }

    private bool HandleReplayCommand(string[] messageData)
    {
        if (messageData.Length == 1)
        {
            _wndReplay.SetVisible(!_wndReplay.IsOpen);
        }
        else
        {
            switch (messageData[1].ToUpperInvariant())
            {
                case "ON":
                    _wndReplay.StartRecording("");
                    break;
                case "OFF":
                    _wndReplay.StopRecording();
                    break;
                default:
                    Service.ChatGui.Print($"[BMR] Unknown replay command: {messageData[1]}");
                    break;
            }
        }
        return false;
    }

    private void HandleCoordinationCommand()
    {
        var module = _bossmod.ActiveModule;
        if (module == null)
        {
            Service.ChatGui.Print("[BMR] Coordination planner: enter the encounter first (no active boss module).");
            return;
        }
        var db = Coordination.CoordinationManager.Database;
        if (db == null)
        {
            Service.ChatGui.Print("[BMR] Coordination planner: database not initialized.");
            return;
        }
        var list = db.GetPlans(module.GetType());
        var plan = list.SelectedIndex >= 0 && list.SelectedIndex < list.Plans.Count ? list.Plans[list.SelectedIndex] : null;
        if (plan == null)
        {
            plan = new Coordination.CoordinationPlan("New coordination plan", module.GetType()) { Guid = System.Guid.NewGuid().ToString() };
            db.ModifyPlan(null, plan);
            db.SelectPlan(module.GetType(), list.Plans.Count - 1);
        }
        _ = new Coordination.UICoordinationPlanEditorWindow(db, plan, module.StateMachine, _ws, module);
    }

    private void HandleFightTimelineCommand()
    {
        // prefer the active module; fall back to the last recorded one so the timeline can be reviewed between pulls
        var moduleType = _bossmod.ActiveModule is BossModule m and not DemoModule ? m.GetType() : _fightTimeline.LastModuleType;
        if (moduleType == null || BossModuleRegistry.FindByType(moduleType) == null)
        {
            Service.ChatGui.Print("[BMR] Fight timeline: no active boss module and no recorded fights yet.");
            return;
        }
        _ = new FightTimeline.FightTimelineWindow(_fightTimeline, moduleType);
    }

    private void HandleLogPlanCommand()
    {
        if (_mboxCdPlanWriter == null)
            Service.Log("[LogPlanner] note: no multibox main transport - "
                + "plans will only apply locally");
        var cacheDir = Path.Combine(_dalamud.ConfigDirectory.FullName, "raalm");
        _ = new LogPlanner.UILogPlannerWindow(_rotationDB.Plans, _ws, _mboxCdPlanWriter,
            () => _altReport, cacheDir);
    }

    private void HandleMitPlanCommand(string[] messageData)
    {
        if (messageData.Length < 2)
        {
            OpenPlanImportWindow();
            return;
        }
        LogPlanner.MitPlanCommand.Execute(string.Join(" ", messageData[1..]), _rotationDB.Plans, _ws,
            _mboxCdPlanWriter, msg => Service.ChatGui.Print(msg));
    }

    private void HandleMovePlanCommand(string[] messageData)
    {
        if (messageData.Length < 2)
        {
            OpenPlanImportWindow();
            return;
        }
        Coordination.MovePlanCommand.Execute(string.Join(" ", messageData[1..]),
            Coordination.CoordinationManager.Database, msg => Service.ChatGui.Print(msg));
    }

    // `/bmr learn [path] [apply]` - folds replay logs into the coordination-learning store for the
    // ACTIVE module, writes its changelog and, with `apply`, patches its selected plan. Without a
    // path it scans the configured replay folder, so dropping a log there and running the command is
    // the whole flow. Logs already folded into that module's store are skipped without being parsed,
    // so re-running is cheap and idempotent.
    private void HandleLearnCommand(string[] messageData)
    {
        if (!Service.Config.Get<Coordination.CoordinationConfig>().EnableLearning)
        {
            Service.ChatGui.Print("[BMR] Pull learning is disabled - enable it in the coordination planner settings first.");
            return;
        }

        // the replay folder holds every fight ever recorded; learning from all of them on one
        // command would rewrite plans for encounters the user is not working on
        if (_bossmod.ActiveModule is not { } active)
        {
            Service.ChatGui.Print("[BMR] Learn: no boss module is active - run this while you are in the duty you want to learn.");
            return;
        }
        var moduleType = active.GetType();

        var args = messageData[1..];
        var apply = args.Any(a => a.Equals("apply", StringComparison.OrdinalIgnoreCase));
        var pathArgs = args.Where(a => !a.Equals("apply", StringComparison.OrdinalIgnoreCase)).ToArray();
        var path = pathArgs.Length > 0 ? string.Join(" ", pathArgs) : _replayDir.FullName;
        if (!File.Exists(path) && !Directory.Exists(path))
        {
            Service.ChatGui.Print($"[BMR] Learn: '{path}' does not exist.");
            return;
        }

        // parsing multi-megabyte replays would stall the game for seconds on the framework thread
        if (Interlocked.CompareExchange(ref _learnInFlight, 1, 0) != 0)
        {
            Service.ChatGui.Print("[BMR] Learn: an ingest is already running.");
            return;
        }

        Service.ChatGui.Print($"[BMR] Learn: scanning '{path}' for {moduleType.Name}"
            + $"{(apply ? " (will apply)" : " (dry run - add 'apply' to commit)")}...");
        Task.Run(() => RunLearnIngest(path, apply, moduleType));
    }

    private void RunLearnIngest(string path, bool apply, Type moduleType)
    {
        try
        {
            var root = Coordination.CoordinationManager.Database?.RootPath
                ?? Path.Combine(_dalamud.ConfigDirectory.FullName, "coordination");
            var arenaCache = new Dictionary<uint, (WPos, float)>();
            var opts = new Coordination.Learning.IngestOptions(
                path,
                Coordination.Learning.LearningPaths.DirectoryFor(root),
                new Coordination.Learning.SheetShapeProvider(),
                oid => ResolveArenaCached(arenaCache, oid),
                LoadReplayForLearning,
                DateTime.Now)
            {
                Apply = apply,
                OnlyModule = moduleType,
                ApplyAdjustments = ApplyLearnedAdjustmentsOnFramework,
            };
            var report = Coordination.Learning.ReplayIngest.Run(opts);
            var changed = report.Results.Sum(r => r.Report.Changes);
            var applied = report.Results.Count(r => r.Applied);
            Service.ChatGui.Print($"[BMR] Learn ({moduleType.Name}): {report.Summary}; {changed} change(s) derived, "
                + $"{applied} plan(s) updated. Details in {Coordination.Learning.LearningPaths.ChangelogFor(Coordination.Learning.LearningPaths.DirectoryFor(root), moduleType)}");
        }
        catch (Exception ex)
        {
            Service.Log($"[Learning] ingest command failed: {ex}");
            Service.ChatGui.Print($"[BMR] Learn failed: {ex.Message}");
        }
        finally
        {
            Volatile.Write(ref _learnInFlight, 0);
        }
    }

    private static (WPos Center, float Radius) ResolveArenaCached(Dictionary<uint, (WPos, float)> cache, uint oid)
    {
        if (cache.TryGetValue(oid, out var hit))
            return hit;
        // throwaway module over a fake WorldState (BossModuleRegistry.CreateModuleForTimeline) - it
        // never touches the live world, so this is safe off the framework thread
        var module = BossModuleRegistry.CreateModuleForTimeline(oid);
        return cache[oid] = module != null ? (module.Center, module.Bounds.Radius) : (default, 30f);
    }

    private static Replay LoadReplayForLearning(string logPath)
    {
        var progress = 0f;
        return ReplayParserLog.Parse(logPath, ref progress, CancellationToken.None);
    }

    // the plan database, the validator's WorldState and the PlanModified subscribers (multibox push,
    // editor UI) are all framework-thread-only, so the whole patch lands in one marshalled block
    private bool ApplyLearnedAdjustmentsOnFramework(Type moduleType,
        IReadOnlyList<Coordination.Learning.PlanAdjustment> adjustments, List<string> rejected)
        => Service.Framework.RunOnFrameworkThread(() =>
        {
            var plan = Coordination.CoordinationManager.SelectedPlan(moduleType);
            if (plan == null)
            {
                rejected.Add($"no coordination plan is selected for {moduleType.Name} - nothing to patch (select one via /bmr coord)");
                return false;
            }
            if (Coordination.Learning.PlanPatcher.Apply(plan, adjustments, _ws, rejected) is not { } patched)
            {
                rejected.Add("patch produced no applicable change");
                return false;
            }
            if (Coordination.CoordinationManager.Database is not { } db || !db.TryModifyPlan(plan, patched))
            {
                rejected.Add($"failed to persist the patched plan for {moduleType.Name}");
                return false;
            }
            return true;
        }).GetAwaiter().GetResult();

    // detached window: UIWindow's ctor focuses an already-open "Plan import" instead of opening a
    // second one, so repeating the command is harmless
    private void OpenPlanImportWindow()
        => _ = new PlanImport.UIPlanImportWindow(_rotationDB.Plans, _ws, _mboxCdPlanWriter,
            static () => Coordination.CoordinationManager.Database);

    // best-effort batchId extraction from a batch payload that failed LogPlanBatchSync.Apply
    // (e.g. schema-drifted JSON) - lets main's ack table report "error" against the right batchId
    // instead of leaving it permanently "pending".
    private static bool TryProbeCdPlanBatchId(string json, out long batchId)
    {
        batchId = 0;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("batchId", out var prop)
                && prop.TryGetInt64(out batchId);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static void ResetColors()
    {
        var defaultConfig = ColorConfig.DefaultConfig;
        var currentConfig = Service.Config.Get<ColorConfig>();
        var fields = typeof(ColorConfig).GetFields(BindingFlags.Public | BindingFlags.Instance);

        for (var i = 0; i < fields.Length; ++i)
        {
            ref var field = ref fields[i];
            var value = field.GetValue(defaultConfig);
            if (value is Color or Color[])
            {
                field.SetValue(currentConfig, value);
            }
        }

        currentConfig.Modified.Fire();
        Service.Log("Colors have been reset to default values.");
    }

    private static bool ToggleAnticheat()
    {
        var config = Service.Config.Get<ActionTweaksConfig>();
        config.ActivateAnticheat = !config.ActivateAnticheat;
        config.Modified.Fire();
        Service.Log($"The animation lock anticheat is now {(config.ActivateAnticheat ? "enabled" : "disabled")}");
        return true;
    }

    private static bool ToggleRestoreRotation()
    {
        var config = Service.Config.Get<ActionTweaksConfig>();
        config.RestoreRotation = !config.RestoreRotation;
        config.Modified.Fire();
        Service.Log($"Restore character orientation after action use is now {(config.RestoreRotation ? "enabled" : "disabled")}");
        return true;
    }

    private void OpenConfigUI(string showTab = "")
    {
        _configUI.ShowTab(showTab);
        _ = new UISimpleWindow("BossModReborn", _configUI.Draw, true, new(300, 300));
    }

    private void DrawUI()
    {
        var tsStart = DateTime.Now;
        var moveImminent = _movementOverride.IsMoveRequested() && (!ActionManagerEx.Config.PreventMovingWhileCasting || _movementOverride.IsForceUnblocked());

        _dtr.Update();
        Camera.Instance?.Update();
        _wsSync.Update(_prevUpdateTime);
        _partyRoles.Update();
        _bossmod.Update();
        _zonemod.ActiveModule?.Update();
        _hintsBuilder.Update(_hints, PartyState.PlayerSlot, moveImminent);
        _pullObserver.Update();
        Coordination.CoordinationManager.Apply(_bossmod.ActiveModule, _hints, _amex);
        _amex.QueueManualActions();
        _rotation.Update(_amex.AnimationLockDelayEstimate, _movementOverride.IsMoving(), Service.Condition[ConditionFlag.DutyRecorderPlayback]);
        UpdateMultiboxSyncAlt();
        _ai.Update();
        _broadcast.Update();
        HandleMultiboxTpClick();
        UpdateMultiboxSync();
        DispatchMultiboxDiveEnd();
        _amex.FinishActionGather();
        // Re-assert movement lock AFTER FinishActionGather, which overwrites MovementBlocked to
        // its own computed value. While Holding at a positional, we need movement input
        // suppressed so external autofollow plugins can't drag the alt back toward main between
        // our per-frame TPs. MovementOverride hooks RMIWalk/RMIFly, so this catches input from
        // any source (BMR AI, vnavmesh, third-party follow plugins).
        if (_mboxConfig.EnablePositionalTp && _mboxPositionalTp.WantsMovementLock)
            _movementOverride.MovementBlocked = true;

        var uiHidden = Service.GameGui.GameUiHidden || Service.Condition[ConditionFlag.OccupiedInCutSceneEvent] || Service.Condition[ConditionFlag.WatchingCutscene78] || Service.Condition[ConditionFlag.WatchingCutscene];
        if (!uiHidden)
        {
            Service.WindowSystem?.Draw();
        }

        ExecuteHints();

        Camera.Instance?.DrawWorldPrimitives();
        DrawMultiboxTpClickOverlay();
        _prevUpdateTime = DateTime.Now - tsStart;
    }

    private unsafe bool QuestUnlocked(uint link)
    {
        // see ActionManager.IsActionUnlocked
        var gameMain = FFXIVClientStructs.FFXIV.Client.Game.GameMain.Instance();
        return link == 0
            || Service.LuminaRow<Lumina.Excel.Sheets.TerritoryType>(gameMain->CurrentTerritoryTypeId)?.TerritoryIntendedUse.RowId == 31u // deep dungeons check is hardcoded in game
            || FFXIVClientStructs.FFXIV.Client.Game.UI.UIState.Instance()->IsUnlockLinkUnlockedOrQuestCompleted(link);
    }

    private unsafe void ExecuteHints()
    {
        _movementOverride.DesiredDirection = _hints.ForcedMovement;
        _movementOverride.MisdirectionThreshold = _hints.MisdirectionThreshold;
        _movementOverride.DesiredSpinDirection = _hints.SpinDirection;

        var targetSystem = FFXIVClientStructs.FFXIV.Client.Game.Control.TargetSystem.Instance();
        SetTarget(_hints.ForcedTarget, &targetSystem->Target);
        SetTarget(_hints.ForcedFocusTarget, &targetSystem->FocusTarget);

        foreach (var s in _hints.StatusesToCancel)
        {
            var res = FFXIVClientStructs.FFXIV.Client.Game.StatusManager.ExecuteStatusOff(s.statusId, s.sourceId != default ? (uint)s.sourceId : 0xE0000000);
            Service.Log($"[ExecHints] Canceling status {s.statusId} from {s.sourceId:X} -> {res}");
        }

        if (AI.AIManager.Instance?.Beh != null || Autorotation.MiscAI.NormalMovement.Instance != null) // only jump or interact if AI is being used
        {
            if (_hints.WantJump && _ws.CurrentTime > _throttleJump)
            {
                //Service.Log($"[ExecHints] Jumping...");
                FFXIVClientStructs.FFXIV.Client.Game.ActionManager.Instance()->UseAction(FFXIVClientStructs.FFXIV.Client.Game.ActionType.GeneralAction, 2);
                _throttleJump = _ws.FutureTime(0.1d);
            }
            if (CheckInteractRange(_ws.Party.Player(), _hints.InteractWithTarget))
            {
                // many eventobj interactions "immediately" start some cast animation (delayed by server roundtrip), and if we keep trying to move toward the target after sending the interact request, it will be canceled and force us to start over
                _movementOverride.DesiredDirection = default;

                if (_amex.EffectiveAnimationLock == 0 && _ws.CurrentTime >= _throttleInteract)
                {
                    FFXIVClientStructs.FFXIV.Client.Game.Control.TargetSystem.Instance()->InteractWithObject(GetActorObject(_hints.InteractWithTarget), false);
                    _throttleInteract = _ws.FutureTime(1.1d);
                }
            }
        }

        if (_ws.Party.Player()?.CastInfo != null)
        {
            if (_cancelCastTweak.ShouldCancel(_ws.CurrentTime, _hints.ForceCancelCastMechanic))
            {
                Service.Log($"[CancelCast] Canceling cast due to ShouldCancel, {_hints.ForceCancelCastMechanic}");
                UIState.Instance()->Hotbar.CancelCast();
            }

            //if (_cancelCastTweak.ShouldCancel(_ws.CurrentTime, _hints.ForceCancelCastOther))
            //{
            //    UIState.Instance()->Hotbar.CancelCast();
            //}
        }

        if (_hints.ShouldLeaveDuty && _ws.CurrentTime >= _throttleLeaveDuty)
        {
            EventFramework.LeaveCurrentContent(false);
            _throttleLeaveDuty = _ws.FutureTime(1d);
        }

        HandleFateSync();
    }

    private unsafe void SetTarget(Actor? target, FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject** targetPtr)
    {
        if (target == null || !target.IsTargetable)
        {
            return;
        }

        var obj = GetActorObject(target);

        // 50 in-game units is the maximum distance before nameplates stop rendering (making the mob effectively untargetable)
        // targeting a mob that isn't visible is bad UX
        if (_ws.Party.Player() is { } player)
        {
            var distSq = (player.PosRot.XYZ() - target.PosRot.XYZ()).LengthSquared();
            if (distSq < 2500f)
            {
                *targetPtr = obj;
            }
        }
    }

    private unsafe bool CheckInteractRange(Actor? player, Actor? target)
    {
        var playerObj = GetActorObject(player);
        var targetObj = GetActorObject(target);
        if (playerObj == null || targetObj == null)
        {
            return false;
        }

        // treasure chests have no client-side interact range check at all; just assume they use the standard "small" range, seems to be accurate from testing
        return targetObj->ObjectKind is FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind.Treasure
            ? player?.DistanceToHitbox(target) <= 2.09f
            : EventFramework.Instance()->CheckInteractRange(playerObj, targetObj, 1, false);
    }

    private unsafe void HandleFateSync()
    {
        var fm = FateManager.Instance();
        var fate = fm->CurrentFate;
        if (fate == null)
        {
            return;
        }

        var shouldDoSomething = _hints.WantFateSync switch
        {
            AIHints.FateSync.Enable => !fm->IsSyncedToFate(fate),
            AIHints.FateSync.Disable => fm->IsSyncedToFate(fate),
            _ => false
        };

        if (shouldDoSomething && _ws.CurrentTime >= _throttleFateSync)
        {
            fm->LevelSync();
            _throttleFateSync = _ws.FutureTime(0.5f);
        }
    }

    private unsafe FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject* GetActorObject(Actor? actor)
    {
        if (actor == null)
        {
            return null;
        }

        var obj = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObjectManager.Instance()->Objects.IndexSorted[actor.SpawnIndex].Value;
        if (obj == null)
        {
            return null;
        }

        if (obj->EntityId != actor.InstanceID)
        {
            Service.Log($"[ExecHints] Unexpected actor: expected {actor.InstanceID:X} at #{actor.SpawnIndex}, but found {obj->EntityId:X}");
        }

        return obj;
    }

    private void ParseAutorotationCommands(string[] cmd)
    {
        switch (cmd.Length > 1 ? cmd[1].ToUpperInvariant() : "")
        {
            case "CLEAR":
                Service.Log($"Console: clearing autorotation preset '{_rotation.Preset?.Name ?? "<n/a>"}'");
                _rotation.Preset = null;
                break;
            case "DISABLE":
                Service.Log($"Console: force-disabling from preset '{_rotation.Preset?.Name ?? "<n/a>"}'");
                _rotation.Preset = RotationModuleManager.ForceDisable;
                break;
            case "SET":
                if (cmd.Length <= 2)
                {
                    Service.Log("Specify an autorotation preset name.");
                }
                else
                {
                    ParseAutorotationSetCommand(cmd[1..], false);
                }

                break;
            case "TOGGLE":
                ParseAutorotationSetCommand(cmd.Length > 2 ? cmd[1..] : [""], true);
                break;
            case "UI":
                _wndRotation.SetVisible(!_wndRotation.IsOpen);
                break;
        }
    }

    private void ParseAutorotationSetCommand(string[] presetName, bool toggle)
    {
        if (presetName.Length < 2)
        {
            Service.Log("No valid preset name provided.");
            return;
        }

        var userInput = string.Join(" ", presetName, 1, presetName.Length - 1).Trim();
        if (userInput == "null" || string.IsNullOrWhiteSpace(userInput))
        {
            _rotation.Preset = null;
            Service.Log("Disabled AI autorotation preset.");
            return;
        }
        var normalizedInput = userInput.ToUpperInvariant();
        Preset? preset = null;
        foreach (var p in _rotation.Database.Presets.AllPresets)
        {
            if (p.Name.Trim().Equals(normalizedInput, StringComparison.OrdinalIgnoreCase))
            {
                preset = p;
                break;
            }
        }
        preset ??= RotationModuleManager.ForceDisable;
        if (preset != null)
        {
            var newPreset = toggle && _rotation.Preset == preset ? null : preset;
            Service.Log($"Console: {(toggle ? "toggle" : "set")} changes preset from '{_rotation.Preset?.Name ?? "<n/a>"}' to '{newPreset?.Name ?? "<n/a>"}'");
            _rotation.Preset = newPreset;
        }
        else
        {
            Service.ChatGui.PrintError($"Failed to find preset '{presetName}'");
        }
    }

    private static void OnConditionChanged(ConditionFlag flag, bool value)
    {
        Service.Log($"Condition change: {flag}={value}");
    }

    private void HandleMultiboxCommand(string[] split)
    {
        if (split.Length < 2)
        {
            _mboxPosEditor.IsOpen ^= true;
            if (_mboxPosEditor.IsOpen)
                _mboxPosEditor.BringToFront();
            return;
        }

        switch (split[1].ToUpperInvariant())
        {
            case "UI":
                _mboxPosEditor.IsOpen ^= true;
                if (_mboxPosEditor.IsOpen)
                    _mboxPosEditor.BringToFront();
                break;
            case "SYNCAI":
                if (_mboxConfig.Role != MultiboxRole.Main)
                {
                    Service.ChatGui.Print("[BMR] Multibox sync commands are only available on Main.");
                    return;
                }
                if (split.Length > 2)
                {
                    switch (split[2].ToUpperInvariant())
                    {
                        case "ON":
                            _mboxState.CommandFlags |= 1 | 4;
                            Service.ChatGui.Print("[BMR] Multibox: sent AI on + preset sync pulse to alts.");
                            break;
                        case "OFF":
                            _mboxState.CommandFlags |= 2;
                            Service.ChatGui.Print("[BMR] Multibox: sent AI off pulse to alts.");
                            break;
                        default:
                            Service.ChatGui.Print($"[BMR] Unknown syncai option: {split[2]}. Use on/off.");
                            break;
                    }
                }
                else
                {
                    var aiOn = AI.AIManager.Instance?.Beh != null;
                    _mboxState.CommandFlags |= (byte)(aiOn ? (1 | 4) : 2);
                    Service.ChatGui.Print($"[BMR] Multibox: sent AI {(aiOn ? "on + preset sync" : "off")} pulse to alts.");
                }
                break;
            case "SYNCPRESET":
                if (_mboxConfig.Role != MultiboxRole.Main)
                {
                    Service.ChatGui.Print("[BMR] Multibox sync commands are only available on Main.");
                    return;
                }
                _mboxState.CommandFlags |= 4;
                Service.ChatGui.Print($"[BMR] Multibox: sent preset sync pulse ({_rotation.Preset?.Name ?? "none"}).");
                break;
            case "SYNCPLAN":
                if (_mboxConfig.Role != MultiboxRole.Main)
                {
                    Service.ChatGui.Print("[BMR] Multibox sync commands are only available on Main.");
                    return;
                }
                if (_mboxPlanWriter == null)
                {
                    Service.ChatGui.Print("[BMR] Multibox: plan sync transport not initialized.");
                    return;
                }
                var syncPlanModule = _bossmod.ActiveModule;
                if (syncPlanModule == null)
                {
                    Service.ChatGui.Print("[BMR] Multibox: enter the encounter first (no active boss module).");
                    return;
                }
                var syncPlan = Coordination.CoordinationManager.SelectedPlan(syncPlanModule.GetType());
                if (syncPlan == null)
                {
                    Service.ChatGui.Print("[BMR] Multibox: no coordination plan selected for this encounter.");
                    return;
                }
                _mboxPlanWriter.Write(Coordination.CoordinationPlanSync.Serialize(syncPlan));
                Service.ChatGui.Print($"[BMR] Multibox: coordination plan '{syncPlan.Name}' pushed to alts.");
                break;
            case "SYNCCONFIG":
                if (_mboxConfig.Role != MultiboxRole.Main)
                {
                    Service.ChatGui.Print("[BMR] Multibox sync commands are only available on Main.");
                    return;
                }
                if (_mboxEncCfgWriter == null)
                {
                    Service.ChatGui.Print("[BMR] Multibox: encounter config sync transport not initialized.");
                    return;
                }
                var syncCfgModule = _bossmod.ActiveModule ?? (_bossmod.LoadedModules.Count > 0 ? _bossmod.LoadedModules[0] : null);
                if (syncCfgModule == null)
                {
                    Service.ChatGui.Print("[BMR] Multibox: enter the encounter first (no boss module loaded).");
                    return;
                }
                var syncCfgNode = EncounterConfigSync.NodeFor(Service.Config, syncCfgModule.Info?.ConfigType);
                if (syncCfgNode == null)
                {
                    Service.ChatGui.Print($"[BMR] Multibox: {syncCfgModule.GetType().Name} has no encounter-specific settings to sync.");
                    return;
                }
                SendEncounterConfigToAlts(syncCfgNode);
                Service.ChatGui.Print($"[BMR] Multibox: encounter config '{syncCfgNode.GetType().Name}' pushed to alts.");
                break;
            case "POSITIONS":
                if (split.Length > 2)
                {
                    switch (split[2].ToUpperInvariant())
                    {
                        case "ON":
                            _mboxConfig.SyncPositionOverrides = true;
                            break;
                        case "OFF":
                            _mboxConfig.SyncPositionOverrides = false;
                            break;
                        default:
                            Service.ChatGui.Print($"[BMR] Unknown positions option: {split[2]}. Use on/off.");
                            return;
                    }
                }
                else
                {
                    _mboxConfig.SyncPositionOverrides = !_mboxConfig.SyncPositionOverrides;
                }
                _mboxConfig.Modified.Fire();
                Service.ChatGui.Print($"[BMR] Multibox position sync is now {(_mboxConfig.SyncPositionOverrides ? "enabled" : "disabled")}.");
                break;
            case "DIVEEND":
                if (split.Length > 2)
                {
                    switch (split[2].ToUpperInvariant())
                    {
                        case "ON":
                            _mboxConfig.SyncDiveEndInvuln = true;
                            break;
                        case "OFF":
                            _mboxConfig.SyncDiveEndInvuln = false;
                            break;
                        default:
                            Service.ChatGui.Print($"[BMR] Unknown diveend option: {split[2]}. Use on/off.");
                            return;
                    }
                }
                else
                {
                    _mboxConfig.SyncDiveEndInvuln = !_mboxConfig.SyncDiveEndInvuln;
                }
                _mboxConfig.Modified.Fire();
                Service.ChatGui.Print($"[BMR] Multibox DiveEnd invuln sync is now {(_mboxConfig.SyncDiveEndInvuln ? "enabled" : "disabled")}.");
                break;
            case "DE":
                if (_amex.BlockTerritoryTransport)
                {
                    _mboxState.DiveEndFlags |= 2;
                    _pendingDiveEndDisable = true;
                    Service.ChatGui.Print("[BMR] Multibox: DiveEnd OFF sent to all.");
                }
                else
                {
                    _mboxState.DiveEndFlags |= 1;
                    _pendingDiveEndEnable = true;
                    Service.ChatGui.Print("[BMR] Multibox: DiveEnd ON sent to all.");
                }
                break;
            case "TP":
                if (_mboxConfig.Role != MultiboxRole.Main)
                {
                    Service.ChatGui.Print("[BMR] Multibox sync commands are only available on Main.");
                    return;
                }
                _mboxState.CommandFlags |= 0x20;
                Service.ChatGui.Print("[BMR] Multibox: TP-to-main pulse sent to all alts.");
                break;
            case "CMD":
                if (_mboxConfig.Role != MultiboxRole.Main)
                {
                    Service.ChatGui.Print("[BMR] Multibox sync commands are only available on Main.");
                    return;
                }
                if (_mboxCmdWriter == null)
                {
                    Service.ChatGui.Print("[BMR] Multibox: command sync transport not initialized.");
                    return;
                }
                if (split.Length < 3 || !split[2].StartsWith('/'))
                {
                    Service.ChatGui.Print("[BMR] Usage: /bmr mbox cmd /<command>, eg. /bmr mbox cmd /echo hello.");
                    return;
                }
                var altCommand = string.Join(' ', split, 2, split.Length - 2);
                if (Encoding.UTF8.GetByteCount(altCommand) > MaxAltCommandBytes)
                {
                    Service.ChatGui.Print($"[BMR] Multibox: command too long (max {MaxAltCommandBytes} bytes).");
                    return;
                }
                _mboxCmdWriter.WriteCommand(altCommand);
                Service.ChatGui.Print($"[BMR] Multibox: sent '{altCommand}' to alts.");
                break;
            case "CLEAR":
                _mboxPosEditor.ClearAllPositions();
                Service.ChatGui.Print("[BMR] Multibox: cleared all position overrides.");
                break;
            case "STATUS":
                Service.ChatGui.Print($"[BMR] Multibox role: {_mboxConfig.Role}");
                Service.ChatGui.Print($"[BMR] Transport: {_mboxConfig.Transport}");
                if (_mboxConfig.Transport == MultiboxTransport.TCP)
                    Service.ChatGui.Print($"[BMR] TCP: {_mboxConfig.TcpAddress}:{_mboxConfig.TcpPort}");
                else
                    Service.ChatGui.Print($"[BMR] MMF group: {_mboxConfig.SyncGroupName}");
                Service.ChatGui.Print($"[BMR] Position sync: {(_mboxConfig.SyncPositionOverrides ? "on" : "off")}");
                Service.ChatGui.Print($"[BMR] DiveEnd sync: {(_mboxConfig.SyncDiveEndInvuln ? "on" : "off")}");
                Service.ChatGui.Print($"[BMR] Coordination plan sync: {(_mboxConfig.SyncCoordinationPlans ? "on" : "off")}");
                Service.ChatGui.Print($"[BMR] Encounter config sync: {(_mboxConfig.SyncEncounterConfigs ? "on" : "off")}"
                    + (_mboxEncCfgNode != null ? $" (tracking {_mboxEncCfgNode.GetType().Name})" : ""));
                break;
            default:
                Service.ChatGui.Print($"[BMR] Unknown mbox command: {split[1]}. Use: ui, syncai, syncpreset, syncplan, syncconfig, positions, diveend, de, tp, cmd, clear, status.");
                break;
        }
    }

    private void DispatchMultiboxDiveEnd()
    {
        if (_pendingDiveEndEnable)
        {
            _pendingDiveEndEnable = false;
            if (_rotation.Player is { } p)
            {
                _amex.BlockTerritoryTransport = true;
                _amex.ExecuteCommandComplexLocation(ExecuteCommandComplexFlag.DiveEnd, new Vector3(p.PosRot.X, p.PosRot.Y, p.PosRot.Z));
                Service.Log("[MultiboxSync] Executed DiveEnd invuln on alt");
            }
        }

        if (_pendingDiveEndDisable)
        {
            _pendingDiveEndDisable = false;
            _amex.BlockTerritoryTransport = false;
            _amex.ExecuteCommand(201, 0);
            Service.Log("[MultiboxSync] Disabled DiveEnd invuln on alt");
        }
    }

    internal const int MaxAltCommandBytes = 500; // game chat input limit

    internal static unsafe void ExecuteTextCommand(string command)
    {
        // only accept single-line slash commands so a corrupt/malicious payload can never post plain chat
        if (!command.StartsWith('/') || command.Contains('\n') || command.Contains('\r') || Encoding.UTF8.GetByteCount(command) > MaxAltCommandBytes)
        {
            Service.Log($"[MultiboxSync] Rejected text command: '{command}'");
            return;
        }
        var uiModule = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework.Instance()->GetUIModule();
        if (uiModule == null)
            return;
        var str = FFXIVClientStructs.FFXIV.Client.System.String.Utf8String.FromString(command);
        uiModule->ProcessChatBoxEntry(str);
        str->Dtor(true);
        Service.Log($"[MultiboxSync] Executed text command: {command}");
    }

    internal static unsafe void ExecuteGameMacro(int number)
    {
        if (number is < 0 or > 99)
            return;
        var macroModule = FFXIVClientStructs.FFXIV.Client.UI.Misc.RaptureMacroModule.Instance();
        var shellModule = FFXIVClientStructs.FFXIV.Client.UI.Shell.RaptureShellModule.Instance();
        if (macroModule == null || shellModule == null)
            return;
        var macro = macroModule->GetMacro(0, (uint)number);
        if (macro == null)
            return;
        shellModule->ExecuteMacro(macro);
        Service.Log($"[MultiboxSync] Executed macro #{number}");
    }

    private void OnCombatChangedMbox(Actor actor)
    {
        if (!_mboxConfig.RsrOffOnWipe)
            return;
        if (_ws.Party.Members[PartyState.PlayerSlot].InstanceId != actor.InstanceID)
            return;
        if (actor.InCombat || !actor.IsDead)
            return;

        Service.Log("[MultiboxSync] Wipe detected, firing RSR Off");
        _rsr.TurnOff();
        if (_mboxConfig.Role == MultiboxRole.Main)
            _mboxState.CommandFlags |= 0x10;
    }

    private void InitMultiboxSync()
    {
        try
        {
            switch (_mboxConfig.Role)
            {
                case MultiboxRole.Main:
                    if (_mboxConfig.Transport == MultiboxTransport.TCP)
                    {
                        var server = new TcpSyncServer(_mboxConfig.TcpAddress, _mboxConfig.TcpPort);
                        _mboxWriter = server;
                        _mboxAltReportReader = server;
                        _mboxPlanWriter = server;
                        _mboxCmdWriter = server;
                        _mboxCdPlanWriter = server;
                        _mboxEncCfgWriter = server;
                    }
                    else
                    {
                        _mboxWriter = new MultiboxSyncWriter(_mboxConfig.SyncGroupName);
                        _mboxAltReportReader = new MultiboxAltReportReader(_mboxConfig.SyncGroupName);
                        _mboxPlanWriter = new MultiboxPlanSyncWriter(_mboxConfig.SyncGroupName);
                        _mboxCmdWriter = new MultiboxCmdSyncWriter(_mboxConfig.SyncGroupName);
                        _mboxCdPlanWriter =
                            new MultiboxCdPlanSyncMMFWriter(_mboxConfig.SyncGroupName);
                        _mboxEncCfgWriter =
                            new MultiboxEncounterConfigSyncWriter(_mboxConfig.SyncGroupName);
                    }
                    break;
                case MultiboxRole.Alt:
                    if (_mboxConfig.Transport == MultiboxTransport.TCP)
                    {
                        var client = new TcpSyncClient(_mboxConfig.TcpAddress, _mboxConfig.TcpPort);
                        _mboxReader = client;
                        _mboxAltReportWriter = client;
                        _mboxPlanReader = client;
                        _mboxCmdReader = client;
                        _mboxCdPlanReader = client;
                        _mboxEncCfgReader = client;
                    }
                    else
                    {
                        _mboxReader = new MultiboxSyncReader(_mboxConfig.SyncGroupName);
                        _mboxAltReportWriter = new MultiboxAltReportWriter(_mboxConfig.SyncGroupName);
                        _mboxPlanReader = new MultiboxPlanSyncReader(_mboxConfig.SyncGroupName);
                        _mboxCmdReader = new MultiboxCmdSyncReader(_mboxConfig.SyncGroupName);
                        _mboxCdPlanReader =
                            new MultiboxCdPlanSyncMMFReader(_mboxConfig.SyncGroupName);
                        _mboxEncCfgReader =
                            new MultiboxEncounterConfigSyncReader(_mboxConfig.SyncGroupName);
                    }
                    break;
            }
        }
        catch (Exception ex)
        {
            Service.Log($"[MultiboxSync] Failed to initialize: {ex.Message}");
        }

        // Main auto-pushes the selected coordination plan whenever it is saved (editor) or the
        // selection changes (popup/command); alts consume it in UpdateMultiboxSyncAlt
        var coordDB = Coordination.CoordinationManager.Database;
        if (_mboxPlanWriter != null && coordDB != null)
        {
            _mboxPlanModifiedSub = coordDB.PlanModified.Subscribe((_, modified) =>
            {
                // only the selected plan is ever executed, so only its edits are worth pushing;
                // without this gate, saving any other plan for the encounter re-broadcasts the
                // selected one, which looks like "my new plan never syncs"
                if (modified != null && coordDB.IsSelected(modified))
                    SendCoordinationPlanToAlts(modified.Encounter);
            });
            _mboxPlanListSub = coordDB.ListModified.Subscribe(SendCoordinationPlanToAlts);
        }

        // Main tracks the loaded encounter's config node: pushing on load (rather than only on
        // edit) is what gets alts onto settings that were edited outside the instance
        if (_mboxEncCfgWriter != null)
        {
            _mboxModuleLoadedSub = _bossmod.ModuleLoaded.Subscribe(TrackEncounterConfig);
            _mboxModuleActivatedSub = _bossmod.ModuleActivated.Subscribe(TrackEncounterConfig);
        }
    }

    // starts tracking the given module's config node for sync and pushes its current state; a
    // module without a config node (most of them) just stops tracking whatever came before.
    // Tracking itself ignores the sync toggle, so turning sync on mid-session takes effect from
    // the next edit rather than only from the next module load.
    private void TrackEncounterConfig(BossModule module)
    {
        if (_mboxEncCfgWriter == null)
            return;

        var node = EncounterConfigSync.NodeFor(Service.Config, module.Info?.ConfigType);
        if (ReferenceEquals(node, _mboxEncCfgNode))
            return;

        _mboxEncCfgSub?.Dispose();
        _mboxEncCfgSub = null;
        _mboxEncCfgNode = node;
        // an edit still pending for the previous node is dropped: on a latest-wins channel,
        // pushing it now would only be overwritten by the new node in the same frame
        _mboxEncCfgPushDeadline = default;
        if (node == null)
            return;

        _mboxEncCfgSub = node.Modified.Subscribe(() =>
        {
            if (_mboxConfig.SyncEncounterConfigs)
                _mboxEncCfgPushDeadline = DateTime.UtcNow + MboxEncCfgDebounce;
        });
        if (_mboxConfig.SyncEncounterConfigs)
            SendEncounterConfigToAlts(node);
    }

    // auto pushes are gated by SyncEncounterConfigs at their call sites; /bmr mbox syncconfig
    // pushes unconditionally, same as /bmr mbox syncplan
    private void SendEncounterConfigToAlts(ConfigNode node)
    {
        _mboxEncCfgPushDeadline = default;
        if (_mboxEncCfgWriter == null)
            return;
        _mboxEncCfgWriter.WriteEncounterConfig(EncounterConfigSync.Serialize(node));
        Service.Log($"[MultiboxSync] Encounter config '{node.GetType().Name}' pushed to alts");
    }

    private void SendCoordinationPlanToAlts(Type encounter)
    {
        if (!_mboxConfig.SyncCoordinationPlans || _mboxPlanWriter == null)
            return;
        var plan = Coordination.CoordinationManager.SelectedPlan(encounter);
        if (plan == null)
            return;
        _mboxPlanWriter.Write(Coordination.CoordinationPlanSync.Serialize(plan));
        Service.Log($"[MultiboxSync] Coordination plan '{plan.Name}' pushed to alts");
    }

    private void UpdateMultiboxSyncAlt()
    {
        if (_mboxConfig.Role != MultiboxRole.Alt || _mboxReader == null)
        {
            // not (or no longer) an active alt session — never let a role snapshot from a
            // previous session/role outlive it
            Assignments.EffectiveAssignments.ClearAltSnapshot();
            return;
        }

        // plan sync is independent of the per-frame state stream — consume it before the stale-frame early-out
        if (_mboxConfig.SyncCoordinationPlans && _mboxPlanReader?.TryRead(out var planJson) == true)
        {
            var planName = Coordination.CoordinationPlanSync.Apply(planJson);
            if (planName != null)
            {
                _mboxLastCoordPlanName = planName;
                Service.Log($"[MultiboxSync] Coordination plan sync: applied '{planName}'");
            }
        }

        // encounter config sync is likewise independent of the per-frame state stream; applying
        // fires the node's Modified event, which persists it through the normal config save path
        if (_mboxConfig.SyncEncounterConfigs && _mboxEncCfgReader?.TryReadEncounterConfig(out var encCfgJson) == true)
        {
            var appliedCfg = EncounterConfigSync.Apply(Service.Config, encCfgJson);
            if (appliedCfg != null)
                Service.Log($"[MultiboxSync] Encounter config sync: applied {appliedCfg.Name}");
        }

        // cd-plan batch sync is likewise independent of the per-frame state stream. A newer batch
        // always replaces any not-yet-applied stash (latest-wins, same as the channel itself).
        if (_mboxCdPlanReader != null && _mboxCdPlanReader.TryReadCdPlanBatch(out var cdBatchJson))
            _mboxPendingCdPlanJson = cdBatchJson;
        if (_mboxPendingCdPlanJson is { } pendingCdPlanJson)
        {
            var cdPlayer = _ws.Party.Player();
            if (cdPlayer == null)
            {
                // Party.Player() can be transiently null (e.g. right after zone load); don't drop
                // the batch, retry next frame.
            }
            else
            {
                _mboxPendingCdPlanJson = null;
                var applied = LogPlanner.LogPlanBatchSync.Apply(
                    pendingCdPlanJson, _rotationDB.Plans, cdPlayer.Class);
                if (applied != null)
                {
                    _mboxLastCdPlanBatchId = applied.Value.BatchId;
                    _mboxLastCdPlanStatus = applied.Value.PlanName != null
                        ? MultiboxAltReportSlot.CdPlanApplied
                        : MultiboxAltReportSlot.CdPlanClassMismatch;
                    var appliedPlanName = applied.Value.PlanName ?? "no plan for my class";
                    Service.Log($"[MultiboxSync] applied cd-plan batch {applied.Value.BatchId}: "
                        + $"{appliedPlanName}");
                }
                else
                {
                    _mboxLastCdPlanStatus = MultiboxAltReportSlot.CdPlanError;
                    // best-effort: surface which batch failed so main's ack table doesn't show a
                    // stale "pending" for a batchId it never matches
                    if (TryProbeCdPlanBatchId(pendingCdPlanJson, out var failedBatchId))
                        _mboxLastCdPlanBatchId = failedBatchId;
                    Service.Log("[MultiboxSync] failed to apply cd-plan batch (parse/apply error)");
                }
            }
        }

        // one-shot text command channel — also independent of the per-frame state stream
        if (_mboxCmdReader?.TryReadCommand(out var altCommand) == true)
            ExecuteTextCommand(altCommand);

        if (!_mboxReader.TryRead(out var state))
        {
            // no new frame this tick - happens on every poll where the writer's FrameSequence
            // hasn't advanced yet, not just on a stalled/crashed main, so treat it as a stale poll
            // rather than proof the main is gone. Only clear the snapshot once nothing fresh has
            // arrived for a while (2s grace, matching the existing StateId resync grace) - an
            // immediate clear here caused per-frame role oscillation when the alt polls faster
            // than the main writes.
            if (DateTime.Now - _mboxLastFreshState > TimeSpan.FromSeconds(2))
                Assignments.EffectiveAssignments.ClearAltSnapshot();
            return;
        }
        _mboxLastFreshState = DateTime.Now;

        if (state.EffectiveRolesValid == 1)
        {
            Span<(ulong ContentId, PartyRolesConfig.Assignment Role)> entries = stackalloc (ulong, PartyRolesConfig.Assignment)[MultiboxSyncState.MaxSlots];
            var n = 0;
            for (var i = 0; i < MultiboxSyncState.MaxSlots; ++i)
            {
                ref var sd = ref state.Slot(i);
                if (sd.ContentId != 0)
                    entries[n++] = ((ulong)sd.ContentId, state.GetEffectiveRole(i));
            }
            Assignments.EffectiveAssignments.SetAltSnapshot(entries[..n]);
        }
        else
        {
            Assignments.EffectiveAssignments.ClearAltSnapshot();
        }

        var player = _rotation.Player;
        if (player == null)
            return;

        if (_mboxConfig.SyncDiveEndInvuln)
        {
            if ((state.DiveEndFlags & 1) != 0 && (_mboxPrevDiveEndFlags & 1) == 0)
            {
                _pendingDiveEndEnable = true;
                Service.Log("[MultiboxSync] DiveEnd enable pulse received");
            }
            if ((state.DiveEndFlags & 2) != 0 && (_mboxPrevDiveEndFlags & 2) == 0)
            {
                _pendingDiveEndDisable = true;
                Service.Log("[MultiboxSync] DiveEnd disable pulse received");
            }
            _mboxPrevDiveEndFlags = state.DiveEndFlags;
        }

        var aiOnPulse = (state.CommandFlags & 1) != 0 && (_mboxPrevCommandFlags & 1) == 0;
        var aiOffPulse = (state.CommandFlags & 2) != 0 && (_mboxPrevCommandFlags & 2) == 0;
        var presetPulse = (state.CommandFlags & 4) != 0 && (_mboxPrevCommandFlags & 4) == 0;
        var macroAPulse = (state.CommandFlags & 0x08) != 0 && (_mboxPrevCommandFlags & 0x08) == 0;
        var rsrOffPulse = (state.CommandFlags & 0x10) != 0 && (_mboxPrevCommandFlags & 0x10) == 0;
        var tpPulse = (state.CommandFlags & 0x20) != 0 && (_mboxPrevCommandFlags & 0x20) == 0;
        var leavePulse = (state.CommandFlags & 0x80) != 0 && (_mboxPrevCommandFlags & 0x80) == 0;

        if (aiOnPulse && AI.AIManager.Instance != null)
        {
            var aiCfg = Service.Config.Get<AI.AIConfig>();
            AI.AIManager.Instance.SwitchToFollow(aiCfg.FollowSlot);
            Service.Log("[MultiboxSync] AI on pulse received");
        }
        if (aiOffPulse)
        {
            AI.AIManager.Instance?.SwitchToIdle();
            Service.Log("[MultiboxSync] AI off pulse received");
        }
        if (presetPulse && AI.AIManager.Instance != null)
        {
            var presetName = state.GetPresetName();
            if (!string.IsNullOrEmpty(presetName))
            {
                var preset = _rotation.Database.Presets.AllPresets
                    .FirstOrDefault(p => p.Name == presetName);
                if (preset != null)
                {
                    AI.AIManager.Instance.SetAIPreset(preset);
                    Service.Log($"[MultiboxSync] Preset sync: applied '{presetName}'");
                }
            }
        }
        if (macroAPulse)
            ExecuteGameMacro(state.MacroNumberA);
        if (rsrOffPulse)
        {
            _rsr.TurnOff();
            Service.Log("[MultiboxSync] RSR off pulse received");
        }
        if (tpPulse)
        {
            var dest = new Vector3(state.TpTargetX, state.TpTargetY, state.TpTargetZ);
            _amex.TeleportTo(dest);

            // This frame's GoalZones / ForcedMovement / NaviTargetPos were computed before the TP
            // using the pre-TP positions of both alt and master. If we let them apply, MovementOverride
            // will walk the alt one frame's distance toward the stale master position — a visible
            // 1-2 yard offset on short TPs. Clear them so the alt stays put for one frame; next
            // frame the AI re-computes from post-TP positions.
            _hints.GoalZones.Clear();
            _hints.ForcedMovement = null;
            if (AI.AIManager.Instance != null)
                AI.AIManager.Instance.Controller.NaviTargetPos = null;

            Service.Log($"[MultiboxSync] TP pulse received, teleported to {dest}");
        }
        if (leavePulse)
        {
            EventFramework.LeaveCurrentContent(false);
            Service.Log("[MultiboxSync] Leave duty pulse received");
        }

        var clickTpHandledThisFrame = (state.CommandFlags & 0x20) != 0 && (_mboxPrevCommandFlags & 0x20) == 0;
        _mboxPrevCommandFlags = state.CommandFlags;

        var myContentId = (long)_ws.Party.Members[PartyState.PlayerSlot].ContentId;
        var mySlot = MultiboxSyncState.FindSlot(myContentId, ref state);

        if (mySlot >= 0)
        {
            ref var slotData = ref state.Slot(mySlot);

            var assignment = (PartyRolesConfig.Assignment)slotData.Assignment;
            var myContentIdUlong = (ulong)myContentId;
            if (assignment != PartyRolesConfig.Assignment.Unassigned
                && _mboxPrc[myContentIdUlong] != assignment)
            {
                _mboxPrc.Assignments[myContentIdUlong] = assignment;
                _mboxPrc.Modified.Fire();
            }

            if (_mboxConfig.SyncPositionOverrides && (slotData.Flags & 1) != 0)
            {
                var targetPos = new WPos(slotData.TargetX, slotData.TargetZ);
                _hints.GoalZones.Add(AIHints.GoalProximity(targetPos, 1f, 100f));
            }
        }

        if (mySlot >= 0 && _mboxAltReportWriter != null)
        {
            var report = new MultiboxAltReportSlot
            {
                ContentId = myContentId,
                ClassJob = (byte)player.Class,
                Flags = 0,
                LastSyncSequence = state.FrameSequence
            };
            if (AI.AIManager.Instance?.Beh != null)
                report.Flags |= 1;
            if (_rotation.Preset != null && _rotation.Preset != RotationModuleManager.ForceDisable)
                report.Flags |= 2;
            report.SetPresetName(_rotation.Preset?.Name);
            report.SetPlanName(_rotation.Planner?.Plan?.Name);
            report.SetCoordPlanName(_mboxLastCoordPlanName);
            report.SetBuildNumber(BuildNumber);
            report.CdPlanBatchId = _mboxLastCdPlanBatchId;
            report.CdPlanStatus = _mboxLastCdPlanStatus;
            _mboxAltReportWriter.Write(ref report, mySlot);
        }

        SyncModuleStateFromMain(in state);

        _mboxPositionalTp.Update(in state, clickTpHandledThisFrame);
    }

    // DiveEnd invuln / packet loss can make this client miss the events that drive boss module state
    // transitions, leaving the local module stuck while the fight moves on. Main broadcasts its state
    // machine position every frame - on persistent disagreement, force-jump to main's state.
    private void SyncModuleStateFromMain(in MultiboxSyncState state)
    {
        const float mismatchGraceSeconds = 2f; // normal transition skew between clients is well below this

        var module = _bossmod.ActiveModule;
        if (module == null || state.StateId == 0 || state.TerritoryId != _ws.CurrentZone || module.StateMachine.ActiveState?.ID == state.StateId)
        {
            _mboxModuleMismatchSince = default;
            return;
        }

        var now = _ws.CurrentTime;
        if (_mboxModuleMismatchSince == default)
        {
            _mboxModuleMismatchSince = now;
            return;
        }
        if ((now - _mboxModuleMismatchSince).TotalSeconds < mismatchGraceSeconds)
            return;

        _mboxModuleMismatchSince = default;
        var localState = module.StateMachine.ActiveState?.ID ?? 0;
        if (module.StateMachine.JumpToState(state.PhaseIndex, state.StateId, state.StateTime, now))
            Service.Log($"[MultiboxSync] Module state resync: {localState:X} -> phase {state.PhaseIndex} state {state.StateId:X} t={state.StateTime:f2}");
        else
            Service.Log($"[MultiboxSync] Module state resync failed: state {state.StateId:X} not found in phase {state.PhaseIndex}");
    }

    private unsafe void UpdateMultiboxSync()
    {
        if (_mboxConfig.Role != MultiboxRole.Main || _mboxWriter == null)
            return;

        // debounced encounter config push; deliberately before the player check, since a config
        // edit is worth delivering even while main is between zones
        if (_mboxEncCfgPushDeadline != default && DateTime.UtcNow >= _mboxEncCfgPushDeadline && _mboxEncCfgNode is { } encCfgNode)
            SendEncounterConfigToAlts(encCfgNode);

        var player = _ws.Party.Player();
        if (player == null)
            return;

        _mboxState.MainContentId = (long)_ws.Party.Members[PartyState.PlayerSlot].ContentId;
        _mboxState.TerritoryId = (ushort)FFXIVClientStructs.FFXIV.Client.Game.GameMain.Instance()->CurrentTerritoryTypeId;
        _mboxState.MainX = player.PosRot.X;
        _mboxState.MainY = player.PosRot.Y;
        _mboxState.MainZ = player.PosRot.Z;

        // Default TP target = main's current position. Ctrl+click handler (runs before this,
        // in DrawUI) may have already set CommandFlags bit 0x20 with a custom target — in that
        // case do not overwrite. This preserves "TP-to-main" semantics for any code path that
        // fires bit 0x20 without explicitly choosing a destination.
        if ((_mboxState.CommandFlags & 0x20) == 0)
        {
            _mboxState.TpTargetX = player.PosRot.X;
            _mboxState.TpTargetY = player.PosRot.Y;
            _mboxState.TpTargetZ = player.PosRot.Z;
        }

        // Scheduled follow-up pulse after a click-TP: re-broadcast TP using main's current
        // (now settled) position so alts correct for any terrain-Y snap discrepancy.
        if (_mboxTpFollowupFramesLeft > 0 && --_mboxTpFollowupFramesLeft == 0)
        {
            _mboxState.TpTargetX = player.PosRot.X;
            _mboxState.TpTargetY = player.PosRot.Y;
            _mboxState.TpTargetZ = player.PosRot.Z;
            _mboxState.CommandFlags |= 0x20;
            Service.Log($"[MultiboxSync] Click-TP follow-up pulse sent to alts at ({player.PosRot.X:F2}, {player.PosRot.Y:F2}, {player.PosRot.Z:F2}).");
        }

        var activeModule = _bossmod.ActiveModule;
        if (activeModule?.StateMachine.ActiveState != null)
        {
            _mboxState.PhaseIndex = (byte)Math.Max(0, activeModule.StateMachine.ActivePhaseIndex);
            _mboxState.StateId = activeModule.StateMachine.ActiveState.ID;
            _mboxState.StateTime = activeModule.StateMachine.TimeSinceTransition;
        }
        else
        {
            _mboxState.PhaseIndex = 0;
            _mboxState.StateId = 0;
            _mboxState.StateTime = 0;
        }

        for (var i = 0; i < MultiboxSyncState.MaxSlots; ++i)
        {
            ref var slot = ref _mboxState.Slot(i);
            ref var member = ref _ws.Party.Members[i];
            slot.ContentId = (long)member.ContentId;
            slot.Assignment = (byte)_mboxPrc[member.ContentId];
            slot.Flags = 0;
        }

        var effectiveRoles = Assignments.EffectiveAssignments.PerSlotPartial(_ws.Party);
        _mboxState.EffectiveRolesValid = (byte)(effectiveRoles.Length != 0 ? 1 : 0);
        for (var i = 0; i < MultiboxSyncState.MaxSlots; ++i)
            _mboxState.SetEffectiveRole(i, effectiveRoles.Length != 0 ? effectiveRoles[i] : PartyRolesConfig.Assignment.Unassigned);

        if (_mboxConfig.SyncPositionOverrides)
            _mboxPosEditor.WritePositionsToState(ref _mboxState, _ws.Party, _mboxPrc);

        _mboxState.ResolutionActive = 0;
        _mboxState.ResolutionFlags = 0;

        _mboxState.SetPresetName(_rotation.Preset?.Name);
        _mboxState.MacroNumberA = (byte)Math.Clamp(_mboxConfig.SyncMacroNumber, 0, 99);

        _mboxState.FrameSequence++;
        _mboxWriter.Write(ref _mboxState);

        if (_mboxAltReportReader?.TryRead(out var altReport) == true)
            _altReport = altReport;

        _mboxState.DiveEndFlags = 0;
        _mboxState.CommandFlags = 0;
    }

    private void HandleMultiboxTpClick()
    {
        var anyFeatureOn = _mboxConfig.EnableTpClick || _mboxConfig.EnableDiveEndClick;
        if (!anyFeatureOn)
        {
            _mboxTpClickPrevLmb = false;
            _mboxTpClickPrevRmb = false;
            _mboxTpClickLoggedArm = false;
            return;
        }

        var io = ImGui.GetIO();
        // OS-level mouse state — ImGui's MouseDown[] doesn't see clicks when the cursor is in the
        // bare game world because the game consumes the click for camera/targeting before
        // Dalamud's ImGui updates. GetAsyncKeyState returns the actual hardware button state.
        var ctrl = (NativeKeyState.GetAsyncKeyState(NativeKeyState.VK_CONTROL) & 0x8000) != 0 || io.KeyCtrl;
        var lmbNow = (NativeKeyState.GetAsyncKeyState(NativeKeyState.VK_LBUTTON) & 0x8000) != 0;
        var rmbNow = (NativeKeyState.GetAsyncKeyState(NativeKeyState.VK_RBUTTON) & 0x8000) != 0;
        var lmbEdge = lmbNow && !_mboxTpClickPrevLmb;
        var rmbEdge = rmbNow && !_mboxTpClickPrevRmb;
        _mboxTpClickPrevLmb = lmbNow;
        _mboxTpClickPrevRmb = rmbNow;

        if (ctrl && !_mboxTpClickLoggedArm)
        {
            Service.Log($"[MultiboxSync] Ctrl-click armed (role={_mboxConfig.Role}, writerReady={_mboxWriter != null}, TpClick={_mboxConfig.EnableTpClick}, DeClick={_mboxConfig.EnableDiveEndClick})");
            _mboxTpClickLoggedArm = true;
        }
        else if (!ctrl && _mboxTpClickLoggedArm)
        {
            _mboxTpClickLoggedArm = false;
        }

        if (!ctrl)
            return;
        if (io.WantCaptureMouse)
            return; // mouse is over a Dalamud window — let it handle the click
        if (Service.GameGui.GameUiHidden
            || Service.Condition[ConditionFlag.OccupiedInCutSceneEvent]
            || Service.Condition[ConditionFlag.WatchingCutscene]
            || Service.Condition[ConditionFlag.WatchingCutscene78]
            || Service.Condition[ConditionFlag.BetweenAreas]
            || Service.Condition[ConditionFlag.BetweenAreas51])
            return;

        if (_mboxConfig.EnableTpClick && lmbEdge)
            DoTpClick(io.MousePos);
        if (_mboxConfig.EnableDiveEndClick && rmbEdge)
            DoDiveEndClickToggle();
    }

    private void DoTpClick(Vector2 mousePos)
    {
        if (!Service.GameGui.ScreenToWorld(mousePos, out var target))
        {
            Service.Log($"[MultiboxSync] TP-click ignored: ScreenToWorld failed (cursor not over terrain) at {mousePos}");
            return;
        }

        _amex.TeleportTo(target);

        // Clear stale movement hints for this frame so AI doesn't immediately walk back.
        _hints.GoalZones.Clear();
        _hints.ForcedMovement = null;
        if (AI.AIManager.Instance != null)
            AI.AIManager.Instance.Controller.NaviTargetPos = null;

        if (_mboxConfig.Role == MultiboxRole.Main && _mboxWriter != null)
        {
            _mboxState.TpTargetX = target.X;
            _mboxState.TpTargetY = target.Y;
            _mboxState.TpTargetZ = target.Z;
            _mboxState.CommandFlags |= 0x20;
            _mboxTpFollowupFramesLeft = MboxTpFollowupDelayFrames;
            Service.Log($"[MultiboxSync] Ctrl+LMB TP to {target}; pulse sent to alts (follow-up in {MboxTpFollowupDelayFrames} frames).");
        }
        else
        {
            Service.Log($"[MultiboxSync] Ctrl+LMB TP to {target}; local only (role={_mboxConfig.Role}, writerReady={_mboxWriter != null}).");
        }
    }

    private void DoDiveEndClickToggle()
    {
        // Toggle local DiveEnd state (mirrors /bmr mbox de). On alts, _mboxState writes are
        // local-only — only Main's writer broadcasts the pulse to other clients.
        var enable = !_amex.BlockTerritoryTransport;
        if (enable)
        {
            _mboxState.DiveEndFlags |= 1;
            _pendingDiveEndEnable = true;
        }
        else
        {
            _mboxState.DiveEndFlags |= 2;
            _pendingDiveEndDisable = true;
        }

        if (_mboxConfig.Role == MultiboxRole.Main && _mboxWriter != null)
            Service.Log($"[MultiboxSync] Ctrl+RMB DiveEnd {(enable ? "ON" : "OFF")}; pulse sent to alts.");
        else
            Service.Log($"[MultiboxSync] Ctrl+RMB DiveEnd {(enable ? "ON" : "OFF")}; local only (role={_mboxConfig.Role}).");
    }

    // Draws a screen-space ring at the cursor (when Ctrl is held + feature enabled on Main),
    // plus a marker at the projected ground point with the world coords as text.
    private void DrawMultiboxTpClickOverlay()
    {
        if (!_mboxConfig.EnableTpClick && !_mboxConfig.EnableDiveEndClick)
            return;

        var ctrl = (NativeKeyState.GetAsyncKeyState(NativeKeyState.VK_CONTROL) & 0x8000) != 0
                   || ImGui.GetIO().KeyCtrl;
        if (!ctrl)
            return;
        if (Service.GameGui.GameUiHidden)
            return;

        var io = ImGui.GetIO();
        var dl = ImGui.GetForegroundDrawList();
        var mouse = io.MousePos;

        const uint armedColor = 0xC000FFFF; // yellow-cyan (ABGR)
        const uint validColor = 0xC000FF00; // green
        const uint invalidColor = 0xC00000FF; // red

        if (io.WantCaptureMouse)
        {
            dl.AddCircle(mouse, 14f, invalidColor, 24, 2f);
            return;
        }

        var hint = _mboxConfig.EnableTpClick && _mboxConfig.EnableDiveEndClick ? "LMB: TP   RMB: DiveEnd"
                 : _mboxConfig.EnableTpClick ? "LMB: TP"
                 : "RMB: DiveEnd";

        if (_mboxConfig.EnableTpClick && Service.GameGui.ScreenToWorld(mouse, out var world))
        {
            dl.AddCircle(mouse, 14f, validColor, 24, 2f);
            dl.AddCircleFilled(mouse, 3f, validColor);
            var label = $"({world.X:F1}, {world.Y:F1}, {world.Z:F1})  |  {hint}";
            dl.AddText(mouse + new Vector2(18, -6), 0xFFFFFFFF, label);
        }
        else
        {
            dl.AddCircle(mouse, 14f, armedColor, 24, 2f);
            dl.AddText(mouse + new Vector2(18, -6), 0xFFFFFFFF, hint);
        }
    }

    public static void GarbageCollection()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private static bool ToggleRadar(string[] messageData)
    {
        var config = Service.Config.Get<BossModuleConfig>();

        if (messageData.Length == 1)
            config.Enable = !config.Enable;
        else
        {
            switch (messageData[1].ToUpperInvariant())
            {
                case "ON":
                    config.Enable = true;
                    break;
                case "OFF":
                    config.Enable = false;
                    break;
                default:
                    Service.ChatGui.Print($"[BMR] Unknown radar command: {messageData[1]}");
                    return false;
            }
        }

        config.Modified.Fire();
        Service.Log($"Radar is now {(config.Enable ? "enabled" : "disabled")}");
        return true;
    }
}

internal static partial class NativeKeyState
{
    public const int VK_LBUTTON = 0x01;
    public const int VK_RBUTTON = 0x02;
    public const int VK_CONTROL = 0x11;

    [LibraryImport("user32.dll")]
    public static partial short GetAsyncKeyState(int vKey);
}
