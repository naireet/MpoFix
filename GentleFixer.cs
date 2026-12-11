using MpoFix.Interop;
using NvAPIWrapper.Native;
using NvAPIWrapper.Native.Display;
using NvAPIWrapper.Native.Display.Structures;
using NvAPIWrapper.Native.Interfaces.Display;

namespace MpoFix;

/// <summary>Outcome of a gentle MPO reassignment run.</summary>
internal enum GentleResult { AlreadyOk, Fixed, Unresolved, DisplayDisturbed, Error }

/// <summary>
/// Default MPO reassignment. The shared MPO plane pool follows CCD path priority (the path at index 0)
/// when Windows commits the topology without optimization, so step 1b — SetDisplayConfig with the GDI-primary
/// path first plus SDC_NO_OPTIMIZATION — moves the planes without resetting any link (verified live 2026-12-11).
/// Steps run in order and stop at the first that verifies <see cref="MpoState.OnPrimary"/>. Unlike the legacy
/// <see cref="MpoFixer"/>, it never uses NVAPI DriverReloadAllowed / ForceModeEnumeration or CCD
/// SDC_FORCE_MODE_ENUMERATION, which can drop HDMI 2.1 links. After every step it verifies that all displays that
/// were active are still active at the same mode, position, refresh and HDR state, and aborts on any disturbance.
/// </summary>
internal static class GentleFixer
{
    private const int VerifyDelayMs = 1500;
    private const int RecoveryWatchSeconds = 60;
    private const int RecoveryPollMs = 2000;

    private const uint SDC_FORCE_MODE_ENUMERATION = 0x00001000;
    private const DisplayConfigFlags ForbiddenNvFlags =
        DisplayConfigFlags.DriverReloadAllowed | DisplayConfigFlags.ForceModeEnumeration;

    /// <summary>Valid values for <c>--step</c>.</summary>
    internal static readonly string[] Steps = ["1", "1a", "1b", "2", "3"];

    private record DisplayState(
        string Key, string Monitor, string? Gdi, uint SourceId,
        uint Width, uint Height, int X, int Y,
        DISPLAYCONFIG_RATIONAL Refresh, bool? Hdr)
    {
        public double RefreshHz => Refresh.Denominator == 0 ? 0 : (double)Refresh.Numerator / Refresh.Denominator;
        public override string ToString() =>
            $"{Monitor} [{Gdi ?? "?"} src{SourceId}] {Width}x{Height}@{RefreshHz:0.###}Hz pos({X},{Y}) HDR={Hdr?.ToString() ?? "?"}";
    }

    private record MpoReading(MpoState State, string Holder, uint HolderPlanes, string Description);

    private enum StepOutcome { OnPrimary, NotOnPrimary, NoOp, Disturbed, Failed }

