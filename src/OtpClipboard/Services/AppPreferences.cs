using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Windows.Storage;

namespace OtpClipboard.Services;

/// <summary>
/// Persists only boolean preferences to LocalFolder. Never stores notification text or OTPs.
/// </summary>
public sealed class AppPreferences
{
    public bool PhoneLinkOnly { get; set; } = true;
    public bool ShowPopup { get; set; } = true;
    public bool AutoClearClipboard { get; set; } = true;

    public const string FileName = "preferences.json";
    private static readonly SemaphoreSlim FileGate = new(1, 1);
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private static string ResolvePreferencesPath()
    {
        try
        {
            return Path.Combine(ApplicationData.Current.LocalFolder.Path, FileName);
        }
        catch
        {
            string fallbackDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "OtpClipboard");
            Directory.CreateDirectory(fallbackDir);
            return Path.Combine(fallbackDir, FileName);
        }
    }

    public static async Task<AppPreferences> LoadAsync()
    {
        await FileGate.WaitAsync();
        try
        {
            return await Task.Run(async () =>
            {
                string path = ResolvePreferencesPath();
                string json;
                try
                {
                    json = await File.ReadAllTextAsync(path, Utf8);
                }
                catch (FileNotFoundException)
                {
                    return new AppPreferences();
                }

                return JsonSerializer.Deserialize<AppPreferences>(json, JsonOptions) ?? new AppPreferences();
            });
        }
        finally
        {
            FileGate.Release();
        }
    }

    public Task SaveAsync() => SaveAsync(ResolvePreferencesPath());

    internal async Task SaveAsync(string path)
    {
        var snapshot = new AppPreferences
        {
            PhoneLinkOnly = PhoneLinkOnly,
            ShowPopup = ShowPopup,
            AutoClearClipboard = AutoClearClipboard,
        };

        await FileGate.WaitAsync();
        try
        {
            await Task.Run(async () =>
            {
                string? tempPath = null;
                try
                {
                    tempPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    await File.WriteAllTextAsync(tempPath, JsonSerializer.Serialize(snapshot, JsonOptions), Utf8);
                    File.Move(tempPath, path, overwrite: true);
                }
                finally
                {
                    try
                    {
                        if (tempPath is not null) File.Delete(tempPath);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        Debug.WriteLine($"Failed to clean temporary preferences file: {ex}");
                    }
                }
            });
        }
        finally
        {
            FileGate.Release();
        }
    }
}
