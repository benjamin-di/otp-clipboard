using System.Diagnostics;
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
    public async Task OnlySixBooleanPreferencesReachDiskAndRoundTrip()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(dir.FullName, AppPreferences.FileName);
            var preferences = new AppPreferences
            {
                PhoneLinkOnly = true,
                ShowPopup = false,
                AutoClearClipboard = false,
                AllowLocalBridgePipe = true,
                RequireUnlock = true,
                WatchLocalOutlook = false,
            };
            await preferences.SaveAsync(path);
            Assert.Equal(path, Assert.Single(Directory.GetFiles(dir.FullName)));

            string[] lines = (await File.ReadAllTextAsync(path))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            Assert.Equal(6, lines.Length);
            Assert.Contains("PhoneLinkOnly=true", lines);
            Assert.Contains("ShowPopup=false", lines);
            Assert.Contains("AutoClearClipboard=false", lines);
            Assert.Contains("AllowLocalBridgePipe=true", lines);
            Assert.Contains("RequireUnlock=true", lines);
            Assert.Contains("WatchLocalOutlook=false", lines);

            var reloaded = await AppPreferences.LoadAsync(path);
            Assert.True(reloaded.PhoneLinkOnly);
            Assert.False(reloaded.ShowPopup);
            Assert.False(reloaded.AutoClearClipboard);
            Assert.True(reloaded.AllowLocalBridgePipe);
            Assert.True(reloaded.RequireUnlock);
            Assert.False(reloaded.WatchLocalOutlook);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void AllowLocalBridgePipeAndRequireUnlockDefaultToFalseAndOutlookDefaultsToTrue()
    {
        var defaults = new AppPreferences();
        Assert.False(defaults.AllowLocalBridgePipe);
        Assert.False(defaults.RequireUnlock);
        Assert.True(defaults.WatchLocalOutlook);
        string formatted = AppPreferences.FormatKeyValue(defaults);
        Assert.Contains("AllowLocalBridgePipe=false", formatted);
        Assert.Contains("RequireUnlock=false", formatted);
        Assert.Contains("WatchLocalOutlook=true", formatted);
    }

    [Fact]
    public async Task LegacyPreferencesJsonMigratesOnceToKeyValueConfig()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string legacyPath = Path.Combine(dir.FullName, AppPreferences.LegacyFileName);
            string cfgPath = Path.Combine(dir.FullName, AppPreferences.FileName);
            await File.WriteAllTextAsync(legacyPath, """
                {
                  "PhoneLinkOnly": false,
                  "ShowPopup": true,
                  "AutoClearClipboard": false
                }
                """);

            var migrated = await AppPreferences.LoadAsync(cfgPath);
            Assert.False(migrated.PhoneLinkOnly);
            Assert.True(migrated.ShowPopup);
            Assert.False(migrated.AutoClearClipboard);
            Assert.True(File.Exists(cfgPath));

            // Subsequent load reads preferences.cfg rather than legacy JSON.
            await File.WriteAllTextAsync(legacyPath, """{ "PhoneLinkOnly": true }""");
            var reloaded = await AppPreferences.LoadAsync(cfgPath);
            Assert.False(reloaded.PhoneLinkOnly);
            Assert.True(reloaded.ShowPopup);
            Assert.False(reloaded.AutoClearClipboard);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void ParseKeyValueHandlesCommentsWhitespaceAndUnknownKeys()
    {
        var parsed = AppPreferences.ParseKeyValue("""
            # comment line
            PhoneLinkOnly = false
            UnknownKey = true
            ShowPopup = invalid
            AutoClearClipboard=false
            """);

        Assert.False(parsed.PhoneLinkOnly);
        Assert.True(parsed.ShowPopup); // invalid value keeps default
        Assert.False(parsed.AutoClearClipboard);
    }
}