    /// <summary>
    /// Runs the gentle fix. <paramref name="step"/> null runs steps 1 → 2 → 3 in order; otherwise only that step
    /// ("1" = 1a plus the 1b retry if 1a is a no-op).
    /// </summary>
    internal static GentleResult Run(Action<string> log, string? step, bool dryRun, bool force)
    {
        log($"gentle fix started (step={step ?? "all"}, dryRun={dryRun}, force={force})");

        var initialMpo = ReadMpo();
        log($"MPO before: {initialMpo.Description}");

        if (!force && initialMpo.State == MpoState.OnPrimary)
        {
            log("MPO already on primary — nothing to do (use --force to run anyway).");
            return GentleResult.AlreadyOk;
        }

        var baseline = TakeSnapshot(log);
        if (baseline is null || baseline.Count == 0)
        {
            log("ERROR: could not read the active display configuration (CCD).");
            return GentleResult.Error;
        }
        log($"Baseline: {baseline.Count} active display(s)");
        foreach (var d in baseline.Values) log($"  {d}");

        var plan = step switch
        {
            null => new[] { "1a", "1b?", "2", "3" },
            "1" => ["1a", "1b?"],
            _ => [step],
        };

        var current = initialMpo;
        StepOutcome? last = null;
        foreach (var planned in plan)
        {
            var name = planned.TrimEnd('?');
            if (planned.EndsWith('?') && last != StepOutcome.NoOp)
                continue; // 1b only retries a no-op 1a

            var outcome = RunStep(log, name, baseline, current, dryRun, out current);
            last = outcome;

            if (dryRun)
            {
                log($"Step {name}: dry run — not applied.");
                continue;
            }

            switch (outcome)
            {
                case StepOutcome.OnPrimary:
                    log($"Step {name}: SUCCESS — MPO is on the primary display.");
                    return GentleResult.Fixed;
                case StepOutcome.Disturbed:
                    log($"Step {name}: DISPLAY DISTURBED — aborting, no further steps.");
                    return GentleResult.DisplayDisturbed;
                case StepOutcome.Failed:
                    log($"Step {name}: failed to apply — continuing.");
                    break;
                case StepOutcome.NoOp:
                    log($"Step {name}: no-op (MPO planes unchanged).");
                    break;
                case StepOutcome.NotOnPrimary:
                    log($"Step {name}: planes changed but MPO not on primary ({current.State}).");
                    break;
            }
        }

        if (dryRun)
        {
            log("Dry run complete — nothing was applied.");
            return GentleResult.AlreadyOk;
        }

        log($"UNRESOLVED: gentle steps did not move MPO to primary. Final: {current.Description}");
        return GentleResult.Unresolved;
    }

    private static StepOutcome RunStep(Action<string> log, string name, Dictionary<string, DisplayState> baseline,
        MpoReading before, bool dryRun, out MpoReading after)
    {
        after = before;
        log($"--- Step {name}: {Describe(name)} ---");

        bool applied = name switch
        {
            "1a" => ApplyCcdReorder(log, Ccd.SDC_APPLY | Ccd.SDC_USE_SUPPLIED_DISPLAY_CONFIG | Ccd.SDC_ALLOW_CHANGES, dryRun),
            "1b" => ApplyCcdReorder(log, Ccd.SDC_APPLY | Ccd.SDC_USE_SUPPLIED_DISPLAY_CONFIG | Ccd.SDC_ALLOW_CHANGES | Ccd.SDC_NO_OPTIMIZATION, dryRun),
            "2" => ApplyNvapi(log, zeroSourceIds: false, dryRun),
            "3" => ApplyNvapi(log, zeroSourceIds: true, dryRun),
            _ => throw new ArgumentOutOfRangeException(nameof(name), name, "Unknown step"),
        };

        if (dryRun) return StepOutcome.NoOp;
        if (!applied) return StepOutcome.Failed;

        // Two verification passes: a link that fails training may only disappear a moment after the commit.
        Thread.Sleep(VerifyDelayMs);
        var first = ReadMpo();
        log($"  +{VerifyDelayMs}ms MPO: {first.Description}");
        if (!VerifyDisplays(log, baseline, "+1.5s"))
        {
            WatchRecovery(log, baseline);
            return StepOutcome.Disturbed;
        }

        Thread.Sleep(VerifyDelayMs);
        after = ReadMpo();
        log($"  +{2 * VerifyDelayMs}ms MPO: {after.Description}");
        if (!VerifyDisplays(log, baseline, "+3.0s"))
        {
            WatchRecovery(log, baseline);
            return StepOutcome.Disturbed;
        }

        if (after.State == MpoState.OnPrimary) return StepOutcome.OnPrimary;
        if (after.Holder == before.Holder && after.HolderPlanes == before.HolderPlanes && after.State == before.State)
            return StepOutcome.NoOp;
        return StepOutcome.NotOnPrimary;
    }

