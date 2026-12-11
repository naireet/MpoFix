using MpoFix;

// Exit codes: 0=ok (already correct), 1=error, 2=fixed successfully, 3=unresolved, 4=display dropped/changed (gentle)
const int EXIT_OK = 0;
const int EXIT_ERROR = 1;
const int EXIT_FIXED = 2;
const int EXIT_UNRESOLVED = 3;
const int EXIT_DISPLAY_DISTURBED = 4;

// File logging for hidden scheduled task visibility
var logPath = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
    "mpofix.log");

void Log(string message)
{
    var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}";
    Console.WriteLine(line);
    try { File.AppendAllText(logPath, line + Environment.NewLine); } catch { }
}

if (args.Length == 0 || args[0] is "status" or "-s")
{
    MpoDetector.PrintStatus();
    return EXIT_OK;
}

if (args[0] is "fix" or "-f")
{
    bool dryRun = args.Contains("--dry-run");
    bool force = args.Contains("--force");
    bool legacyReload = args.Contains("--legacy-reload");

    string? step = null;
    int stepIdx = Array.IndexOf(args, "--step");
    var stepEq = args.FirstOrDefault(a => a.StartsWith("--step="));
    if (stepIdx >= 0)
        step = stepIdx + 1 < args.Length ? args[stepIdx + 1] : "";
    else if (stepEq is not null)
        step = stepEq["--step=".Length..];

    if (legacyReload && (step is not null || args.Contains("--gentle")))
    {
        Console.Error.WriteLine("--legacy-reload cannot be combined with --gentle or --step.");
        return EXIT_ERROR;
    }

    if (step is not null && !GentleFixer.Steps.Contains(step))
    {
        Console.Error.WriteLine($"Invalid --step '{step}'. Valid: {string.Join(", ", GentleFixer.Steps)}");
        return EXIT_ERROR;
    }

    Console.WriteLine("=== Before ===");
    MpoDetector.PrintStatus();
    Console.WriteLine();

    if (legacyReload)
    {
        Console.Error.WriteLine("WARNING: --legacy-reload uses NVAPI DriverReloadAllowed|ForceModeEnumeration.");
        Console.Error.WriteLine("         This resets the display links and can drop an HDMI 2.1 monitor for ~40 s (or permanently).");
        Log($"fix --legacy-reload invoked (dryRun={dryRun}, force={force})");

        bool ok = MpoFixer.Fix(dryRun: dryRun, force: force);
        Log($"fix --legacy-reload result: {(ok ? "ok" : "failed")}");
        if (!ok) return EXIT_ERROR;

        if (!dryRun)
        {
            Console.WriteLine();
            Console.WriteLine("=== After ===");
            MpoDetector.PrintStatus();
        }
        return EXIT_FIXED;
    }

    var result = GentleFixer.Run(Log, step, dryRun, force);

    if (!dryRun && result != GentleResult.AlreadyOk)
    {
        Console.WriteLine();
        Console.WriteLine("=== After ===");
        MpoDetector.PrintStatus();
    }

    return ToExitCode(result);
}

if (args[0] is "settle-fix" or "settle" or "-sf")
{
    int delay = 15;
    int retries = 3;
    var delayArg = args.FirstOrDefault(a => a.StartsWith("--delay="));
    if (delayArg is not null && int.TryParse(delayArg.Split('=')[1], out int parsedDelay))
        delay = Math.Max(1, parsedDelay);
    var retriesArg = args.FirstOrDefault(a => a.StartsWith("--retries="));
    if (retriesArg is not null && int.TryParse(retriesArg.Split('=')[1], out int parsedRetries))
        retries = Math.Max(1, parsedRetries);

    return SettleFix(delay, retries);
}

// Legacy watch mode — redirect to settle-fix
if (args[0] is "watch" or "-w")
{
    Console.Error.WriteLine("NOTE: 'watch' is deprecated. Use 'settle-fix' instead.");
    int timeout = 60;
    var timeoutArg = args.FirstOrDefault(a => a.StartsWith("--timeout="));
    if (timeoutArg is not null && int.TryParse(timeoutArg.Split('=')[1], out int parsedTimeout))
        timeout = Math.Max(10, parsedTimeout);

    int delay = Math.Max(1, Math.Min(timeout / 4, 20));
    Log($"Redirecting watch --timeout={timeout} to settle-fix");
    return SettleFix(delay, 3);
}

PrintUsage();
return EXIT_ERROR;

int ToExitCode(GentleResult result) => result switch
{
    GentleResult.AlreadyOk => EXIT_OK,
    GentleResult.Fixed => EXIT_FIXED,
    GentleResult.Unresolved => EXIT_UNRESOLVED,
    GentleResult.DisplayDisturbed => EXIT_DISPLAY_DISTURBED,
    _ => EXIT_ERROR,
};

