using System.Diagnostics;
using OtpClipboard.Services;
using Xunit;

namespace OtpClipboard.Windows.Tests;

public class PreferenceStorageTests
{
    private const string SyntheticTokenHashUpper =
        "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";
    private const string SyntheticTokenHashLower =
        "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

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
    public async Task FreshDefaultsAndMissingFileRequireConfirmationWithBroadSourcesOff()
    {
        var defaults = new AppPreferences();
        Assert.False(defaults.ConsentConfirmed);
        Assert.True(defaults.WatchPhone);
        Assert.False(defaults.WatchLocalOutlook);
        Assert.False(defaults.WatchOtherApps);
        Assert.False(defaults.AllowLocalBridgePipe);
        Assert.True(defaults.ShowPopup);
        Assert.True(defaults.AutoClearClipboard);
        Assert.False(defaults.RequireUnlock);
        Assert.Null(defaults.UnlockTokenHash);
        Assert.True(defaults.NeedsNotificationAccess);

        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string missingPath = Path.Combine(dir.FullName, AppPreferences.FileName);
            var loaded = await AppPreferences.LoadAsync(missingPath);
            Assert.False(loaded.ConsentConfirmed);
            Assert.True(loaded.WatchPhone);
            Assert.False(loaded.WatchLocalOutlook);
            Assert.False(loaded.WatchOtherApps);
            Assert.False(loaded.AllowLocalBridgePipe);
            Assert.True(loaded.ShowPopup);
            Assert.True(loaded.AutoClearClipboard);
            Assert.False(loaded.RequireUnlock);
            Assert.Null(loaded.UnlockTokenHash);
            Assert.False(File.Exists(missingPath));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public void NeedsNotificationAccessTracksSourceFlags()
    {
        var bridgeOnly = new AppPreferences
        {
            ConsentConfirmed = true,
            WatchPhone = false,
            WatchLocalOutlook = false,
            WatchOtherApps = false,
            AllowLocalBridgePipe = true,
        };
        Assert.False(bridgeOnly.NeedsNotificationAccess);

        bridgeOnly.WatchOtherApps = true;
        Assert.True(bridgeOnly.WatchOtherApps);
        Assert.True(bridgeOnly.NeedsNotificationAccess);

        bridgeOnly.WatchOtherApps = false;
        Assert.False(bridgeOnly.WatchOtherApps);
        Assert.False(bridgeOnly.NeedsNotificationAccess);

        bridgeOnly.WatchLocalOutlook = true;
        Assert.True(bridgeOnly.NeedsNotificationAccess);

        bridgeOnly.WatchLocalOutlook = false;
        bridgeOnly.WatchPhone = true;
        Assert.True(bridgeOnly.NeedsNotificationAccess);
    }

    [Fact]
    public async Task VersionedPreferencesRoundTripConfirmedOptOutsAndNormalizedHash()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(dir.FullName, AppPreferences.FileName);
            var preferences = new AppPreferences
            {
                ConsentConfirmed = true,
                WatchPhone = false,
                WatchLocalOutlook = false,
                WatchOtherApps = false,
                AllowLocalBridgePipe = true,
                ShowPopup = false,
                AutoClearClipboard = false,
                RequireUnlock = true,
                UnlockTokenHash = SyntheticTokenHashUpper,
            };

            await preferences.SaveAsync(path);
            Assert.Equal(path, Assert.Single(Directory.GetFiles(dir.FullName)));

            string[] lines = (await File.ReadAllTextAsync(path))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            Assert.Equal(10, lines.Length);
            Assert.Contains($"Version={AppPreferences.CurrentVersion}", lines);
            Assert.Contains("ConsentConfirmed=true", lines);
            Assert.Contains("WatchPhone=false", lines);
            Assert.Contains("WatchLocalOutlook=false", lines);
            Assert.Contains("WatchOtherApps=false", lines);
            Assert.Contains("AllowLocalBridgePipe=true", lines);
            Assert.Contains("ShowPopup=false", lines);
            Assert.Contains("AutoClearClipboard=false", lines);
            Assert.Contains("RequireUnlock=true", lines);
            Assert.Contains($"UnlockTokenHash={SyntheticTokenHashLower}", lines);
            Assert.DoesNotContain(lines, line => line.StartsWith("PhoneLinkOnly=", StringComparison.OrdinalIgnoreCase));

            var reloaded = await AppPreferences.LoadAsync(path);
            Assert.True(reloaded.ConsentConfirmed);
            Assert.False(reloaded.WatchPhone);
            Assert.False(reloaded.WatchLocalOutlook);
            Assert.False(reloaded.WatchOtherApps);
            Assert.True(reloaded.AllowLocalBridgePipe);
            Assert.False(reloaded.NeedsNotificationAccess);
            Assert.False(reloaded.ShowPopup);
            Assert.False(reloaded.AutoClearClipboard);
            Assert.True(reloaded.RequireUnlock);
            Assert.Equal(SyntheticTokenHashLower, reloaded.UnlockTokenHash);

            // Confirm all-sources-disabled opt-out also round-trips cleanly.
            reloaded.AllowLocalBridgePipe = false;
            reloaded.UnlockTokenHash = null;
            await reloaded.SaveAsync(path);

            var allOff = await AppPreferences.LoadAsync(path);
            Assert.True(allOff.ConsentConfirmed);
            Assert.False(allOff.WatchPhone);
            Assert.False(allOff.WatchLocalOutlook);
            Assert.False(allOff.WatchOtherApps);
            Assert.False(allOff.AllowLocalBridgePipe);
            Assert.False(allOff.NeedsNotificationAccess);
            Assert.Null(allOff.UnlockTokenHash);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task LegacyUnversionedConfigRequiresReconfirmationPreservesHarmlessFlagsAndDisablesBroadSources()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(dir.FullName, AppPreferences.FileName);
            await File.WriteAllTextAsync(path, $"""
                # Legacy unversioned config
                PhoneLinkOnly=false
                WatchLocalOutlook=true
                AllowLocalBridgePipe=true
                ShowPopup=false
                AutoClearClipboard=false
                RequireUnlock=true
                UnlockTokenHash={SyntheticTokenHashUpper}
                """);

            var migrated = await AppPreferences.LoadAsync(path);
            Assert.False(migrated.ConsentConfirmed);
            Assert.True(migrated.WatchPhone);
            Assert.False(migrated.WatchLocalOutlook);
            Assert.False(migrated.WatchOtherApps);
            Assert.False(migrated.AllowLocalBridgePipe);
            Assert.False(migrated.ShowPopup);
            Assert.False(migrated.AutoClearClipboard);
            Assert.True(migrated.RequireUnlock);
            Assert.Equal(SyntheticTokenHashLower, migrated.UnlockTokenHash);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task LegacyPreferencesJsonRequiresReconfirmationPreservesHarmlessFlagsAndYieldsToSavedConfig()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string legacyPath = Path.Combine(dir.FullName, AppPreferences.LegacyFileName);
            string cfgPath = Path.Combine(dir.FullName, AppPreferences.FileName);
            await File.WriteAllTextAsync(legacyPath, """
                {
                  "PhoneLinkOnly": false,
                  "ShowPopup": false,
                  "AutoClearClipboard": false
                }
                """);

            var migrated = await AppPreferences.LoadAsync(cfgPath);
            Assert.False(migrated.ConsentConfirmed);
            Assert.True(migrated.WatchPhone);
            Assert.False(migrated.WatchLocalOutlook);
            Assert.False(migrated.WatchOtherApps);
            Assert.False(migrated.AllowLocalBridgePipe);
            Assert.False(migrated.ShowPopup);
            Assert.False(migrated.AutoClearClipboard);
            Assert.False(File.Exists(cfgPath));

            // Once confirmed and saved, preferences.cfg takes precedence over legacy JSON.
            migrated.ConsentConfirmed = true;
            migrated.WatchPhone = true;
            await migrated.SaveAsync(cfgPath);

            await File.WriteAllTextAsync(legacyPath, """{ "ShowPopup": true, "AutoClearClipboard": true }""");
            var reloaded = await AppPreferences.LoadAsync(cfgPath);
            Assert.True(reloaded.ConsentConfirmed);
            Assert.True(reloaded.WatchPhone);
            Assert.False(reloaded.ShowPopup);
            Assert.False(reloaded.AutoClearClipboard);
        }
        finally { dir.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("")]
    [InlineData("# comment only\n")]
    [InlineData("Version=1\nConsentConfirmed=true\nWatchPhone=true\nWatchLocalOutlook=true\nWatchOtherApps=true\nAllowLocalBridgePipe=true\nShowPopup=true\nAutoClearClipboard=true\nRequireUnlock=false\n")]
    [InlineData("Version=3\nConsentConfirmed=true\nWatchPhone=true\nWatchLocalOutlook=true\nWatchOtherApps=true\nAllowLocalBridgePipe=true\nShowPopup=true\nAutoClearClipboard=true\nRequireUnlock=false\n")]
    [InlineData("Version=abc\nConsentConfirmed=true\n")]
    [InlineData("Version=2\nWatchPhone=true\nWatchLocalOutlook=true\nWatchOtherApps=false\nAllowLocalBridgePipe=false\nShowPopup=true\nAutoClearClipboard=true\nRequireUnlock=false\n")]
    [InlineData("Version=2\nConsentConfirmed=true\nWatchPhone=true\nWatchOtherApps=false\nAllowLocalBridgePipe=false\nShowPopup=true\nAutoClearClipboard=true\nRequireUnlock=false\n")]
    [InlineData("Version=2\nConsentConfirmed=maybe\nWatchPhone=true\nWatchLocalOutlook=false\nWatchOtherApps=false\nAllowLocalBridgePipe=false\nShowPopup=true\nAutoClearClipboard=true\nRequireUnlock=false\n")]
    [InlineData("Version=2\nConsentConfirmed=true\nWatchPhone=true\nWatchLocalOutlook=false\nWatchLocalOutlook=true\nWatchOtherApps=false\nAllowLocalBridgePipe=false\nShowPopup=true\nAutoClearClipboard=true\nRequireUnlock=false\n")]
    [InlineData("Version=2\nConsentConfirmed=true\nWatchPhone=true\nWatchLocalOutlook=false\nWatchOtherApps=false\nAllowLocalBridgePipe=false\nShowPopup=true\nAutoClearClipboard=true\nRequireUnlock=false\nPhoneLinkOnly=false\n")]
    [InlineData("Version=2\nConsentConfirmed=true\nWatchPhone=true\nWatchLocalOutlook=false\nWatchOtherApps=false\nAllowLocalBridgePipe=false\nShowPopup=true\nAutoClearClipboard=true\nRequireUnlock=false\nNotAKeyValueLine\n")]
    [InlineData("Version=2\nConsentConfirmed=true\nWatchPhone=true\nWatchLocalOutlook=false\nWatchOtherApps=false\nAllowLocalBridgePipe=false\nShowPopup=true\nAutoClearClipboard=true\nRequireUnlock=true\nUnlockTokenHash=not-valid-hex\n")]
    [InlineData("ConsentConfirmed=true\nWatchPhone=true\nWatchLocalOutlook=true\n")]
    [InlineData("PhoneLinkOnly=true\nShowPopup=invalid\n")]
    public void InvalidPartialOrUnsupportedKeyValueFailsClosed(string content)
    {
        var parsed = AppPreferences.ParseKeyValue(content);
        AssertFailClosed(parsed);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{ not valid json")]
    [InlineData("[]")]
    [InlineData("""{ "ShowPopup": "yes" }""")]
    [InlineData("""{ "PhoneLinkOnly": 1 }""")]
    [InlineData("""{ "UnlockTokenHash": "too-short" }""")]
    public void CorruptOrInvalidLegacyJsonFailsClosed(string json)
    {
        var parsed = AppPreferences.ParseLegacyJson(json);
        AssertFailClosed(parsed);
    }

    [Fact]
    public async Task UnreadableOrInvalidUtf8FileFailsClosed()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string badUtf8Path = Path.Combine(dir.FullName, AppPreferences.FileName);
            await File.WriteAllBytesAsync(badUtf8Path, [0xFF, 0xFE, 0x80, 0x81]);
            AssertFailClosed(await AppPreferences.LoadAsync(badUtf8Path));

            // Passing a directory path triggers an IO/unauthorized read error and must fail closed.
            AssertFailClosed(await AppPreferences.LoadAsync(dir.FullName));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task InterruptedReplacementCannotRestoreBroaderAccess()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(dir.FullName, AppPreferences.FileName);
            var prior = new AppPreferences { ConsentConfirmed = true, WatchLocalOutlook = true };
            await prior.SaveAsync(path);
            var restricted = new AppPreferences { ConsentConfirmed = true };
            await Assert.ThrowsAsync<OperationCanceledException>(() =>
                restricted.SaveAsync(path, () => throw new OperationCanceledException()));
            AssertFailClosed(await AppPreferences.LoadAsync(path));
        }
        finally { dir.Delete(recursive: true); }
    }