    private static string Describe(string step) => step switch
    {
        "1a" => "CCD SetDisplayConfig, GDI-primary path moved to index 0 (SDC_APPLY|USE_SUPPLIED_DISPLAY_CONFIG|ALLOW_CHANGES = 0x4A0)",
        "1b" => "CCD SetDisplayConfig, GDI-primary path at index 0 + SDC_NO_OPTIMIZATION (0x5A0)",
        "2" => "NVAPI SetDisplayConfig, current config, ForceCommitVideoPresentNetwork only (0x10)",
        "3" => "NVAPI SetDisplayConfig, all sourceIds = 0 (driver assigns source 0 to GDI primary), flags 0x10 only",
        _ => step,
    };

    // ---------------- Step 1: CCD path priority reorder ----------------

    private static bool ApplyCcdReorder(Action<string> log, uint flags, bool dryRun)
    {
        if ((flags & SDC_FORCE_MODE_ENUMERATION) != 0)
            throw new InvalidOperationException("SDC_FORCE_MODE_ENUMERATION is forbidden in gentle mode.");

        int err = Ccd.QueryActive(out var paths, out var modes);
        if (err != Ccd.ERROR_SUCCESS)
        {
            log($"  QueryDisplayConfig failed: error {err}");
            return false;
        }

        int primaryIdx = FindPrimaryPathIndex(paths, modes);
        if (primaryIdx < 0)
        {
            log("  Could not identify the GDI-primary path (no source mode at 0,0).");
            return false;
        }

        log($"  Path order before: {FormatPathOrder(paths)}");
        var reordered = new DISPLAYCONFIG_PATH_INFO[paths.Length];
        reordered[0] = paths[primaryIdx];
        for (int i = 0, j = 1; i < paths.Length; i++)
            if (i != primaryIdx) reordered[j++] = paths[i];
        log(primaryIdx == 0
            ? "  Primary path already at index 0 — re-applying as-is."
            : $"  Path order after:  {FormatPathOrder(reordered)}");
        log($"  SetDisplayConfig flags = 0x{flags:X}");

        if (dryRun) return true;

        err = Ccd.SetDisplayConfig((uint)reordered.Length, reordered, (uint)modes.Length, modes, flags);
        if (err != Ccd.ERROR_SUCCESS)
        {
            log($"  SetDisplayConfig failed: error {err}");
            return false;
        }
        log("  SetDisplayConfig OK.");
        return true;
    }

    private static int FindPrimaryPathIndex(DISPLAYCONFIG_PATH_INFO[] paths, DISPLAYCONFIG_MODE_INFO[] modes)
    {
        for (int i = 0; i < paths.Length; i++)
        {
            uint idx = paths[i].sourceInfo.modeInfoIdx;
            if (idx == Ccd.DISPLAYCONFIG_PATH_MODE_IDX_INVALID || idx >= modes.Length) continue;
            var m = modes[idx];
            if (m.infoType == Ccd.DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE && m.sourceMode.position.x == 0 && m.sourceMode.position.y == 0)
                return i;
        }
        return -1;
    }

    private static string FormatPathOrder(DISPLAYCONFIG_PATH_INFO[] paths) =>
        string.Join(", ", paths.Select((p, i) =>
            $"[{i}] {Ccd.GetTargetFriendlyName(p.targetInfo.adapterId, p.targetInfo.id) ?? "?"} src{p.sourceInfo.id}"));

    // ---------------- Steps 2 & 3: NVAPI commit without reset flags ----------------

