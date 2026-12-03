using System.Security.Cryptography;
using System.Text;
using OtpClipboard.Core;

namespace OtpClipboard.RelayClient;

internal static class Program
{
    private const int MaxTokenBytes = 1024;
    private const string SingleInstanceMutexName = @"Local\OtpClipboard.RelayClient.SingleInstance.v1";
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static async Task<int> Main(string[] args)
    {
        string? urlArg = null;
        bool saveToken = false;
        bool tokenFromStdin = false;
        string? tokenEnvVar = null;
        string pipeName = LocalBridgeProtocol.DefaultPipeName;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "-h":
                case "--help":
                    PrintUsage(Console.Out);
                    return 0;
                case "--url":
                    if (!TryNextArg(args, ref i, "--url", out urlArg))
                        return 1;
                    break;
                case "--save-token":
                    saveToken = true;
                    break;
                case "--token-stdin":
                    tokenFromStdin = true;
                    break;
                case "--token-env":
                    if (!TryNextArg(args, ref i, "--token-env", out tokenEnvVar) || string.IsNullOrWhiteSpace(tokenEnvVar))
                    {
                        Console.Error.WriteLine("Error: --token-env requires an environment variable name.");
                        return 1;
                    }
                    tokenEnvVar = tokenEnvVar.Trim();
                    break;
                case "--pipe":
                    if (!TryNextArg(args, ref i, "--pipe", out string? rawPipe) || string.IsNullOrWhiteSpace(rawPipe))
                    {
                        Console.Error.WriteLine("Error: --pipe requires a non-empty pipe name.");
                        return 1;
                    }
                    pipeName = rawPipe.Trim();
                    break;
                default:
                    Console.Error.WriteLine($"Error: unknown argument '{args[i]}'.");
                    PrintUsage(Console.Error);
                    return 1;
            }
        }

        var store = new RelayCredentialStore();

        if (saveToken)
        {
            if (urlArg is not null && !RelayCredentialStore.TryNormalizeBaseUrl(urlArg, out _))
            {
                Console.Error.WriteLine("Error: --url must be an absolute https:// address (or http:// loopback).");
                return 1;
            }

            string? newToken = tokenFromStdin
                ? ReadTokenFromStdin()
                : PromptTokenWithoutEcho();

            if (string.IsNullOrWhiteSpace(newToken))
            {
                Console.Error.WriteLine("Error: token must not be empty.");
                return 1;
            }

            // Persist token before URL so an aborted/empty token input never pairs a new URL with an old token.
            store.SaveToken(newToken);
            if (urlArg is not null)
                store.SaveUrl(urlArg);

            Console.WriteLine($"Saved DPAPI-protected relay token to '{store.TokenPath}'.");
            if (urlArg is not null)
                Console.WriteLine($"Saved relay URL to '{store.ConfigPath}'.");
            return 0;
        }

        if (tokenFromStdin)
        {
            Console.Error.WriteLine("Error: --token-stdin can only be used with --save-token.");
            return 1;
        }

        string? baseUrl = urlArg;
        if (string.IsNullOrWhiteSpace(baseUrl) && !store.TryLoadUrl(out baseUrl))
        {
            Console.Error.WriteLine($"Error: no relay URL provided. Pass --url <https://...> or save one in '{store.ConfigPath}'.");
            return 1;
        }

        if (!RelayCredentialStore.TryNormalizeBaseUrl(baseUrl, out string? normalizedUrl) || normalizedUrl is null)
        {
            Console.Error.WriteLine("Error: relay URL must be an absolute http:// or https:// address.");
            return 1;
        }

        string? token;
        if (tokenEnvVar is not null)
        {
            token = Environment.GetEnvironmentVariable(tokenEnvVar)?.Trim();
            if (string.IsNullOrEmpty(token))
            {
                Console.Error.WriteLine($"Error: environment variable '{tokenEnvVar}' is not set or empty.");
                return 1;
            }
        }
        else if (!TryLoadStoredToken(store, out token) || string.IsNullOrEmpty(token))
        {
            Console.Error.WriteLine("Error: no relay token found. Run with --save-token or pass --token-env <ENV_VAR>.");
            return 1;
        }

        using var instanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            Console.Error.WriteLine("otp-relay-listen is already running for this user; exiting duplicate instance.");
            return 0;
        }

        var pipeClient = new LocalBridgePipeClient(pipeName);
        using var cts = new CancellationTokenSource();
        using var lockGate = new SessionLockGate();
        using var lockMonitor = SessionLockMonitor.TryStart(lockGate.SetLocked, msg => Console.Error.WriteLine(msg));
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        var streamClient = new RelayStreamClient(
            baseUrl: normalizedUrl,
            token: token,
            log: msg => Console.Error.WriteLine(msg),
            lockGate: lockGate);

        RelayStopReason reason = await streamClient.RunAsync(async (otpEvent, ct) =>
        {
            try
            {
                string? response = await pipeClient.SendAsync(otpEvent, ct).ConfigureAwait(false);
                if (string.IsNullOrEmpty(response))
                {
                    Console.Error.WriteLine($"Warning: no response from local bridge pipe '{pipeName}'.");
                }
                else if (!string.Equals(response, LocalBridgeProtocol.ResponseOk, StringComparison.Ordinal) &&
                         !string.Equals(response, LocalBridgeProtocol.ResponseDuplicate, StringComparison.Ordinal))
                {
                    Console.Error.WriteLine($"Bridge response ({otpEvent.Source}): {response}");
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                Console.Error.WriteLine($"Warning: failed to forward OTP to pipe '{pipeName}' ({ex.GetType().Name}).");
            }
        }, cts.Token).ConfigureAwait(false);

        return reason == RelayStopReason.Unauthorized ? 2 : 0;
    }

    private static bool TryLoadStoredToken(RelayCredentialStore store, out string? token)
    {
        try
        {
            return store.TryLoadToken(out token);
        }
        catch (CryptographicException)
        {
            Console.Error.WriteLine("Error: could not decrypt stored relay token. Re-save it with --save-token.");
            token = null;
            return false;
        }
    }

    private static string? ReadTokenFromStdin()
    {
        using Stream stdin = Console.OpenStandardInput();
        byte[] buffer = new byte[MaxTokenBytes + 1];
        try
        {
            int total = 0;
            while (total < buffer.Length)
            {
                int read = stdin.Read(buffer, total, buffer.Length - total);
                if (read == 0)
                    break;
                total += read;
                if (total > MaxTokenBytes)
                {
                    Console.Error.WriteLine($"Error: token exceeds maximum length of {MaxTokenBytes} bytes.");
                    return null;
                }
            }

            return StrictUtf8.GetString(buffer, 0, total).Trim();
        }
        catch (DecoderFallbackException)
        {
            Console.Error.WriteLine("Error: stdin contained invalid UTF-8.");
            return null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
        }
    }

    private static string? PromptTokenWithoutEcho()
    {
        if (Console.IsInputRedirected)
            return ReadTokenFromStdin();

        Console.Write("Relay read token: ");
        var chars = new List<char>(64);
        while (true)
        {
            ConsoleKeyInfo key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.WriteLine();
                break;
            }

            if (key.Key == ConsoleKey.Backspace)
            {
                if (chars.Count > 0)
                    chars.RemoveAt(chars.Count - 1);
                continue;
            }

            if (!char.IsControl(key.KeyChar))
                chars.Add(key.KeyChar);
        }

        return new string(chars.ToArray()).Trim();
    }

    private static bool TryNextArg(string[] args, ref int index, string flag, out string? value)
    {
        if (index + 1 >= args.Length)
        {
            Console.Error.WriteLine($"Error: {flag} requires a value.");
            value = null;
            return false;
        }

        value = args[++index];
        return true;
    }

    private static void PrintUsage(TextWriter writer)
    {
        writer.WriteLine("Usage: otp-relay-listen [--url <https://...>] [--token-env <ENV_VAR>] [--pipe <name>]");
        writer.WriteLine("       otp-relay-listen --save-token [--token-stdin] [--url <https://...>]");
        writer.WriteLine();
        writer.WriteLine("Options:");
        writer.WriteLine("  --url <url>        Relay base URL (default: saved in %LOCALAPPDATA%\\OtpClipboard\\relay.cfg)");
        writer.WriteLine("  --save-token       Store read token encrypted with Windows DPAPI (CurrentUser)");
        writer.WriteLine("  --token-stdin      Read token from stdin when used with --save-token");
        writer.WriteLine("  --token-env <var>  Read token from an environment variable instead of DPAPI");
        writer.WriteLine($"  --pipe <name>      Target local named pipe (default: {LocalBridgeProtocol.DefaultPipeName})");
        writer.WriteLine("  -h, --help         Show this help");
    }
}
