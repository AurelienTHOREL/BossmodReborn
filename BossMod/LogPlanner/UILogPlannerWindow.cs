using BossMod.Autorotation;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using System.Text.RegularExpressions;

namespace BossMod.LogPlanner;

// Main-side window: pick encounter -> fetch raalm files for the party's jobs -> pick a candidate
// kill -> generate one plan per job -> review/edit -> apply locally + push batch to alts.
// Thin orchestrator only: every non-ImGui decision (fetching, ranking, generation, validation,
// serialization) is delegated to the already-tested classes in this namespace.
public sealed class UILogPlannerWindow : UIWindow
{
    private static readonly Vector4 ColorRed = new(1f, 0.35f, 0.35f, 1f);
    private static readonly Vector4 ColorYellow = new(1f, 0.8f, 0.3f, 1f);
    private static readonly Vector4 ColorGreen = new(0.4f, 1f, 0.4f, 1f);
    private static readonly Vector4 ColorGray = new(0.7f, 0.7f, 0.7f, 1f);
    // guards RaalmClient.CachePath's Path.Combine from traversal/invalid filename characters
    private static readonly Regex ValidBossSlug = new("^[a-z0-9-]+$", RegexOptions.Compiled);

    private readonly PlanDatabase _planDB;
    private readonly WorldState _ws;
    private readonly IMultiboxCdPlanSyncWriter? _pushWriter;
    private readonly Func<MultiboxAltReport> _altReport;
    private readonly string _cacheDir;
    // created lazily on first fetch: UIWindow's base ctor discards duplicate detached windows
    // (focuses the existing one and leaves the new instance unregistered/never-disposed), so an
    // eagerly allocated client in the ctor would orphan its HttpClient on duplicate open
    private RaalmClient? _client;

    private BossModuleRegistry.Info? _encounter;
    private (StateMachine Sm, StateMachineTree Tree)? _encCache;
    private string _bossSlug = "";
    private List<(int Slot, string Name, Class Class, Type StandardModule)> _party = [];
    private Task<Dictionary<Class, RaalmFetchResult>>? _fetchTask;
    private Dictionary<Class, RaalmSpecRanking> _files = [];
    private List<string> _fetchErrors = [];
    private DateTime? _cacheAge;
    private List<LogCandidate> _candidates = [];
    private int _selectedCandidate = -1;
    private readonly List<(Class Class, GeneratedPlan Gen, List<PlanIssue> Issues, bool FillIn)>
        _generated = [];
    private List<PlanIssue> _partyIssues = [];
    private long _pushedBatchId;
    private bool _mainApplied;
    private bool _pushFailed;
    // bumped whenever the fetch inputs change (encounter/slug); a completed fetch task whose
    // captured generation no longer matches is stale and its results are discarded
    private int _fetchGeneration;
    private int _fetchTaskGeneration;

    public UILogPlannerWindow(PlanDatabase planDB, WorldState ws,
        IMultiboxCdPlanSyncWriter? pushWriter, Func<MultiboxAltReport> altReport, string cacheDir)
        : base("Log cooldown planner", true, new(1000, 800))
    {
        _planDB = planDB;
        _ws = ws;
        _pushWriter = pushWriter;
        _altReport = altReport;
        _cacheDir = cacheDir;
    }

    protected override void Dispose(bool disposing)
    {
        _client?.Dispose();
        base.Dispose(disposing);
    }

    public override void Draw()
    {
        PollFetch();

        DrawEncounterPicker();
        if (ImGui.InputText("raalm boss slug", ref _bossSlug, 64))
            ++_fetchGeneration;
        DrawPartyTable();
        DrawFetchControls();
        DrawCandidateTable();
        DrawGenerateButton();
        DrawResults();
        DrawPushControls();
    }

    private void DrawEncounterPicker()
    {
        var preview = _encounter != null
            ? $"{_encounter.ModuleType.Name} (L{_encounter.PlanLevel})"
            : "<select encounter>";
        ImGui.SetNextItemWidth(400);
        using var combo = ImRaii.Combo("Encounter", preview);
        if (!combo)
            return;

        var entries = BossModuleRegistry.RegisteredModules.Values
            .Where(i => i.PlanLevel > 0)
            .OrderBy(i => i.Expansion).ThenBy(i => i.Category).ThenBy(i => i.ModuleType.Name)
            .ToList();
        BossModuleInfo.Expansion? lastExp = null;
        BossModuleInfo.Category? lastCat = null;
        foreach (var info in entries)
        {
            if (info.Expansion != lastExp || info.Category != lastCat)
            {
                ImGui.Separator();
                ImGui.TextDisabled($"{info.Expansion.ShortName()} - {info.Category}");
                lastExp = info.Expansion;
                lastCat = info.Category;
            }
            if (ImGui.Selectable($"{info.ModuleType.Name} (L{info.PlanLevel})", _encounter == info))
                SelectEncounter(info);
        }
    }