    [Fact]
    public async Task SaveFailureInvalidatesPriorConsentAcrossRestartAndThrowsForUi()
    {
        var dir = Directory.CreateTempSubdirectory();
        string path = Path.Combine(dir.FullName, AppPreferences.FileName);
        try
        {
            var initial = new AppPreferences
            {
                ConsentConfirmed = true,
                WatchPhone = true,
                WatchLocalOutlook = true,
                WatchOtherApps = true,
                AllowLocalBridgePipe = true,
            };
            await initial.SaveAsync(path);

            var restricted = new AppPreferences
            {
                ConsentConfirmed = true,
                WatchPhone = true,
                WatchLocalOutlook = false,
                WatchOtherApps = false,
                AllowLocalBridgePipe = false,
            };

            if (OperatingSystem.IsWindows())
            {
                // Hold the file open without FileShare.Delete so atomic rename fails,
                // while FileShare.ReadWrite still permits in-place invalidation.
                using var replaceBlocker = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                // Windows can report a denied replacement as either access
                // denied or a sharing violation. In both cases restart must be safe.
                var error = await Record.ExceptionAsync(() => restricted.SaveAsync(path));
                Assert.True(error is IOException or UnauthorizedAccessException,
                    $"Expected a blocked replacement, got {error?.GetType().Name ?? "success"}.");
            }
            else
            {
                // Make parent directory read-only so atomic temp-file creation fails,
                // while keeping the existing file writable for in-place invalidation.
                File.SetUnixFileMode(dir.FullName, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                try
                {
                    await Assert.ThrowsAnyAsync<UnauthorizedAccessException>(() => restricted.SaveAsync(path));
                }
                finally
                {
                    File.SetUnixFileMode(dir.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
            }

            // Simulated restart must never silently reload the stale broad consent.
            var afterRestart = await AppPreferences.LoadAsync(path);
            AssertFailClosed(afterRestart);
        }
        finally
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(dir.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                if (File.Exists(path))
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task SaveFailureWhenStorageRejectsEveryWriteStillThrowsForUi()
    {
        var dir = Directory.CreateTempSubdirectory();
        string path = Path.Combine(dir.FullName, AppPreferences.FileName);
        try
        {
            var initial = new AppPreferences
            {
                ConsentConfirmed = true,
                WatchPhone = true,
                WatchLocalOutlook = true,
            };
            await initial.SaveAsync(path);

            var restricted = new AppPreferences
            {
                ConsentConfirmed = true,
                WatchPhone = true,
                WatchLocalOutlook = false,
            };

            if (OperatingSystem.IsWindows())
            {
                using var exclusiveBlocker = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                await Assert.ThrowsAnyAsync<IOException>(() => restricted.SaveAsync(path));
            }
            else
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead);
                File.SetUnixFileMode(dir.FullName, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                try
                {
                    await Assert.ThrowsAnyAsync<UnauthorizedAccessException>(() => restricted.SaveAsync(path));
                }
                finally
                {
                    File.SetUnixFileMode(dir.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
            }
        }
        finally
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(dir.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                if (File.Exists(path))
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task UnscopedLocalAppDataFallbackIsRemoved()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => AppPreferences.LoadAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => new AppPreferences().SaveAsync());
    }

    private static void AssertFailClosed(AppPreferences prefs)
    {
        Assert.False(prefs.ConsentConfirmed);
        Assert.False(prefs.WatchPhone);
        Assert.False(prefs.WatchLocalOutlook);
        Assert.False(prefs.WatchOtherApps);
        Assert.False(prefs.AllowLocalBridgePipe);
        Assert.False(prefs.NeedsNotificationAccess);
        Assert.False(prefs.RequireUnlock);
        Assert.Null(prefs.UnlockTokenHash);
    }
}
