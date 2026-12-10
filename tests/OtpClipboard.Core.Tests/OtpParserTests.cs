using OtpClipboard.Core;
using Xunit;

namespace OtpClipboard.Core.Tests;

public sealed class OtpParserTests
{
    [Theory]
    // Apple
    [InlineData("Your Apple Account Code is: 482910. Don't share it with anyone.", "482910")]
    [InlineData("Your Apple ID verification code is 193 847.", "193847")]
    // Google G- format
    [InlineData("G-592841 is your Google verification code.", "592841")]
    [InlineData("Your Google verification code is G-730194.", "730194")]
    [InlineData("Google: G-123456", "123456")]
    // HSBC / Hong Kong banks (EN & ZH-Hant)
    [InlineData("HSBC: Your verification code is 849201. Do not share this code with anyone.", "849201")]
    [InlineData("HSBC: Use OTP 482910 to approve HKD 1250 at Apple Store.", "482910")]
    [InlineData("HSBC: Your verification code for HKD 1,250.00 at AMAZON is 849201.", "849201")]
    [InlineData("【滙豐】您的驗證碼為 639184，請於5分鐘內輸入，切勿透露予他人。", "639184")]
    [InlineData("恒生銀行：一次性密碼 510293 用於確認 HKD 880 交易。", "510293")]
    [InlineData("中銀香港：登入安全碼為 774219，有效期3分鐘。", "774219")]
    [InlineData("渣打銀行：您的短訊碼是 305912，請勿轉發。", "305912")]
    // German / Swiss TAN
    [InlineData("Sparkasse: Ihre pushTAN lautet 847291. Geben Sie diese nicht weiter.", "847291")]
    [InlineData("DKB: Ihre mTAN für die Überweisung über EUR 1250 lautet 492018.", "492018")]
    [InlineData("UBS: Ihr Bestätigungscode lautet 394 812. Gültig für 5 Minuten.", "394812")]
    [InlineData("PostFinance: Ihr Sicherheitscode ist 602914.", "602914")]
    [InlineData("Commerzbank photoTAN: 551920 für Ihren Auftrag.", "551920")]
    [InlineData("Ihr Einmalpasswort lautet: 918273", "918273")]
    [InlineData("Ihr Freigabecode lautet 738291.", "738291")]
    // Revolut
    [InlineData("Revolut verification code: 418-920. Never share it with anyone.", "418920")]
    [InlineData("Your Revolut login code is 294810.", "294810")]
    // Microsoft
    [InlineData("Use 729104 as Microsoft account security code.", "729104")]
    [InlineData("Microsoft account security code: 4829103", "4829103")]
    // AWS
    [InlineData("Your AWS verification code is 619284.", "619284")]
    [InlineData("AWS MFA code: 839201", "839201")]
    // Stripe
    [InlineData("Your Stripe verification code is: 529-184. Don't share this code with anyone.", "529184")]
    [InlineData("Confirm your payment with Stripe confirmation code 739104.", "739104")]
    // Mainland China (ZH-Hans)
    [InlineData("【阿里云】您的验证码为849201，5分钟内有效，请勿泄露。", "849201")]
    [InlineData("【微信】登录校验码：319204，请勿告知他人。", "319204")]
    [InlineData("【招商银行】您正在进行支付，动态码662819，金额RMB 1500。", "662819")]
    [InlineData("【美团】一次性密码 4920，10分钟内有效。", "4920")]
    // French / Spanish / Portuguese
    [InlineData("Votre code de vérification est 582910.", "582910")]
    [InlineData("Tu código de verificación es 491827.", "491827")]
    [InlineData("Seu código de segurança é 820194.", "820194")]
    [InlineData("Banco - Consulta de Movimentos e Extratos - Codigo Autorizacao: 4829103", "4829103")]
    [InlineData("Banco - Transferencia EUR 1250.00 - Codigo Autorizacao: 7104829", "7104829")]
    [InlineData("Seu código de autorização para EUR 1500 é 820194.", "820194")]
    [InlineData("Código de confirmação: 639184", "639184")]
    [InlineData("Chave de autorização: 519283", "519283")]
    [InlineData("Seu codigo de validacao e 904812.", "904812")]
    [InlineData("Co\u0301digo de autorizac\u0327a\u0303o: 384920", "384920")]
    // WhatsApp authentication messages (as mirrored from the primary phone's notification)
    [InlineData("*482913* is your verification code. For your security, do not share this code.", "482913")]
    [InlineData("482913 is your verification code. For your security, do not share this code.\nThis code expires in 10 minutes.", "482913")]
    [InlineData("482913 é o seu código de verificação. Para sua segurança, não o compartilhe.", "482913")]
    // Hyphenated & spaced 8-digit codes
    [InlineData("Your 2FA passcode is 1234-5678.", "12345678")]
    [InlineData("Your sign-in code is 1234 5678.", "12345678")]
    // Before-keyword format
    [InlineData("839201 is your confirmation code for GitHub.", "839201")]
    [InlineData("492 810 is your access code.", "492810")]
    [InlineData("918273 是您的安全码，请勿透露。", "918273")]
    // Contextual fallback (short SMS without explicit keyword)
    [InlineData("Use 482910 to finish signing in. Expires in 5 minutes.", "482910")]
    [InlineData("Enter 739182 on your device. Do not share this with anyone.", "739182")]
    [InlineData("619284 is your Discord login.", "619284")]
    // Multi-line iOS Phone Link toast format (sender header + SMS body)
    [InlineData("Messages\nExample Sender\n638251 is your verification code.", "638251")]
    [InlineData("Messages\nYour verification code is 482910.\n\n@example.com #482910 %example.com", "482910")]
    [InlineData("HSBC\nYour one-time passcode is 739204. Do not share it.", "739204")]
    [InlineData("+1 555 0100\n【銀行】您的驗證碼為 519283，請勿透露。", "519283")]
    // Email layouts: standalone line after period, "access your account:", asterisk divider, Markdown bold
    [InlineData("Your verification code\nEnter this code to verify your email and continue.\n\n618293\n\nThis code expires on 04 Dec 2026 at 06:30:05 UTC.", "618293")]
    [InlineData("If this login was legitimate, use this verification code to access your account: 839471", "839471")]
    [InlineData("************\n603987 Your verification code of ExampleShop. Valid for 90 seconds.", "603987")]
    [InlineData("Your verification code is **482910**.", "482910")]
    public void Extract_ValidOtpMessages_ReturnsNormalizedDigits(string message, string expected)
    {
        Assert.Equal(expected, OtpParser.Extract(message));
    }

