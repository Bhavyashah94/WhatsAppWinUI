using System.IO;

namespace WhatsApp.Desktop.Services;

/// <summary>
/// Isolated filesystem locations for WhatsApp.Desktop (completely separate from WhatsApp.Cli).
/// </summary>
public static class DesktopStoragePaths
{
    public static string AppDataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "WhatsAppDesktop");

    public static string DatabasePath => Path.Combine(AppDataDirectory, "wa.db");
}
