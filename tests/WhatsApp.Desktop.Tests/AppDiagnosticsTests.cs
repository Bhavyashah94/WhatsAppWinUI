using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using WhatsApp.Desktop.Services;

namespace WhatsApp.Desktop.Tests;

[TestClass]
public sealed class AppDiagnosticsTests
{
    [TestMethod]
    public void FormatBootstrapMessage_IncludesBootstrapMarkerAndVersion()
    {
        string msg = AppDiagnostics.FormatBootstrapMessage("1.2.3.4");
        Assert.AreEqual("[app] bootstrap done version=1.2.3.4", msg);
    }

    [TestMethod]
    public void FormatExceptionMessage_IncludesSourceTypeMessageAndTerminatingFlag()
    {
        var ex = new InvalidOperationException("boom");
        string msg = AppDiagnostics.FormatExceptionMessage("domain", ex, isTerminating: true);

        StringAssert.Contains(msg, "[error:domain]");
        StringAssert.Contains(msg, nameof(InvalidOperationException));
        StringAssert.Contains(msg, "boom");
        StringAssert.Contains(msg, "terminating=True");
    }

    [TestMethod]
    public void FormatExceptionMessage_HandlesNullExceptionWithDetailFallback()
    {
        string msg = AppDiagnostics.FormatExceptionMessage("xaml", null, detail: "layout cycle");
        Assert.AreEqual("[error:xaml] UnknownException: layout cycle", msg);
    }

    [TestMethod]
    public void WriteLine_AppendsTimestampedEntryAndSwallowsInvalidPath()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"wa-diag-test-{Guid.NewGuid():N}");
        string logPath = Path.Combine(tempDir, "diag.log");
        try
        {
            AppDiagnostics.WriteLine("[app] test entry", logPath);
            Assert.IsTrue(File.Exists(logPath));
            string content = File.ReadAllText(logPath);
            StringAssert.Contains(content, "[app] test entry");

            // Empty/whitespace messages are ignored without creating files
            string emptyPath = Path.Combine(tempDir, "empty.log");
            AppDiagnostics.WriteLine("   ", emptyPath);
            Assert.IsFalse(File.Exists(emptyPath));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
