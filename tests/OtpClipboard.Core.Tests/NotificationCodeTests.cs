using System.Globalization;
using OtpClipboard.Core;
using Xunit;

namespace OtpClipboard.Core.Tests;

public class NotificationCodeTests
{
    private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-GB");

    [Fact]
    public void ManualScanComparesGroupedRowsAndToastTimes()
    {
        var older = NotificationCode.FromPhoneLinkRow(
            "Messages Sender  Code 222222.  \u200e05\u200e/\u200e11\u200e/\u200e2025 at \u200e21\u200e:\u200e01 ", English);
        var latest = NotificationCode.FromPhoneLinkRow(
            "Messages Sender  333333 is your verification code.  \u200e05\u200e/\u200e11\u200e/\u200e2025 at \u200e21\u200e:\u200e03 ", English);
        var toast = new NotificationCode("444444", new DateTime(2025, 11, 5, 21, 2, 30, DateTimeKind.Local));
        Assert.Equal("333333", NotificationCode.Newest(NotificationCode.Newest(older, latest), toast)?.Code);
        Assert.Equal("444444", NotificationCode.Newest(toast, older)?.Code);
    }

    [Fact]
    public void SenderDigitsAndTimestampAreNotCodes()
    {
        Assert.Null(NotificationCode.FromPhoneLinkRow("Messages Code 666666  Hello.  05/11/2025 at 21:03", English));
        Assert.Null(NotificationCode.FromPhoneLinkRow("Messages Sender  Your code is pending.  05/11/2025 at 21:03", English));
    }

    [Fact]
    public void UndatedRowsRetainDisplayOrder()
    {
        var first = NotificationCode.FromPhoneLinkRow("Messages Sender  Verification code 555555", English);
        var next = NotificationCode.FromPhoneLinkRow("Messages Sender  Verification code 666666", English);
        Assert.Equal("555555", NotificationCode.Newest(first, next)?.Code);
    }
}
