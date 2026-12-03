using System.Diagnostics;
using System.Text.Json;
using OtpClipboard.Services;
using Xunit;

namespace OtpClipboard.Windows.Tests;

public class PreferenceStorageTests
{
    [Fact]
    public void ProviderErrorsKeepNotificationTextAndDigitsOutOfDiagnostics()
    {
        const string syntheticBody = "Example sender: verification code 482910";
        using var output = new StringWriter();
        using var listener = new TextWriterTraceListener(output);
        Trace.Listeners.Add(listener);
        try
        {
            BackgroundWork.Report("Test provider", new InvalidOperationException(syntheticBody));
            listener.Flush();
            string message = output.ToString();
            Assert.Contains("InvalidOperationException", message);
            Assert.DoesNotContain("Example sender", message);
            Assert.DoesNotContain("482910", message);
        }
        finally { Trace.Listeners.Remove(listener); }
    }

    [Fact]
    public async Task OnlyThreeBooleanPreferencesReachDisk()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(dir.FullName, AppPreferences.FileName);
            var preferences = new AppPreferences { ShowPopup = false };
            await preferences.SaveAsync(path);
            Assert.Equal(path, Assert.Single(Directory.GetFiles(dir.FullName)));
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path));
            var fields = document.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetBoolean());
            Assert.Equal(3, fields.Count);
            Assert.True(fields["PhoneLinkOnly"]);
            Assert.False(fields["ShowPopup"]);
            Assert.True(fields["AutoClearClipboard"]);
        }
        finally { dir.Delete(recursive: true); }
    }
}
