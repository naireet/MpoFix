using NvAPIWrapper.Native;
using NvAPIWrapper.Native.Display;

namespace MpoFix;

/// <summary>
/// LEGACY (<c>fix --legacy-reload</c> only): reapplies the NVIDIA display config with
/// DriverReloadAllowed | ForceModeEnumeration. This resets the display links, which incidentally
/// re-assigns the MPO planes, but can drop an HDMI 2.1 monitor for ~40 s or permanently.
/// The default fix is <see cref="GentleFixer"/>.
/// </summary>
internal static class MpoFixer
{
    /// <summary>
    /// Checks if MPO is on the wrong display and triggers NVAPI reconfiguration if needed.
    /// Returns true if MPO ended up on the primary display (verified post-fix).
    /// </summary>
    internal static bool Fix(bool dryRun = false, bool force = false)
    {
        if (!force && MpoDetector.IsMpoOnPrimary())
        {
            Console.WriteLine("MPO is already on the primary display. No fix needed.");
            return true;
        }

        try
        {
            GeneralApi.Initialize();

            var pathInfos = DisplayApi.GetDisplayConfig();

            if (pathInfos.Length == 0)
            {
                Console.Error.WriteLine("ERROR: No display paths returned from NVAPI.");
                return false;
            }

            Console.WriteLine($"Found {pathInfos.Length} display path(s).");

            if (dryRun)
            {
                Console.WriteLine("Dry run — would reapply config with FORCE flags.");
                return true;
            }

            // Reapply the SAME config with force flags — triggers driver reconfiguration
            var flags = DisplayConfigFlags.DriverReloadAllowed
                      | DisplayConfigFlags.ForceModeEnumeration;

            DisplayApi.SetDisplayConfig(pathInfos, flags);

            Console.WriteLine("Display config reapplied with FORCE flags.");

            // Verify MPO actually moved
            Thread.Sleep(1500);
            var state = MpoDetector.GetMpoState();
            if (state == MpoState.OnPrimary)
            {
                Console.WriteLine("Verified: MPO is now on primary display.");
                return true;
            }
            else
            {
                Console.Error.WriteLine($"WARNING: Post-fix verification returned {state}.");
                return false;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"NVAPI error: {ex.Message}");
            return false;
        }
        finally
        {
            try { GeneralApi.Unload(); } catch { }
        }
    }
}
