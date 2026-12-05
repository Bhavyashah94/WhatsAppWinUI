using System.IO;
using System.Security.Cryptography;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using WhatsApp.Desktop.Services;

namespace WhatsApp.Desktop.Tests;

[TestClass]
public sealed class DesktopStoragePathsTests
{
    [TestMethod]
    public void AppDataDirectory_IsRootedAndUsesWhatsAppDesktopFolder()
    {
        string appDataDir = DesktopStoragePaths.AppDataDirectory;

        Assert.IsTrue(Path.IsPathRooted(appDataDir));
        Assert.AreEqual("WhatsAppDesktop", Path.GetFileName(appDataDir));
    }

    [TestMethod]
    public void DerivedPaths_AreLocatedInsideAppDataDirectory()
    {
        string appDataDir = DesktopStoragePaths.AppDataDirectory;

        Assert.AreEqual(Path.Combine(appDataDir, "wa.db"), DesktopStoragePaths.DatabasePath);
        Assert.AreEqual(Path.Combine(appDataDir, "profile_pictures"), DesktopStoragePaths.ProfilePicturesDirectory);
        Assert.AreEqual(Path.Combine(appDataDir, "sync_diag.log"), DesktopStoragePaths.SyncDiagnosticLogPath);
    }

    [TestMethod]
    public void GetProfilePictureCachePath_ReturnsDeterministicSha256JpgPath()
    {
        const string jid = "15551234567@s.whatsapp.net";
        string expectedHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(jid)));
        string expectedPath = Path.Combine(DesktopStoragePaths.ProfilePicturesDirectory, $"{expectedHash}.jpg");

        string actualPath = DesktopStoragePaths.GetProfilePictureCachePath(jid);

        Assert.AreEqual(expectedPath, actualPath);
        Assert.AreEqual(actualPath, DesktopStoragePaths.GetProfilePictureCachePath(jid));
    }

    [TestMethod]
    public void GetProfilePictureCachePath_ThrowsForNullOrWhitespace()
    {
        Assert.ThrowsException<ArgumentNullException>(() => DesktopStoragePaths.GetProfilePictureCachePath(null!));
        Assert.ThrowsException<ArgumentException>(() => DesktopStoragePaths.GetProfilePictureCachePath(string.Empty));
        Assert.ThrowsException<ArgumentException>(() => DesktopStoragePaths.GetProfilePictureCachePath("   "));
    }
}
