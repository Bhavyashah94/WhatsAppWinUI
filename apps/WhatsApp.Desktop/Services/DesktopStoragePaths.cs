using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace WhatsApp.Desktop.Services;

/// <summary>
/// Isolated filesystem locations for WhatsApp.Desktop (completely separate from WhatsApp.Cli).
/// </summary>
public static class DesktopStoragePaths
{
    public static string AppDataDirectory
    {
        get
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData))
            {
                localAppData = Path.GetTempPath();
            }

            return Path.Combine(localAppData, "WhatsAppDesktop");
        }
    }

    public static string DatabasePath => Path.Combine(AppDataDirectory, "wa.db");

    public static string ProfilePicturesDirectory => Path.Combine(AppDataDirectory, "profile_pictures");

    public static string SyncDiagnosticLogPath => Path.Combine(AppDataDirectory, "sync_diag.log");

    public static string GetProfilePictureCachePath(string chatJid)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(chatJid);
        string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(chatJid)));
        return Path.Combine(ProfilePicturesDirectory, $"{hash}.jpg");
    }
}