    private static bool ApplyNvapi(Action<string> log, bool zeroSourceIds, bool dryRun)
    {
        const DisplayConfigFlags flags = DisplayConfigFlags.ForceCommitVideoPresentNetwork;
        if ((flags & ForbiddenNvFlags) != 0)
            throw new InvalidOperationException("DriverReloadAllowed / ForceModeEnumeration are forbidden in gentle mode.");

        bool initialized = false;
        try
        {
            GeneralApi.Initialize();
            initialized = true;

            var paths = DisplayApi.GetDisplayConfig();
            if (paths.Length == 0)
            {
                log("  NVAPI returned no display paths.");
                return false;
            }

            foreach (var p in paths)
                log($"  NVAPI path: {FormatNvPath(p)}");

            var toApply = paths;
            if (zeroSourceIds)
            {
                int primaries = paths.Count(p => p.SourceModeInfo.IsGDIPrimary);
                if (primaries != 1)
                {
                    log($"  Expected exactly one GDI-primary path with source mode info, found {primaries}; not applying.");
                    return false;
                }

                var rebuilt = new IPathInfo[paths.Length];
                for (int i = 0; i < paths.Length; i++)
                {
                    var rebuiltPath = WithSourceIdZero(paths[i]);
                    if (rebuiltPath is null)
                    {
                        log($"  Unsupported NVAPI path type {paths[i].GetType().Name}; not applying.");
                        return false;
                    }
                    rebuilt[i] = rebuiltPath;
                }
                toApply = rebuilt;
                log("  All sourceIds set to 0 (source modes, positions and targets preserved).");
            }

            log($"  NvAPI_DISP_SetDisplayConfig flags = 0x{(uint)flags:X} ({flags})");
            if (dryRun) return true;

            DisplayApi.SetDisplayConfig(toApply, flags);
            log("  NvAPI_DISP_SetDisplayConfig OK.");
            return true;
        }
        catch (Exception ex)
        {
            log($"  NVAPI error: {ex.Message}");
            return false;
        }
        finally
        {
            if (initialized)
                try { GeneralApi.Unload(); } catch { }
        }
    }

    private static IPathInfo? WithSourceIdZero(IPathInfo path) => path switch
    {
        PathInfoV2 v2 => new PathInfoV2(v2.TargetsInfo.Cast<PathTargetInfoV2>().ToArray(), v2.SourceModeInfo, 0),
        PathInfoV1 v1 => new PathInfoV1(v1.TargetsInfo.Cast<PathTargetInfoV1>().ToArray(), v1.SourceModeInfo, 0),
        _ => null,
    };

    private static string FormatNvPath(IPathInfo p)
    {
        var s = p.SourceModeInfo;
        string mode = $"{s.Resolution.Width}x{s.Resolution.Height} pos({s.Position.X},{s.Position.Y}) {s.ColorFormat}{(s.IsGDIPrimary ? " GDI-primary" : "")}";
        string targets = string.Join(",", p.TargetsInfo.Select(t => $"0x{t.DisplayId:X}"));
        return $"src{p.SourceId} {mode} targets[{targets}]";
    }

    // ---------------- Verification ----------------

    private static MpoReading ReadMpo()
    {
        var displays = MpoDetector.QueryAllDisplays();
        var holder = MpoDetector.GetMpoHolder(displays);
        var state = displays.Count == 0 || holder is null
            ? MpoState.Unknown
            : holder.IsPrimary ? MpoState.OnPrimary : MpoState.OffPrimary;

        string list = string.Join("; ", displays.Select(d =>
            $"{d.MonitorName} {d.DeviceName} src{d.VidPnSourceId} planes={d.MaxPlanes}{(d.IsPrimary ? " primary" : "")}"));
        return new MpoReading(state, holder?.MonitorName ?? "none", holder?.MaxPlanes ?? 0,
            $"{state} (holder={holder?.MonitorName ?? "none"}) | {list}");
    }

