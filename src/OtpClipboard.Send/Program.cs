using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using OtpClipboard.Core;

namespace OtpClipboard.Send;

internal static class Program
{
    private const int PipeTimeoutMs = 1500;
    private const int MaxResponseBytes = 64;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static async Task<int> Main(string[] args)
    {
        string? text = null;
        string? code = null;
        string source = "CLI";
        string pipeName = LocalBridgeProtocol.DefaultPipeName;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "-h":
                case "--help":
                    PrintUsage(Console.Out);
                    return 0;
                case "--text":
                    if (!TryNextArg(args, ref i, "--text", out text))
                        return 1;
                    break;
                case "--code":
                    if (!TryNextArg(args, ref i, "--code", out code))
                        return 1;
                    break;
                case "--source":
                    if (!TryNextArg(args, ref i, "--source", out string? rawSource))
                        return 1;
                    source = rawSource!;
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

        if (text is not null && code is not null)
        {
            Console.Error.WriteLine("Error: specify either --text or --code, not both.");
            return 1;
        }

        if (text is null && code is null)
        {
            if (!TryReadBoundedStdin(out text))
            {
                Console.Error.WriteLine("Error: stdin exceeded maximum frame size or contained invalid UTF-8.");
                return 1;
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                Console.Error.WriteLine("Error: provide --text, --code, or non-empty UTF-8 text on stdin.");
                PrintUsage(Console.Error);
                return 1;
            }
        }

        if (code is not null && !LocalBridgeProtocol.IsValidCode(code))
        {
            Console.Error.WriteLine("Error: --code must be 4-8 ASCII digits.");
            return 1;
        }

        if (text is not null && string.IsNullOrWhiteSpace(text))
        {
            Console.Error.WriteLine("Error: --text must not be empty.");
            return 1;
        }

        byte[] payload;
        try
        {
            payload = LocalBridgeProtocol.EncodeUtf8(new LocalBridgeRequest(source, text, code));
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }

        try
        {
            using var cts = new CancellationTokenSource(PipeTimeoutMs);
            using var client = new NamedPipeClientStream(
                serverName: ".",
                pipeName: pipeName,
                direction: PipeDirection.InOut,
                options: PipeOptions.Asynchronous);

            await client.ConnectAsync(PipeTimeoutMs, cts.Token).ConfigureAwait(false);
            await client.WriteAsync(payload, cts.Token).ConfigureAwait(false);
            await client.FlushAsync(cts.Token).ConfigureAwait(false);

            string? response = await ReadResponseLineAsync(client, cts.Token).ConfigureAwait(false);
            if (string.IsNullOrEmpty(response))
            {
                Console.Error.WriteLine("Error: no response from local bridge pipe.");
                return 1;
            }

            Console.WriteLine(response);
            return response switch
            {
                LocalBridgeProtocol.ResponseOk => 0,
                LocalBridgeProtocol.ResponseDuplicate => 0,
                LocalBridgeProtocol.ResponseNoOtp => 0,
                LocalBridgeProtocol.ResponsePaused => 2,
                LocalBridgeProtocol.ResponseRejected => 2,
                _ => 1,
            };
        }
        catch (TimeoutException)
        {
            Console.Error.WriteLine($"Error: timed out connecting to pipe '{pipeName}'.");
            return 1;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine($"Error: timed out communicating with pipe '{pipeName}'.");
            return 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Console.Error.WriteLine($"Error: pipe communication failed ({ex.GetType().Name}).");
            return 1;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(payload);
        }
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

    private static bool TryReadBoundedStdin(out string? text)
    {
        text = null;
        using Stream stdin = Console.OpenStandardInput();
        byte[] buffer = new byte[LocalBridgeProtocol.MaxFrameBytes + 1];
        try
        {
            int total = 0;
            while (total < buffer.Length)
            {
                int read = stdin.Read(buffer, total, buffer.Length - total);
                if (read == 0) break;
                total += read;
                if (total > LocalBridgeProtocol.MaxFrameBytes)
                    return false;
            }

            if (total == 0)
            {
                text = string.Empty;
                return true;
            }

            text = StrictUtf8.GetString(buffer, 0, total);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
        }
    }

    private static async Task<string?> ReadResponseLineAsync(NamedPipeClientStream client, CancellationToken token)
    {
        byte[] buffer = new byte[MaxResponseBytes];
        int total = 0;
        while (total < buffer.Length)
        {
            int read = await client.ReadAsync(buffer.AsMemory(total, buffer.Length - total), token).ConfigureAwait(false);
            if (read == 0) break;
            total += read;

            int newline = Array.IndexOf(buffer, (byte)'\n', 0, total);
            if (newline >= 0)
            {
                total = newline;
                break;
            }
        }

        if (total == 0) return null;
        return Encoding.UTF8.GetString(buffer, 0, total).Trim();
    }

    private static void PrintUsage(TextWriter writer)
    {
        writer.WriteLine("Usage: otp-clipboard-send [--text <message> | --code <4-8 digits>] [--source <label>] [--pipe <name>]");
        writer.WriteLine();
        writer.WriteLine("Options:");
        writer.WriteLine("  --text <msg>     Raw SMS/message text (OTP extracted by OtpClipboard)");
        writer.WriteLine("  --code <digits>  Direct 4-8 ASCII digit OTP (for untrusted relays)");
        writer.WriteLine("  --source <label> Source label shown on the paste card (default: CLI)");
        writer.WriteLine($"  --pipe <name>    Target local named pipe (default: {LocalBridgeProtocol.DefaultPipeName})");
        writer.WriteLine("  -h, --help       Show this help");
        writer.WriteLine();
        writer.WriteLine("When neither --text nor --code is given, UTF-8 text is read from stdin.");
    }
}