    private void SelectEncounter(BossModuleRegistry.Info info)
    {
        _encounter = info;
        _bossSlug = RaalmSlugs.BossSlug(info.ModuleType) ?? "";
        var module = BossModuleRegistry.CreateModuleForConfigPlanning(info.ModuleType);
        _encCache = module != null
            ? (module.StateMachine, new StateMachineTree(module.StateMachine))
            : null;
        _candidates = [];
        _selectedCandidate = -1;
        _generated.Clear();
        _partyIssues = [];
        _pushedBatchId = 0;
        _mainApplied = false;
        ++_fetchGeneration; // any in-flight fetch is now for the wrong encounter
    }

    private void DrawPartyTable()
    {
        if (!ImGui.CollapsingHeader("Party", ImGuiTreeNodeFlags.DefaultOpen))
            return;

        var report = _altReport();
        List<(int Slot, string Name, Class Class, Type StandardModule)> rebuilt = [];
        List<(string Name, Class Class)> skipped = [];
        Dictionary<Class, List<(Type Type, RotationModuleRegistry.Entry Entry)>> optionsByClass =
            [];
        for (var i = 0; i < PartyState.MaxPartySize; ++i)
        {
            ref var member = ref _ws.Party.Members[i];
            if (!member.IsValid())
                continue;
            var actor = _ws.Party[i];
            var contentId = (long)member.ContentId;
            var cls = actor?.Class ?? Class.None;
            if (cls == Class.None && report.HasSlot(contentId))
                cls = (Class)report.FindSlot(contentId).ClassJob;
            if (cls == Class.None)
                continue;

            var name = actor?.Name ?? (member.Name.Length > 0 ? member.Name : "?");
            if (!optionsByClass.TryGetValue(cls, out var options))
                optionsByClass[cls] = options = StandardModulesFor(cls);
            if (options.Count == 0)
            {
                skipped.Add((name, cls));
                continue;
            }
            var prevIdx = _party.FindIndex(p => p.Slot == i);
            var reuse = prevIdx >= 0 && _party[prevIdx].Class == cls
                && options.Exists(o => o.Type == _party[prevIdx].StandardModule);
            var std = reuse ? _party[prevIdx].StandardModule : options[0].Type;
            rebuilt.Add((i, name, cls, std));
        }
        _party = rebuilt;

        if (ImGui.BeginTable("logplan_party", 4, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg))
        {
            ImGui.TableSetupColumn("Slot", ImGuiTableColumnFlags.WidthFixed, 30);
            ImGui.TableSetupColumn("Name", ImGuiTableColumnFlags.WidthFixed, 120);
            ImGui.TableSetupColumn("Class", ImGuiTableColumnFlags.WidthFixed, 50);
            ImGui.TableSetupColumn("Standard module", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableHeadersRow();
            for (var i = 0; i < _party.Count; ++i)
                DrawPartyRow(i, optionsByClass[_party[i].Class]);
            ImGui.EndTable();
        }

        foreach (var (name, cls) in skipped)
            ImGui.TextColored(ColorRed, $"{name} ({cls}): no rotation module registered, skipped");
    }

    private void DrawPartyRow(int index,
        List<(Type Type, RotationModuleRegistry.Entry Entry)> options)
    {
        var (slot, name, cls, std) = _party[index];
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.Text($"{slot}");
        ImGui.TableNextColumn();
        ImGui.Text(name);
        ImGui.TableNextColumn();
        ImGui.Text(cls.ToString());
        ImGui.TableNextColumn();
        ImGui.PushID(slot);
        var selIdx = Math.Max(0, options.FindIndex(o => o.Type == std));
        ImGui.SetNextItemWidth(-1);
        using (var combo = ImRaii.Combo("##std", options[selIdx].Entry.Definition.DisplayName))
        {
            if (combo)
            {
                for (var oi = 0; oi < options.Count; ++oi)
                {
                    if (ImGui.Selectable(options[oi].Entry.Definition.DisplayName, oi == selIdx))
                        _party[index] = (slot, name, cls, options[oi].Type);
                }
            }
        }
        ImGui.PopID();
    }

    private static List<(Type Type, RotationModuleRegistry.Entry Entry)> StandardModulesFor(
        Class cls)
    {
        List<(Type, RotationModuleRegistry.Entry)> result = [];
        foreach (var (type, entry) in RotationModuleRegistry.Modules)
        {
            if (!entry.Definition.Classes[(int)cls])
                continue;
            var name = entry.Definition.DisplayName;
            var category = entry.Definition.Category;
            var isUtility = name.StartsWith("Utility:", StringComparison.Ordinal)
                || category.Contains("Utility", StringComparison.OrdinalIgnoreCase);
            if (isUtility)
                continue;
            result.Add((type, entry));
        }
        result.Sort((a, b) => a.Item2.Definition.Order != b.Item2.Definition.Order
            ? a.Item2.Definition.Order.CompareTo(b.Item2.Definition.Order)
            : string.CompareOrdinal(a.Item2.Definition.DisplayName,
                b.Item2.Definition.DisplayName));
        return result;
    }

    private void DrawFetchControls()
    {
        var fetching = _fetchTask is { IsCompleted: false };
        using (ImRaii.Disabled(fetching || _party.Count == 0))
        {
            if (ImGui.Button("Fetch"))
                StartFetch(false);
            ImGui.SameLine();
            if (ImGui.Button("Force refresh"))
                StartFetch(true);
        }
        if (fetching)
        {
            ImGui.SameLine();
            ImGui.TextColored(ColorGray, "fetching...");
        }
        else if (_cacheAge is { } age)
        {
            ImGui.SameLine();
            ImGui.TextColored(ColorGray, $"cache age: {(DateTime.UtcNow - age).TotalHours:F1}h");
        }
        foreach (var err in _fetchErrors)
            ImGui.TextColored(ColorRed, err);
    }

    private void StartFetch(bool force)
    {
        if (!ValidBossSlug.IsMatch(_bossSlug))
        {
            _fetchErrors = ["invalid boss slug: use only lowercase letters, digits, and hyphens"];
            return;
        }
        var client = _client ??= new(_cacheDir);
        var jobs = _party.Select(p => p.Class).Distinct().ToList();
        var slug = _bossSlug;
        _fetchTaskGeneration = _fetchGeneration;
        _fetchTask = Task.Run(async () =>
        {
            Dictionary<Class, RaalmFetchResult> results = [];
            foreach (var cls in jobs) // sequential: be polite, files are 3.4MB
                if (RaalmSlugs.SpecSlug(cls) is { } spec)
                    results[cls] = await client.GetRankingAsync(spec, slug, force)
                        .ConfigureAwait(false);
            return results;
        });
    }

    private void PollFetch()
    {
        if (_fetchTask is not { IsCompleted: true } task)
            return;
        _fetchTask = null;
        if (_fetchTaskGeneration != _fetchGeneration)
        {
            _ = task.Exception; // observe to avoid an unobserved-task-exception on finalize
            return; // encounter/slug changed while fetching - results are for stale inputs
        }
        if (task.IsFaulted)
        {
            _fetchErrors = [task.Exception?.GetBaseException().Message ?? "unknown fetch failure"];
            return;
        }

        _files = [];
        _fetchErrors = [];
        DateTime? minAge = null;
        foreach (var (cls, result) in task.Result)
        {
            if (result.Data != null)
                _files[cls] = result.Data;
            if (result.Error != null)
                _fetchErrors.Add($"{cls}: {result.Error}");
            if (result.FetchedAtUtc is { } t && (minAge == null || t < minAge))
                minAge = t;
        }
        _cacheAge = minAge;

        var jobs = _party.Select(p => p.Class).Distinct().ToList();
        _candidates = LogCandidateSelector.Rank(_files, jobs);
        _selectedCandidate = _candidates.Count > 0 ? 0 : -1;
        if (_candidates.Count > 0)
        {
            var top = _candidates[0];
            Service.Log($"[LogPlanner] join rate: top candidate covers "
                + $"{top.Coverage}/{jobs.Count} jobs");
        }
    }

    private void DrawCandidateTable()
    {
        if (_candidates.Count == 0)
        {
            ImGui.TextColored(ColorGray, "No candidates yet - fetch logs first.");
            return;
        }
        var jobCount = _party.Select(p => p.Class).Distinct().Count();
        var tableFlags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg;
        if (!ImGui.BeginTable("logplan_candidates", 6, tableFlags))
            return;
        ImGui.TableSetupColumn("#", ImGuiTableColumnFlags.WidthFixed, 30);
        ImGui.TableSetupColumn("Report", ImGuiTableColumnFlags.WidthFixed, 130);
        ImGui.TableSetupColumn("Fight", ImGuiTableColumnFlags.WidthFixed, 50);
        ImGui.TableSetupColumn("Coverage", ImGuiTableColumnFlags.WidthFixed, 80);
        ImGui.TableSetupColumn("Comp match", ImGuiTableColumnFlags.WidthFixed, 90);
        ImGui.TableSetupColumn("Duration", ImGuiTableColumnFlags.WidthFixed, 80);
        ImGui.TableHeadersRow();
        for (var i = 0; i < _candidates.Count; ++i)
        {
            var c = _candidates[i];
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            if (ImGui.RadioButton($"{i + 1}##cand{i}", _selectedCandidate == i))
                _selectedCandidate = i;
            ImGui.TableNextColumn();
            ImGui.Text(c.ReportId);
            ImGui.TableNextColumn();
            ImGui.Text($"{c.FightId}");
            ImGui.TableNextColumn();
            ImGui.Text($"{c.Coverage}/{jobCount}");
            ImGui.TableNextColumn();
            ImGui.Text($"{c.CompMatch}");
            ImGui.TableNextColumn();
            ImGui.Text($"{c.DurationMS / 1000f:F0}s");
        }
        ImGui.EndTable();
    }

    private void DrawGenerateButton()
    {
        var reason = _encounter == null ? "select an encounter first"
            : _selectedCandidate < 0 ? "select a candidate first"
            : "";
        if (UIMisc.Button("Generate plans", reason.Length > 0, reason))
            Generate();
    }

    private void Generate()
    {
        _generated.Clear();
        _partyIssues = [];
        if (_encounter is not { } enc || _encCache is not { } cache
            || _selectedCandidate < 0 || _selectedCandidate >= _candidates.Count)
            return;

        var chosen = _candidates[_selectedCandidate];
        var party = _party.Select(p => p.Class).ToList();
        var fillins = LogCandidateSelector.FillIns(_files, party, chosen);
        foreach (var (cls, std) in _party.Select(p => (p.Class, p.StandardModule)).Distinct())
        {
            var (reportId, fight, isFill) = chosen.FightByClass.TryGetValue(cls, out var f)
                ? (chosen.ReportId, f, false)
                : fillins.TryGetValue(cls, out var fi) ? (fi.ReportId, fi.Fight, true) : default;
            if (fight == null)
                continue; // job has no raalm data at all - surfaced as a missing row in DrawResults
            var gen = LogPlanGenerator.Generate(
                enc.ModuleType, enc.PlanLevel, cls, std, fight, reportId, cache.Sm);
            _generated.Add((cls, gen, LogPlanValidator.Validate(gen.Plan, cache.Tree), isFill));
        }
        _partyIssues = LogPlanValidator.ValidateParty(
            [.. _generated.Select(g => (g.Class, g.Gen.Plan))], cache.Tree);
    }

    // note: g.Issues was computed once by LogPlanValidator.Validate() at Generate() time against
    // the plan as originally generated; editing the plan in UIPlanDatabaseEditor does not
    // re-validate it, so these warnings/errors can go stale relative to the edited DB copy that
    // Push() actually serializes (see CurrentDbCopy).
    private void DrawResults()
    {
        if (_generated.Count == 0)
            return;

        foreach (var g in _generated)
        {
            ImGui.Separator();
            var badge = g.FillIn ? " [fill-in]" : "";
            ImGui.Text($"{g.Class}: {g.Gen.Plan.Name}{badge}");
            foreach (var w in g.Gen.Warnings)
                ImGui.TextColored(ColorYellow, $"  warning: {w}");
            if (g.Gen.UnmappedActions.Count > 0)
            {
                var unmapped = string.Join(", ", g.Gen.UnmappedActions);
                ImGui.TextColored(ColorGray, $"  unmapped: {unmapped}");
            }
            foreach (var issue in g.Issues)
                ImGui.TextColored(issue.Severity == "error" ? ColorRed : ColorYellow,
                    $"  {issue.Severity}: {issue.Message}");
            if (ImGui.Button($"Edit##{g.Class}"))
                EditPlan(g);
        }

        var missing = _party.Select(p => p.Class).Distinct()
            .Except(_generated.Select(g => g.Class)).ToList();
        if (missing.Count > 0)
            ImGui.TextColored(ColorRed, $"No log data for: {string.Join(", ", missing)}");

        if (_partyIssues.Count > 0)
        {
            ImGui.Separator();
            ImGui.Text("Party overlap warnings:");
            foreach (var issue in _partyIssues)
                ImGui.TextColored(issue.Severity == "error" ? ColorRed : ColorYellow,
                    $"  {issue.Severity}: {issue.Message}");
        }
    }

    // the plan editor edits a plan that must already exist in the database; insert it first if
    // this is the first time it's being reviewed (Generate() itself deliberately does not insert)
    private void EditPlan((Class Class, GeneratedPlan Gen, List<PlanIssue> Issues, bool FillIn) g)
    {
        if (_encCache is not { } cache)
            return;
        var list = _planDB.GetPlans(g.Gen.Plan.Encounter, g.Gen.Plan.Class);
        if (!list.Plans.Exists(p => p.Guid == g.Gen.Plan.Guid))
            _planDB.ModifyPlan(null, g.Gen.Plan);
        UIPlanDatabaseEditor.StartPlanEditor(_planDB, g.Gen.Plan, cache.Sm);
    }

    private void DrawPushControls()
    {
        if (_pushWriter == null)
            ImGui.TextColored(ColorYellow,
                "note: no multibox main transport - plans will only apply locally");
        var pushLabel = "Apply locally + push to alts";
        if (UIMisc.Button(pushLabel, _generated.Count == 0, "Generate plans first"))
            Push();
        if (_pushFailed)
            ImGui.TextColored(ColorRed, "push failed: batch too large for the transport");

        if (_pushedBatchId == 0)
            return;
        ImGui.Separator();
        ImGui.Text("Alt acknowledgements:");
        DrawAckTable();
    }

    private void DrawAckTable()
    {
        if (!ImGui.BeginTable("logplan_ack", 3, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg))
            return;
        ImGui.TableSetupColumn("Slot", ImGuiTableColumnFlags.WidthFixed, 40);
        ImGui.TableSetupColumn("Name", ImGuiTableColumnFlags.WidthFixed, 120);
        ImGui.TableSetupColumn("Status", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableHeadersRow();
        var report = _altReport();
        foreach (var p in _party)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.Text($"{p.Slot}");
            ImGui.TableNextColumn();
            ImGui.Text(p.Name);
            ImGui.TableNextColumn();
            DrawAckStatus(p.Slot, report);
        }
        ImGui.EndTable();
    }

    private void DrawAckStatus(int slot, MultiboxAltReport report)
    {
        if (slot == PartyState.PlayerSlot)
        {
            if (_mainApplied)
                ImGui.TextColored(ColorGreen, "applied (main)");
            else
                ImGui.TextColored(ColorYellow, "no plan (main)");
            return;
        }
        var contentId = (long)_ws.Party.Members[slot].ContentId;
        if (!report.HasSlot(contentId))
        {
            ImGui.TextColored(ColorGray, "pending");
            return;
        }
        ref var altSlot = ref report.FindSlot(contentId);
        if (altSlot.CdPlanBatchId != _pushedBatchId)
        {
            ImGui.TextColored(ColorGray, "pending");
            return;
        }
        switch (altSlot.CdPlanStatus)
        {
            case MultiboxAltReportSlot.CdPlanApplied:
                ImGui.TextColored(ColorGreen, "applied");
                break;
            case MultiboxAltReportSlot.CdPlanClassMismatch:
                ImGui.TextColored(ColorYellow, "class mismatch");
                break;
            case MultiboxAltReportSlot.CdPlanError:
                ImGui.TextColored(ColorRed, "error - re-push");
                break;
            default:
                ImGui.TextColored(ColorGray, "pending");
                break;
        }
    }

    // the plan editor's Save (UIPlanDatabaseEditor) replaces the DB entry with an edited clone,
    // so _generated's captured Plan goes stale the moment a user edits and saves; always
    // re-resolve the current DB copy by guid before serializing so pushes carry the latest edits.
    private Plan CurrentDbCopy(Class cls, GeneratedPlan gen) =>
        _planDB.GetPlans(gen.Plan.Encounter, cls).Plans.Find(p => p.Guid == gen.Plan.Guid)
            ?? gen.Plan;

    private void Push()
    {
        var enc = _encounter!.ModuleType;
        _pushedBatchId = DateTime.UtcNow.Ticks;
        var plans = _generated.Select(g => CurrentDbCopy(g.Class, g.Gen)).ToList();
        var json = LogPlanBatchSync.Serialize(_pushedBatchId, enc, plans);
        var mainClass = _ws.Party.Player()?.Class ?? Class.None;
        var applied = LogPlanBatchSync.Apply(json, _planDB, mainClass); // main's own local apply
        _mainApplied = applied?.PlanName != null;
        _pushFailed = _pushWriter != null && !_pushWriter.WriteCdPlanBatch(json);
    }
}
