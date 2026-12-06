using System.Text;
using OtpClipboard.Core;
using Xunit;

namespace OtpClipboard.Core.Tests;

public class LocalBridgeProtocolTests
{
    [Fact]
    public void RoundTripsMultiLineTextWithEscapes()
    {
        var original = new LocalBridgeRequest(
            Source: "iPhone",
            Text: "Line 1: \\path\\to\\file\r\nYour verification code is 482910.\nDo not share.",
            Code: null);

        byte[] encoded = LocalBridgeProtocol.EncodeUtf8(original);
        Assert.True(encoded.Length <= LocalBridgeProtocol.MaxFrameBytes);
        Assert.True(LocalBridgeProtocol.TryParse(encoded, out LocalBridgeRequest? parsed));
        Assert.NotNull(parsed);
        Assert.Equal("iPhone", parsed!.Source);
        Assert.Equal(original.Text, parsed.Text);
        Assert.Null(parsed.Code);
    }

    [Fact]
    public void RoundTripsDirectCodeModeAndDefaultsSource()
    {
        var original = new LocalBridgeRequest(Source: "   \t\n ", Text: null, Code: "482910");
        string frame = LocalBridgeProtocol.Format(original);

        Assert.True(LocalBridgeProtocol.TryParse(frame, out LocalBridgeRequest? parsed));
        Assert.NotNull(parsed);
        Assert.Equal(LocalBridgeProtocol.DefaultSource, parsed!.Source);
        Assert.Null(parsed.Text);
        Assert.Equal("482910", parsed.Code);
    }

    [Fact]
    public void NormalizesSourceStrippingControlCharsAndCappingLength()
    {
        string raw = "  iPhone\u0007\u001B-VeryLongBridgeSourceNameBeyondThirtyTwoChars  ";
        string normalized = LocalBridgeProtocol.NormalizeSource(raw);

        Assert.Equal(LocalBridgeProtocol.MaxSourceLength, normalized.Length);
        Assert.DoesNotContain('\u0007', normalized);
        Assert.DoesNotContain('\u001B', normalized);
        Assert.StartsWith("iPhone-VeryLongBridge", normalized);
    }

    [Theory]
    [InlineData("1234", true)]
    [InlineData("482910", true)]
    [InlineData("12345678", true)]
    [InlineData("123", false)]
    [InlineData("123456789", false)]
    [InlineData("48291a", false)]
    [InlineData("482-910", false)]
    [InlineData("٤٨٢٩١٠", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void ValidatesCodeStrictlyAgainstFourToEightAsciiDigits(string? code, bool expected)
    {
        Assert.Equal(expected, LocalBridgeProtocol.IsValidCode(code));
    }

    [Fact]
    public void RejectsInvalidFrames()
    {
        // Empty / neither text nor code
        Assert.False(LocalBridgeProtocol.TryParse("", out _));
        Assert.False(LocalBridgeProtocol.TryParse("source=iPhone\n\n", out _));
        Assert.False(LocalBridgeProtocol.TryParse("source=iPhone\ntext=   \n\n", out _));

        // Invalid code (even when text is also absent or present)
        Assert.False(LocalBridgeProtocol.TryParse("source=iPhone\ncode=123\n\n", out _));
        Assert.False(LocalBridgeProtocol.TryParse("source=iPhone\ncode=abc123\n\n", out _));
        Assert.False(LocalBridgeProtocol.TryParse("source=iPhone\ntext=code 482910\ncode=bad\n\n", out _));

        // Unknown key / malformed line / dangling escape
        Assert.False(LocalBridgeProtocol.TryParse("unknown=1\ntext=code 482910\n\n", out _));
        Assert.False(LocalBridgeProtocol.TryParse("not-a-kv-line\n\n", out _));
        Assert.False(LocalBridgeProtocol.TryParse("text=bad\\xescape\n\n", out _));
        Assert.False(LocalBridgeProtocol.TryParse("text=trailing\\\n\n", out _));

        // Invalid UTF-8 bytes
        Assert.False(LocalBridgeProtocol.TryParse(new byte[] { 0xFF, 0xFE, 0xFD }, out _));
    }

    [Fact]
    public void RejectsOversizedFrameOver16384Bytes()
    {
        string oversized = "source=CLI\ntext=" + new string('A', LocalBridgeProtocol.MaxFrameBytes) + "\n\n";
        Assert.True(Encoding.UTF8.GetByteCount(oversized) > LocalBridgeProtocol.MaxFrameBytes);
        Assert.False(LocalBridgeProtocol.TryParse(oversized, out _));
        Assert.False(LocalBridgeProtocol.TryParse(Encoding.UTF8.GetBytes(oversized), out _));
        Assert.Throws<ArgumentException>(() =>
            LocalBridgeProtocol.Format(new LocalBridgeRequest("CLI", new string('A', LocalBridgeProtocol.MaxFrameBytes), null)));
    }

    [Fact]
    public void UnlockRequestRoundTripsAndRejectsMalformedVariants()
    {
        var req = new LocalBridgeRequest(
            Source: "op-autofill",
            Text: null,
            Code: null,
            Action: LocalBridgeProtocol.ActionUnlock,
            UnlockToken: "AbCdEfGhIjKlMnOpQrStUvWxYz012345",
            UnlockTtlSeconds: 90);

        byte[] encoded = LocalBridgeProtocol.EncodeUtf8(req);
        Assert.True(LocalBridgeProtocol.TryParse(encoded, out LocalBridgeRequest? parsed));
        Assert.NotNull(parsed);
        Assert.Equal(LocalBridgeProtocol.ActionUnlock, parsed!.Action);
        Assert.Equal("op-autofill", parsed.Source);
        Assert.Equal("AbCdEfGhIjKlMnOpQrStUvWxYz012345", parsed.UnlockToken);
        Assert.Equal(90, parsed.UnlockTtlSeconds);

        // Reject short token, out-of-range TTL, or mixed code+action
        Assert.False(LocalBridgeProtocol.TryParse("action=unlock\ntoken=short\n\n", out _));
        Assert.False(LocalBridgeProtocol.TryParse("action=unlock\ntoken=AbCdEfGhIjKlMnOpQrStUvWxYz012345\nttl=999\n\n", out _));
        Assert.False(LocalBridgeProtocol.TryParse("action=unlock\ntoken=AbCdEfGhIjKlMnOpQrStUvWxYz012345\ncode=123456\n\n", out _));
        Assert.False(LocalBridgeProtocol.TryParse("token=AbCdEfGhIjKlMnOpQrStUvWxYz012345\ncode=123456\n\n", out _));
    }
}