    [Theory]
    // Spend / transaction alerts (currency guards)
    [InlineData("HSBC: You spent HKD 1250 at Apple Store on card ending in 4821.")]
    [InlineData("HSBC: Your card **4821 was charged $1234 at Amazon.")]
    [InlineData("Revolut: You paid EUR 1250 to Lufthansa.")]
    [InlineData("UBS: Belastung CHF 2400 am 2026-12-02.")]
    [InlineData("Amex: Charge of USD 1500 approved on card ending in 9012.")]
    [InlineData("Barclays: £1234 spent at Selfridges.")]
    [InlineData("N26: €1234 transferred to Max Mustermann.")]
    [InlineData("Your balance is 2500 HKD.")]
    [InlineData("招商银行：您尾号4821的储蓄卡支出1250元。")]
    // Phone numbers
    [InlineData("Missed call from +1 555 0199.")]
    [InlineData("Please call 5550 1000 for support.")]
    [InlineData("Contact hotline: 5550 1980 if you did not authorize this.")]
    [InlineData("如有疑問請致電 5550 1000。")]
    // Dates and times
    [InlineData("Your appointment is confirmed for 2026-12-02 at 21:45.")]
    [InlineData("Flight departs on 12/02/2026 at 14:30.")]
    [InlineData("Meeting scheduled for 02.12.2026.")]
    // >8-digit numbers
    [InlineData("Your verification code is 123456789.")]
    [InlineData("Tracking number: 123456789012.")]
    // Bare years without explicit keyword
    [InlineData("Welcome! Don't share your 2026 tax summary with strangers.")]
    [InlineData("Offer valid for 2026 members only.")]
    // Order IDs & card last-4
    [InlineData("Amazon: Your order #482910 has shipped!")]
    [InlineData("Order 592810 is out for delivery.")]
    [InlineData("Your card ending in 4821 is ready to use.")]
    // Substring keyword traps ("instant" contains "tan", "shipping" contains "pin", "decode" contains "code")
    [InlineData("Instant transfer of 1250 completed.")]
    [InlineData("Shipping update: parcel 482910 arrived at hub.")]
    [InlineData("Barcode 482910 scanned at warehouse.")]
    // Non-OTP compound "* code" phrases common in emails
    [InlineData("Billing address: San Francisco, CA, ZIP code 94105.")]
    [InlineData("Please confirm your postal code: 10001 for delivery.")]
    [InlineData("Save 20% today with promo code 2026 at checkout!")]
    [InlineData("Your request failed with error code 5000. Contact support.")]
    [InlineData("HTTP status code: 4040 returned by upstream.")]
    [InlineData("Wire details: sort code 123456, branch code 0123.")]
    // Hex status codes, URLs with issue IDs, cross-line numbers, date/copyright years
    [InlineData("Invalid Windows Hello PIN / gesture (0xc000006d / 0xc0000380)")]
    [InlineData("Example Code comment https://github.com/example/repo/issues/41049#issuecomment-7442847066")]
    [InlineData("Code summary:\n100\n200\nEnd of report.")]
    [InlineData("This code expires on 04 Dec 2026. Copyright © 2026 Example Inc.")]
    [InlineData("Visual Studio Code release notes 2026")]
    // Ordinary chat messages
    [InlineData("Hey, are we still meeting at 1930 tonight?")]
    [InlineData("Room 4821 on the 4th floor, see you there!")]
    [InlineData("Just sent you 5000 for dinner, thanks!")]
    // WhatsApp linked-device placeholder and chat messages mentioning short codes / PINs
    [InlineData("You received a one-time passcode. For added security, you can only see it on your primary device for WhatsApp.")]
    [InlineData("Hi team, delivery recipient code 236 please")]
    [InlineData("Your incoming delivery requires the PIN code. May we know the pin code?")]
    // Empty / whitespace
    [InlineData("")]
    [InlineData("   ")]
    public void Extract_NonOtpMessages_ReturnsNull(string message)
    {
        Assert.Null(OtpParser.Extract(message));
    }

