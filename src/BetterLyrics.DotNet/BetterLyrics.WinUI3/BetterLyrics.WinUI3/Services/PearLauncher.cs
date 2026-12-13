using Microsoft.Extensions.Logging;
using System;
using System.Diagnostics;
using System.IO;

namespace BetterLyrics.WinUI3.Services;

/// <summary>Starts Pear Desktop (YouTube Music app) in the background so BetterLyrics is the only window needed.</summary>
public static class PearLauncher
{
    public static string ExecutablePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Programs", "youtube-music", "YouTube Music.exe");

    public static bool IsRunning()
    {
        var processes = Process.GetProcessesByName("YouTube Music");
        foreach (var p in processes) p.Dispose();
        return processes.Length > 0;
    }

    /// <summary>Starts Pear with --hidden (personal build keeps its window closed) if it isn't running.</summary>
    public static void EnsureRunning(ILogger logger)
    {
        try
        {
            if (IsRunning() || !File.Exists(ExecutablePath)) return;
            Process.Start(new ProcessStartInfo(ExecutablePath, "--hidden") { UseShellExecute = false })?.Dispose();
            logger.LogInformation("Started Pear in the background");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not start Pear");
        }
    }

    /// <summary>Shows Pear's window (a second launch focuses the running instance).</summary>
    public static void Show(ILogger logger)
    {
        try
        {
            if (File.Exists(ExecutablePath))
                Process.Start(new ProcessStartInfo(ExecutablePath) { UseShellExecute = false })?.Dispose();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not show Pear");
        }
    }
}