// Wait for displays to settle, then detect and run the gentle fix with retries.
// A display drop/change aborts immediately rather than retrying.
int SettleFix(int delay, int retries)
{
    Log($"settle-fix started (delay={delay}s, retries={retries}, mode=gentle)");

    // Initial delay for display topology to stabilize after wake
    Log($"Waiting {delay}s for displays to settle...");
    Thread.Sleep(delay * 1000);

    for (int attempt = 1; attempt <= retries; attempt++)
    {
        var state = MpoDetector.GetMpoState();
        Log($"Attempt {attempt}/{retries}: state={state}");

        switch (state)
        {
            case MpoState.OnPrimary:
                Log("MPO already on primary — no fix needed.");
                return EXIT_OK;

            case MpoState.OffPrimary:
                Log("MISMATCH detected — confirming in 5s...");
                Thread.Sleep(5000);

                if (MpoDetector.GetMpoState() == MpoState.OnPrimary)
                {
                    Log("False positive — MPO now correct, skipping fix.");
                    return EXIT_OK;
                }

                Log("MISMATCH confirmed — running gentle fix...");
                var result = GentleFixer.Run(Log, step: null, dryRun: false, force: false);
                switch (result)
                {
                    case GentleResult.Fixed:
                        Log("Fix applied and verified.");
                        MpoDetector.PrintStatus();
                        return EXIT_FIXED;
                    case GentleResult.AlreadyOk:
                        Log("MPO now correct — no fix needed.");
                        return EXIT_OK;
                    case GentleResult.DisplayDisturbed:
                        Log("ABORT: a display dropped or changed during the gentle fix — not retrying.");
                        MpoDetector.PrintStatus();
                        return EXIT_DISPLAY_DISTURBED;
                    default:
                        Log($"Gentle fix did not resolve ({result}).");
                        break;
                }
                break;

            case MpoState.Unknown:
                Log("Detection returned Unknown (displays not ready).");
                break;
        }

        if (attempt < retries)
        {
            int backoff = delay * attempt;
            Log($"Backing off {backoff}s before retry...");
            Thread.Sleep(backoff * 1000);
        }
    }

    // Last resort: gentle fix even if detection is uncertain
    Log("Retries exhausted — attempting forced gentle fix...");
    var forced = GentleFixer.Run(Log, step: null, dryRun: false, force: true);
    if (forced == GentleResult.Fixed)
    {
        Log("Forced gentle fix applied and verified.");
        MpoDetector.PrintStatus();
        return EXIT_FIXED;
    }
    if (forced == GentleResult.DisplayDisturbed)
    {
        Log("ABORT: a display dropped or changed during the forced gentle fix.");
        MpoDetector.PrintStatus();
        return EXIT_DISPLAY_DISTURBED;
    }

    Log("UNRESOLVED: Could not fix MPO assignment.");
    MpoDetector.PrintStatus();
    return EXIT_UNRESOLVED;
}

void PrintUsage()
{
    Console.Error.WriteLine("Usage: mpofix [status|fix|settle-fix] [options]");
    Console.Error.WriteLine();
    Console.Error.WriteLine("Commands:");
    Console.Error.WriteLine("  status             Show per-display MPO plane assignment");
    Console.Error.WriteLine("  fix                Fix MPO if on wrong display (skips if already correct). Gentle, non-resetting:");
    Console.Error.WriteLine("                     1a/1b) CCD commit with primary path first (1b adds NO_OPTIMIZATION),");
    Console.Error.WriteLine("                     2) NVAPI commit 0x10, 3) NVAPI sourceId=0 commit 0x10. Aborts on display drop");
    Console.Error.WriteLine("  settle-fix         Wait for displays to settle, detect + gentle fix with retries");
    Console.Error.WriteLine("  watch              (deprecated) Alias for settle-fix");
    Console.Error.WriteLine();
    Console.Error.WriteLine("Options:");
    Console.Error.WriteLine("  --force            Run the fix even if MPO looks correct");
    Console.Error.WriteLine("  --step N           fix only: run just step 1 (1a + 1b retry), 1a, 1b, 2 or 3");
    Console.Error.WriteLine("  --gentle           fix only: accepted alias for the default behaviour");
    Console.Error.WriteLine("  --legacy-reload    fix only: OLD NVAPI DriverReloadAllowed|ForceModeEnumeration reset.");
    Console.Error.WriteLine("                     Can drop HDMI 2.1 displays; use only as a last resort");
    Console.Error.WriteLine("  --dry-run          fix only: show what would happen without making changes");
    Console.Error.WriteLine("  --delay=N          Settle delay in seconds before first check (default: 15)");
    Console.Error.WriteLine("  --retries=N        Max retry attempts (default: 3)");
    Console.Error.WriteLine();
    Console.Error.WriteLine("Exit codes: 0=ok, 1=error, 2=fixed, 3=unresolved, 4=display dropped/changed");
}