    [Fact]
    public void Extract_RejectsInputLongerThanMaxInputLength()
    {
        string longBody = new string('a', OtpParser.MaxInputLength) + " verification code: 123456";
        Assert.Null(OtpParser.Extract(longBody));
    }

    [Fact]
    public void ExtractFromEmail_ReadsSubjectFirstAndTruncatesLongFooters()
    {
        Assert.Equal(
            "482910",
            OtpParser.ExtractFromEmail("Your verification code is 482910", "Ignoring body with promo code 9999."));

        string longFooter = new string(' ', OtpParser.MaxInputLength + 2048);
        string body = "Hi there,\n\nEnter the following security code to sign in:\n\n739204\n\nThis code expires in 10 minutes.\n" + longFooter;
        Assert.Equal("739204", OtpParser.ExtractFromEmail("Sign-in request", body));
    }

    [Fact]
    public void Extract_ContextualFallbackDoesNotRunAbove220Chars()
    {
        string padding = new string('x', 210);
        string message = $"{padding} Enter 482910 and do not share.";
        Assert.True(message.Length > OtpParser.MaxContextualFallbackLength);
        Assert.Null(OtpParser.Extract(message));
    }

    [Theory]
    [InlineData("1234", "••••")]
    [InlineData("123456", "12••56")]
    [InlineData("12345678", "12••••78")]
    [InlineData("", "")]
    public void Mask_HidesMiddleDigits(string code, string expected)
    {
        Assert.Equal(expected, OtpParser.Mask(code));
    }

    [Fact]
    public void Preview_MasksDigitsAndTruncates()
    {
        string preview = OtpParser.Preview("Your verification code is 482910.\nExpires in 5 minutes.", 40);
        Assert.DoesNotContain("482910", preview);
        Assert.Contains("48••10", preview);
        Assert.True(preview.Length <= 40);
    }
}
