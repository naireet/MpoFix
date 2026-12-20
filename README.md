# MpoFix

A Windows 10/11 CLI utility for detecting and attempting to repair an observed NVIDIA Multi-Plane Overlay (MPO) assignment issue on multi-monitor setups.

MpoFix discovers active outputs dynamically and targets the **current Windows primary display**. It is not hardcoded to LG monitors, any model, resolution, or Display Stream Compression (DSC) configuration. Monitor names in examples are illustrative, not a compatibility list.

## What It Addresses

On some NVIDIA multi-monitor configurations, the display reporting multiple available overlay planes can change after:
- Sleep/wake cycles
- Virtual display creation/removal by game-streaming software
- Display configuration changes

MpoFix was developed for cases where this appeared to affect presentation on the intended gaming display, and reapplying the display configuration restored the expected plane counts. This is **not** a universal rule that only one display can support MPO, nor a guarantee of smoother games on every GPU, driver, or display topology.

MPO is not a prerequisite for every Independent Flip or VRR/G-Sync path. Those can work without MPO; an application's presentation mode also depends on its swapchain, window configuration, overlays, Windows, and the driver. MpoFix's status is not proof that a particular game is using MPO, Independent Flip, or G-Sync. See Microsoft's [DXGI flip-model guidance](https://learn.microsoft.com/en-us/windows/win32/direct3ddxgi/for-best-performance--use-dxgi-flip-model).

## How It Works

1. **Detection** — Enumerates active outputs and queries `D3DKMTGetMultiPlaneOverlayCaps` per display source. `MaxPlanes > 1` means Windows reports multiple planes currently available. Names are resolved through Windows CCD APIs (`QueryDisplayConfig` and `DisplayConfigGetDeviceInfo`) using monitor EDID names when available.

2. **Decision** — Treats the output with the highest `MaxPlanes` above 1 as the MPO holder and compares it with the Windows primary. Ties select the first enumerated output. No detected holder produces `Unknown`, not a confirmed mismatch. This heuristic is useful for the observed issue, not a general per-application presentation diagnostic.

