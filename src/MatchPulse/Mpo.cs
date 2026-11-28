using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Win32;

namespace MatchPulse;

/// <summary>
/// Multiplane Overlay (MPO): Windows may hand a borderless game straight to the display, past the desktop picture
/// that screen capture sees. Turning MPO off (<c>OverlayTestMode = 5</c>, system wide, after a restart) makes Windows compose it again.
/// </summary>
public static class Mpo
{
    const string Key = @"SOFTWARE\Microsoft\Windows\Dwm";

    /// <summary>False once the value is set (it applies after the next Windows restart).</summary>
    public static bool On()
    {
        using var key = Registry.LocalMachine.OpenSubKey(Key);
        return key?.GetValue("OverlayTestMode") is not 5;
    }

    /// <summary>Sets the value with reg.exe as admin (one UAC prompt). False when the Player declined or it failed.</summary>
    public static bool TurnOff()
    {
        try
        {
            using var reg = Process.Start(new ProcessStartInfo("reg.exe", $@"add ""HKLM\{Key}"" /v OverlayTestMode /t REG_DWORD /d 5 /f")
            {
                UseShellExecute = true, // lets Windows show the UAC prompt
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            })!;
            reg.WaitForExit();
            return reg.ExitCode == 0;
        }
        catch (Win32Exception)
        {
            return false; // UAC declined
        }
    }
}
