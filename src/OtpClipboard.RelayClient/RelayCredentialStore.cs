using System.Security.Cryptography;
using System.Text;

namespace OtpClipboard.RelayClient;

/// <summary>
/// Persists the relay read-token encrypted with Windows DPAPI (<see cref="DataProtectionScope.CurrentUser"/>)
/// and the relay base URL in <c>%LOCALAPPDATA%\OtpClipboard</c>.
/// </summary>
internal sealed class RelayCredentialStore
{
    public const string ConfigFileName = "relay.cfg";
    public const string TokenFileName = "relay-token.dpapi";

    private static readonly byte[] Entropy = "OtpClipboard.RelayClient.Token.v1"u8.ToArray();
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly string _directoryPath;

    public RelayCredentialStore(string? directoryPath = null)
    {
        _directoryPath = string.IsNullOrWhiteSpace(directoryPath)
            ? GetDefaultDirectory()
            : directoryPath;
    }

    public string DirectoryPath => _directoryPath;
    public string ConfigPath => Path.Combine(_directoryPath, ConfigFileName);
    public string TokenPath => Path.Combine(_directoryPath, TokenFileName);

    public static string GetDefaultDirectory() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OtpClipboard");

    public void SaveToken(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
            throw new ArgumentException("Token must not be empty.", nameof(token));

        Directory.CreateDirectory(_directoryPath);

        byte[] plainBytes = StrictUtf8.GetBytes(token.Trim());
        byte[] protectedBytes;
        try
        {
            protectedBytes = ProtectedData.Protect(plainBytes, Entropy, DataProtectionScope.CurrentUser);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
        }

        WriteAtomic(TokenPath, protectedBytes);
    }

    public bool TryLoadToken(out string? token)
    {
        token = null;
        if (!File.Exists(TokenPath))
            return false;

        byte[] protectedBytes = File.ReadAllBytes(TokenPath);
        if (protectedBytes.Length == 0)
            return false;

        byte[] plainBytes = ProtectedData.Unprotect(protectedBytes, Entropy, DataProtectionScope.CurrentUser);
        try
        {
            string decoded = StrictUtf8.GetString(plainBytes).Trim();
            if (decoded.Length == 0)
                return false;

            token = decoded;
            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
        }
    }

    public void SaveUrl(string url)
    {
        if (!TryNormalizeBaseUrl(url, out string? normalized))
            throw new ArgumentException("URL must be an absolute http:// or https:// address.", nameof(url));

        Directory.CreateDirectory(_directoryPath);
        byte[] bytes = StrictUtf8.GetBytes($"url={normalized}\n");
        WriteAtomic(ConfigPath, bytes);
    }

    public bool TryLoadUrl(out string? url)
    {
        url = null;
        if (!File.Exists(ConfigPath))
            return false;

        foreach (string rawLine in File.ReadLines(ConfigPath, StrictUtf8))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '#')
                continue;

            string candidate = line.StartsWith("url=", StringComparison.OrdinalIgnoreCase)
                ? line[4..].Trim()
                : line;

            if (TryNormalizeBaseUrl(candidate, out string? normalized))
            {
                url = normalized;
                return true;
            }
        }

        return false;
    }

    public static bool TryNormalizeBaseUrl(string? rawUrl, out string? normalized)
    {
        normalized = null;
        if (string.IsNullOrWhiteSpace(rawUrl))
            return false;

        string trimmed = rawUrl.Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri))
            return false;

        if (uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            normalized = trimmed;
            return true;
        }

        if (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) && uri.IsLoopback)
        {
            normalized = trimmed;
            return true;
        }

        return false;
    }

    private static void WriteAtomic(string destinationPath, byte[] data)
    {
        string tempPath = destinationPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(tempPath, data);
            File.Move(tempPath, destinationPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }
    }
}