3. **Repair** — Reorders the active CCD display paths so the GDI-primary path is first and commits them with `SetDisplayConfig`. The shared MPO plane pool follows **CCD path priority** (the path at index 0, see Microsoft's [path priority order](https://learn.microsoft.com/en-us/windows-hardware/drivers/display/path-priority-order)) when Windows commits the topology **without optimization** (`SDC_NO_OPTIMIZATION`). The same modes, positions, refresh rates and HDR state are re-applied, so no link is reset. After each step it re-checks the holder and verifies every display is still active and unchanged. See [Repair Steps](#repair-steps).

The repair does not set `OverlayTestMode`, disable MPO in the registry, toggle DSC, choose a new display mode, replace EDID, or arbitrarily assign planes to a named monitor. It does not change which monitor Windows considers primary.

**Earlier versions** reapplied the NVAPI config with `DriverReloadAllowed | ForceModeEnumeration`. That is not what toggling the primary in NVIDIA App does: it is a driver-level link reset that moved the planes only as a side effect, and it dropped an HDMI 2.1 monitor for ~40 s in roughly 15–25% of runs (once permanently). It is still available as `fix --legacy-reload`, but nothing uses it by default.

**A display may blink during repair. Avoid running repairs while gaming or streaming.** Ordinary `fix` skips reconfiguration when detection is already `OnPrimary`; `fix --force` and the final fallback in `settle-fix` can reconfigure even when detection is uncertain.

### Why `MaxPlanes`, Not `MaxRGBPlanes`?

Microsoft defines [`MaxPlanes`](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/d3dkmthk/ns-d3dkmthk-_d3dkmt_get_multiplane_overlay_caps) as the total number of planes currently supported. Recent NVIDIA drivers have been observed reporting `MaxRGBPlanes` at the same fixed capability ceiling on every display, even when `MaxPlanes` differs. `MaxRGBPlanes` is therefore not a reliable assignment indicator for this issue. The `RGB` and `YUV` columns remain informational.

## Requirements and Installation

- Windows 10/11 with an NVIDIA GPU and a multi-monitor setup
- .NET 10 runtime for a framework-dependent deployment
- .NET 10 SDK only when building/publishing from source
- No administrator privileges required to run MpoFix

For automation, publish once and use a stable installed executable, **not `dotnet run`**. The latter needs the SDK and source tree and can build on each invocation.

**Prebuilt releases:** [GitHub Releases](https://github.com/naireet/MpoFix/releases) carry a framework-dependent win-x64 zip (needs the .NET 10 runtime) and a `SHA256SUMS.txt` covering the zip and every file in it. For automation, pin a release by tag and verify those hashes, rather than pointing at a local `bin\` folder that changes with every rebuild.

From the repository directory, publish for 64-bit Windows:

```text
dotnet publish .\MpoFix.csproj -c Release -r win-x64 --self-contained false -o .\publish
```

Copy the **entire contents** of `publish` to a permanent directory such as `C:\Tools\MpoFix`. Keep the DLLs, runtime configuration, and other published files beside `mpofix.exe`; copying only the EXE is not sufficient. The paths below are examples you can replace.

Alternatively, replace `--self-contained false` with `--self-contained true` to include the .NET runtime. This produces a larger deployment but removes the separate runtime installation requirement; keep the whole publish folder in either case. See Microsoft's [.NET deployment guide](https://learn.microsoft.com/en-us/dotnet/core/deploying/).

## Usage

From the installed directory:

| Command | Behavior |
| --- | --- |
| `.\mpofix.exe status` | Show detected displays and plane counts; makes no display changes. Also the default with no arguments. |
| `.\mpofix.exe fix --dry-run` | Preview the repair steps (path order, flags) without applying anything. |
| `.\mpofix.exe fix` | Skip if already `OnPrimary`; otherwise run the [repair steps](#repair-steps), including when detection is `Unknown`. `--gentle` is accepted as an alias. |
| `.\mpofix.exe fix --force` | Run the repair even if detection says it is already correct. |
| `.\mpofix.exe fix --step N` | Run a single repair step: `1` (1a plus conditional 1b), `1a`, `1b`, `2` or `3`. |
| `.\mpofix.exe settle-fix --delay=15 --retries=3` | Wait, check, and retry, then attempt a forced repair if still unresolved. |
| `.\mpofix.exe fix --legacy-reload` | **Last resort.** Old NVAPI `DriverReloadAllowed \| ForceModeEnumeration` reset. Prints a warning; can drop HDMI 2.1 displays. Cannot be combined with `--step`. |

**Run `status` and `fix --dry-run` before enabling automation**, then try a real repair only when a brief blink is acceptable. `--dry-run`, `--force`, `--step` and `--legacy-reload` are parsed only by `fix`. In particular, **`settle-fix --dry-run` does not provide a dry run**: the flag is ignored and a real repair can occur.

### Repair Steps

`fix` and `settle-fix` never use NVAPI `DriverReloadAllowed` / `ForceModeEnumeration` or CCD `SDC_FORCE_MODE_ENUMERATION`. The steps run in order and stop at the first one that verifies `OnPrimary` (checked 1.5 s and 3 s after each step):

| Step | Action | Flags |
| --- | --- | --- |
| `1a` | CCD `SetDisplayConfig` on the active config with the GDI-primary path moved to index 0 (path priority order). | `SDC_APPLY \| SDC_USE_SUPPLIED_DISPLAY_CONFIG \| SDC_ALLOW_CHANGES` (`0x4A0`) |
| `1b` | Only if `1a` left the planes unchanged: same, plus `SDC_NO_OPTIMIZATION`. | `0x5A0` |
| `2` | NVAPI `SetDisplayConfig` on the current config. | `ForceCommitVideoPresentNetwork` (`0x10`) |
| `3` | NVAPI `SetDisplayConfig` with every path's `sourceId` set to 0, so the driver assigns source 0 to the GDI primary. Source modes, positions and targets are preserved. | `0x10` |

In practice `1a` is usually a no-op because Windows optimizes away an unchanged topology. `1b` is the step that moves the planes. In a live test (RTX 5080, driver 621.14, HDMI 2.1 4K240 HDR + DP 1440p) it moved MPO in both directions within a few seconds, with no display drop and no mode, position or HDR change. Steps `2` and `3` remain as fallbacks.

After each step it compares every display that was active (by CCD target) against the starting baseline: still active, same resolution, position, refresh rate and HDR state. On any drop or change it logs the details, watches up to 60 s for the display to come back, and exits `4` without trying further steps.

### Settle and Retry Behavior

`settle-fix` defaults to `--delay=15 --retries=3`; both values are integers clamped to at least 1. It waits the initial delay, then makes up to three detection attempts:

- `OnPrimary`: exit without reconfiguring.
- `OffPrimary`: wait 5 seconds and check again. Skip if now `OnPrimary`; otherwise run the repair steps, even if the second check becomes `Unknown`.
- `Unknown` or an unresolved repair: retry after a backoff of `delay × attempt` seconds, unless this was the last attempt.
- A display drop or mode/position/refresh/HDR change during a repair stops `settle-fix` immediately with exit code `4`; it does not retry.

After all attempts are exhausted, it makes **one additional forced repair attempt** (the same steps), even if every check was `Unknown`. It is not a purely conditional or harmless monitoring command.

With defaults, the initial wait and backoffs total 60 seconds if all attempts are used (`15 + 15 + 30`). Mismatch confirmations add 5 seconds each, and each applied repair step adds 3 seconds of verification; detection and driver calls take additional time. This is bounded by attempt count, **not a strict 60-second timeout**. It exits after the sequence rather than watching continuously.

The old `watch` command is deprecated; use `settle-fix` for new automation.

### Example Output

Illustrative `status` output; display numbering, names, and counts vary:

```text
Display        Monitor              Planes RGB   YUV   Primary   MPO
----------------------------------------------------------------------------
\\.\DISPLAY1   27GL850              6      5     5               YES
\\.\DISPLAY2   LG ULTRAGEAR+        1      5     5     YES       no

MISMATCH: MPO on 27GL850, but primary is LG ULTRAGEAR+
Run 'mpofix fix' to reassign.
```

After a successful repair on this example configuration:

```text
Display        Monitor              Planes RGB   YUV   Primary   MPO
----------------------------------------------------------------------------
\\.\DISPLAY1   27GL850              1      5     5               no
\\.\DISPLAY2   LG ULTRAGEAR+        6      5     5     YES       YES

OK: MPO active on primary display (LG ULTRAGEAR+)
```

Here, `MPO: YES` and the word "active" reflect the detector's plane-count heuristic, not measured game presentation.

### Exit Codes and Logs

| Code | Meaning in the current CLI |
| --- | --- |
| `0` | `status` completed; `fix` found `OnPrimary` (or ran a dry run) and changed nothing; or `settle-fix` found `OnPrimary` and skipped repair. `status` returns 0 even when it prints a mismatch or "No displays found"; read its output. |
| `1` | An error (e.g. display config could not be read, invalid `--step`, failed `--legacy-reload`), or an unrecognized command was supplied. |
| `2` | `fix` or `settle-fix` moved MPO to the primary and verified it. `fix --legacy-reload` also returns 2 for an already-correct no-op or dry run. |
| `3` | `fix` ran all requested steps without reaching `OnPrimary`, or `settle-fix` remained unresolved after its forced fallback. |
| `4` | `fix` or `settle-fix` detected a dropped display or a changed mode/position/refresh/HDR state and stopped. |

`fix`, `settle-fix` and deprecated `watch` append timestamped progress (each step, path order, flags and verification results) to `%LOCALAPPDATA%\mpofix.log` for the account running the task. Final status tables are console-only, and `status` does not write the log. Log writes are best-effort, so an unwritable location may leave no file.

Task Scheduler can display application exit code 2 as **`0x2`**. When the action actually launched MpoFix, that is MpoFix's success result, not a generic failure. Check Task History and the latest log entry to distinguish it from a scheduler launch/path error. Treat `0` and `2` as successful MpoFix outcomes, with the command-specific caveats above.

### Scripting Contract

Scripts that call MpoFix can rely on the following, from `v1.0.0` on. Changing any of it is a breaking change: it gets a new major version and is called out in the release notes. Anything not listed here (log wording, step details, column widths) may change in any release.

**Commands that never reset a display link.** `status` only reads. `fix`, `fix --gentle`, `fix --step N` and `settle-fix` use the [repair steps](#repair-steps) and never NVAPI `DriverReloadAllowed` / `ForceModeEnumeration` or CCD `SDC_FORCE_MODE_ENUMERATION`; only `fix --legacy-reload` does. `--gentle` stays accepted as an alias of the default `fix` behaviour so older scripts keep working.

**When a repair can happen.** `fix` without `--force` changes nothing when detection is `OnPrimary` (exit `0`) and does repair on `OffPrimary` or `Unknown`. A caller that must never touch the displays on `Unknown` should run `status` first and call `fix` only on a mismatch. `settle-fix` always ends with a forced attempt when its checks never reach `OnPrimary`, so it is not a conditional command.

**`status` output.** Exit code `0` whenever it ran, whatever it found; read the output, not the exit code:

- With no active displays: `No displays found.` on **stderr**, nothing on stdout.
- Otherwise, a header line starting with `Display`, a dashed line, then one row per active display: GDI name (`\\.\DISPLAYn`), monitor name, then three integers (`Planes`, `RGB`, `YUV`), then `YES` in the Primary column for the primary and `YES`/`no` for MPO. Monitor names can contain spaces, so match the three integers after the name rather than splitting on whitespace, e.g. `^\s*\\\\\.\\DISPLAY\d+\s+(.+?)\s+(\d+)\s+(\d+)\s+(\d+)\b`.
- After a blank line, exactly one verdict line, which maps to the detector's tri-state:

| Verdict line prefix | State |
| --- | --- |
| `OK: MPO active on primary display (<monitor>)` | `OnPrimary` |
| `MISMATCH: MPO on <monitor>, but primary is <monitor>` (followed by a hint line) | `OffPrimary` |
| `WARNING: No display has MPO planes assigned.` | `Unknown` |

Treat any other output, a timeout or a non-zero exit from `status` as `Unknown`.

**Exit codes of `fix` and `settle-fix`** are those in [Exit Codes and Logs](#exit-codes-and-logs). How a caller should read them:

| Code | Caller action |
| --- | --- |
| `0`, `2` | Success: MPO is on the primary (`0` without a change, `2` after a verified repair). |
| `3` | Every step ran and MPO is still off the primary. No display dropped or changed mode, position, refresh rate or HDR state; MpoFix has nothing further to try. |
| `4` | A display dropped, or its mode, position, refresh rate or HDR state changed, during a repair. MpoFix has already watched up to 60 s for it to come back; treat it as a display drop and restore the layout. |
| `1` | Error or bad arguments; nothing was changed (except a failed `--legacy-reload`). |

**Timing.** `status` takes well under a second. `fix` takes a few seconds per step (3 s of verification each); when a display drops it adds up to 60 s of recovery watching, so allow about 75 s before treating `fix` as hung. `settle-fix` is bounded by its attempts (see [Settle and Retry Behavior](#settle-and-retry-behavior)).

**Log lines.** `fix` and `settle-fix` lines in `%LOCALAPPDATA%\mpofix.log` start with a local timestamp, `[yyyy-MM-dd HH:mm:ss] `, so a caller can pick out the entries near a display event. `status` never writes the log.

**Unknown command.** Prints usage to stderr (ending with the exit-code summary) and exits `1` without touching the displays.

## Automation with Windows Task Scheduler

Use an event-driven task rather than a frequent polling loop. Only enable automatic repairs after confirming the tool is useful on your setup; it does not detect whether a game or stream is active.

### Create the Task

Open **Task Scheduler**, select **Task Scheduler Library**, and choose **Create Task** (not Create Basic Task). Name it `MpoFix`.

On **General**, select the Windows account that owns the interactive desktop, choose **Run only when user is logged on**, and leave **Run with highest privileges** unchecked. Do not use SYSTEM, a service account, or a Session 0 task: the repair is intended for your interactive displays, not a background service desktop.

On **Actions**, create a **Start a program** action:

| Field | Example value |
| --- | --- |
| Program/script | `C:\Tools\MpoFix\mpofix.exe` |
| Add arguments | `settle-fix --delay=15 --retries=3` |
| Start in | `C:\Tools\MpoFix` |

Use the absolute executable path, keep arguments in their separate field, and enter the directory in **Start in** without quotes.

### Choose Triggers

On **Triggers**, add **At log on**, selecting **Specific user** and the same account as above.

For wake handling, add **On an event** with a **Basic** event filter:

| Field | Wake-event example |
| --- | --- |
| Log | `System` |
| Source | `Microsoft-Windows-Power-Troubleshooter` (may display as `Power-Troubleshooter`) |
| Event ID | `1` |

**Verify this event on your own system** in Event Viewer > Windows Logs > System after a normal wake; check its provider and message. This is an example, not a universal wake trigger. Modern Standby, hardware, and Windows versions can produce different events or timing.

A locked desktop can still have a logged-on user, so a wake event may start the task before unlock. That does not guarantee the displays are ready: detection can remain `Unknown`, and bounded retries eventually reach the forced fallback. If wake handling is unreliable, consider **On workstation unlock** for the specific user as a separate alternative trigger. Do not equate unlock with wake or stack redundant triggers unnecessarily. MpoFix already supplies its own settling delay.

### Settings and Conditions

On **Settings**, enable **Allow task to be run on demand** and set **If the task is already running, then the following rule applies** to **Do not start a new instance**. This prevents overlapping runs of this task, not separate manual MpoFix processes or other task definitions.

Leave trigger repetition and automatic restart-on-failure disabled: `settle-fix` already retries, and exit code 2 is a successful application result. Avoid short-interval schedules that might reconfigure displays during a game or stream.

On **Conditions**, leave **Wake the computer to run this task** unchecked; the task should respond to a wake, not cause one. Choose AC/battery restrictions to suit your machine and remember those conditions can prevent execution. Do not require the computer to be idle if you want the logon/wake action to run promptly.

### Check or Remove the Task

Save the task. At a convenient time when you are not gaming or streaming, right-click it and choose **Run**. This performs a real repair if needed and may flicker the displays. A console window may appear because the task runs in your interactive session.

After it finishes, check **Last Run Result**, `%LOCALAPPDATA%\mpofix.log`, and the task's **History** tab (enable **All Tasks History** if needed). Run `status` manually to inspect the current counts. A missing log can mean the process never started; check the published files, runtime, task account, action path, and conditions before assuming a display problem.

To stop future automation, right-click the task and choose **Disable**, or **Delete** to remove it. Neither changes driver settings or registry values, and neither reverses a repair already applied. Disabling future launches does not cancel a run already in progress.

Microsoft references: [task triggers](https://learn.microsoft.com/en-us/windows/win32/taskschd/task-triggers), [interactive logon type](https://learn.microsoft.com/en-us/windows/win32/api/taskschd/ne-taskschd-task_logon_type), [task security contexts](https://learn.microsoft.com/en-us/windows/win32/taskschd/security-contexts-for-running-tasks), [instance policies](https://learn.microsoft.com/en-us/windows/win32/api/taskschd/ne-taskschd-task_instances_policy), and [WakeToRun](https://learn.microsoft.com/en-us/windows/win32/taskschd/taskschedulerschema-waketorun-settingstype-element).

### Optional: Stream-End Integration

Only request a repair **after the full host streaming session has ended, virtual displays have been torn down, and the intended physical primary display has returned**. A brief client disconnect while the host session persists is not that event. Sunshine, Apollo, Vibepollo, Steam, and community tooling differ in hook support and teardown order; there is no universal copy-paste hook.

Where your host provides a suitable post-teardown hook, it can request the existing interactive task instead of directly waiting for MpoFix:

```text
schtasks /run /tn "MpoFix"
```

[`schtasks /run`](https://learn.microsoft.com/en-us/windows-server/administration/windows-commands/schtasks-run) requests a separate task run; it does not wait through MpoFix's settling and repair sequence. Its own result concerns the launch request, not the eventual repair. The calling account must have permission to run the task, and the configured desktop user must still be logged on. Do not switch the repair task to SYSTEM to work around permissions.

Keep this integration best-effort and outside the stream lifecycle's critical path: use the host's asynchronous/non-blocking hook mechanism, do not wait for repair completion, and do not make stream startup or teardown conditional on a successful launch or repair. A synchronous script ending with `exit 0` still waits for everything before that line; it is not asynchronous. If your host cannot isolate the hook this way, use the logon/wake task alone.

## License

MIT