    private static Dictionary<string, DisplayState>? TakeSnapshot(Action<string>? log = null)
    {
        int err = Ccd.QueryActive(out var paths, out var modes);
        if (err != Ccd.ERROR_SUCCESS)
        {
            log?.Invoke($"  QueryDisplayConfig failed: error {err}");
            return null;
        }

        var result = new Dictionary<string, DisplayState>();
        foreach (var p in paths)
        {
            if ((p.flags & Ccd.DISPLAYCONFIG_PATH_ACTIVE) == 0) continue;

            var t = p.targetInfo;
            string key = $"{t.adapterId.HighPart:X8}{t.adapterId.LowPart:X8}:{t.id}";

            uint w = 0, h = 0; int x = 0, y = 0;
            uint mi = p.sourceInfo.modeInfoIdx;
            if (mi != Ccd.DISPLAYCONFIG_PATH_MODE_IDX_INVALID && mi < modes.Length
                && modes[mi].infoType == Ccd.DISPLAYCONFIG_MODE_INFO_TYPE_SOURCE)
            {
                var sm = modes[mi].sourceMode;
                (w, h, x, y) = (sm.width, sm.height, sm.position.x, sm.position.y);
            }

            result[key] = new DisplayState(
                key,
                Ccd.GetTargetFriendlyName(t.adapterId, t.id) ?? key,
                Ccd.GetSourceGdiName(p.sourceInfo.adapterId, p.sourceInfo.id),
                p.sourceInfo.id, w, h, x, y, t.refreshRate,
                Ccd.GetHdrEnabled(t.adapterId, t.id));
        }
        return result;
    }

    /// <summary>Compares current CCD state to the baseline; logs and returns false on any drop or change.</summary>
    private static bool VerifyDisplays(Action<string> log, Dictionary<string, DisplayState> baseline, string label)
    {
        var now = TakeSnapshot(log);
        if (now is null)
        {
            log($"  {label} DISPLAY CHECK FAILED: could not query display config.");
            return false;
        }

        var problems = Compare(baseline, now);
        if (problems.Count == 0)
        {
            log($"  {label} displays OK: all {baseline.Count} still active, same mode/position/refresh/HDR.");
            return true;
        }

        foreach (var p in problems) log($"  {label} {p}");
        return false;
    }

    private static List<string> Compare(Dictionary<string, DisplayState> baseline, Dictionary<string, DisplayState> now)
    {
        var problems = new List<string>();
        foreach (var b in baseline.Values)
        {
            if (!now.TryGetValue(b.Key, out var n))
            {
                problems.Add($"DISPLAY DROPPED: {b.Monitor} is no longer active (was {b}).");
                continue;
            }
            if (n.Width != b.Width || n.Height != b.Height)
                problems.Add($"MODE CHANGED: {b.Monitor} {b.Width}x{b.Height} -> {n.Width}x{n.Height}.");
            if (n.X != b.X || n.Y != b.Y)
                problems.Add($"POSITION CHANGED: {b.Monitor} ({b.X},{b.Y}) -> ({n.X},{n.Y}).");
            if (Math.Abs(n.RefreshHz - b.RefreshHz) > 0.01)
                problems.Add($"REFRESH CHANGED: {b.Monitor} {b.RefreshHz:0.###}Hz -> {n.RefreshHz:0.###}Hz.");
            if (b.Hdr is not null && n.Hdr is not null && b.Hdr != n.Hdr)
                problems.Add($"HDR CHANGED: {b.Monitor} {b.Hdr} -> {n.Hdr}.");
        }
        return problems;
    }

    /// <summary>After a disturbance, polls for up to a minute so the log records whether/when the display came back.</summary>
    private static void WatchRecovery(Action<string> log, Dictionary<string, DisplayState> baseline)
    {
        log($"  Watching for recovery (up to {RecoveryWatchSeconds}s)...");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < RecoveryWatchSeconds)
        {
            Thread.Sleep(RecoveryPollMs);
            var now = TakeSnapshot();
            if (now is not null && Compare(baseline, now).Count == 0)
            {
                log($"  Displays restored to baseline after {sw.Elapsed.TotalSeconds:0.0}s. MPO: {ReadMpo().Description}");
                return;
            }
        }
        var final = TakeSnapshot();
        log($"  NOT restored after {RecoveryWatchSeconds}s. Active now: " +
            (final is null ? "query failed" : string.Join("; ", final.Values)));
    }
}
