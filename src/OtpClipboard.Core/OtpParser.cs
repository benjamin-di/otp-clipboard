using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace OtpClipboard.Core;

/// <summary>
/// Pure, multilingual OTP extractor with ReDoS bounds and strict false-positive guards.
/// Extracts 4–8 digit verification codes from SMS/toast/email text without touching disk or UI.
/// </summary>
public static class OtpParser
{
    /// <summary>Maximum UTF-16 length accepted for extraction; longer inputs are rejected.</summary>
    public const int MaxInputLength = 16_384;

    /// <summary>Maximum message length eligible for keyword-free contextual fallback.</summary>
    public const int MaxContextualFallbackLength = 220;

    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(250);
    private const RegexOptions BaseOptions = RegexOptions.Compiled | RegexOptions.CultureInvariant;
    private const RegexOptions IgnoreCaseOptions = BaseOptions | RegexOptions.IgnoreCase;

    // Strong OTP keywords (matched against diacritic-folded text: EN, German TANs, FR/ES/PT, CJK).
    private const string StrongLatinKeywords =
        @"(?<![A-Za-z])(?:" +
        @"verification(?:\s+code)?|otp|one[-\s]?time(?:\s+(?:password|passcode|code))|" +
        @"passcode|security\s+code|login\s+code|sign[-\s]?in\s+code|auth(?:entication|ori[sz]ation)?\s+code|" +
        @"confirmation\s+code|access\s+code|activation\s+code|2fa|mfa|" +
        @"phototan|pushtan|smstan|chiptan|mtan|tan|bestatigungscode|sicherheitscode|einmalpasswort|verifizierungscode|prufcode|freigabecode|" +
        @"code\s+de\s+(?:verification|securite|confirmation)|" +
        @"codigo(?:\s+(?:de\s+)?(?:verificacion|verificacao|autorizacion|autorizacao|confirmacion|confirmacao|validacion|validacao|seguridad|seguranca|acceso|acesso))?|" +
        @"chave\s+(?:de\s+)?(?:autorizacao|confirmacao|seguranca)" +
        @")(?![A-Za-z])";

    // Weak standalone keywords tried only if no strong keyword yields a valid candidate.
    private const string WeakLatinKeywords =
        @"(?<![A-Za-z])(?:verify|pin|code)(?![A-Za-z])";

    // CJK keywords (Simplified & Traditional Chinese) do not require Latin word boundaries.
    private const string CjkKeywords =
        @"(?:验证码|驗證碼|校验码|校驗碼|动态码|動態碼|一次性(?:密码|密碼|代码|代碼)|" +
        @"安全码|安全碼|认证码|認證碼|短信码|短訊碼|确认码|確認碼|登录码|登入碼|核对码|核對碼)";

    private static readonly Regex StrongKeywordRegex = new(
        $@"(?:{StrongLatinKeywords}|{CjkKeywords})",
        IgnoreCaseOptions,
        MatchTimeout);

    private static readonly Regex WeakKeywordRegex = new(
        WeakLatinKeywords,
        IgnoreCaseOptions,
        MatchTimeout);

    // Mask URLs with same-length spaces before matching so URL tokens/issue IDs/SafeLinks never match.
    private static readonly Regex UrlMaskRegex = new(
        @"(?:https?://[^\s<>)\""']+|mailto:[^\s<>)\""']+|(?<![A-Za-z0-9@])[A-Za-z0-9.-]+\.(?:com|org|net|io|dev|gov|edu|co|app|ai)/[^\s<>)\""']+)",
        IgnoreCaseOptions,
        MatchTimeout);

    // Google G-123456 format (4-8 digits).
    private static readonly Regex GoogleCodeRegex = new(
        @"(?<![A-Za-z0-9_])G-(?<code>[0-9]{4,8})(?![A-Za-z0-9_])",
        BaseOptions,
        MatchTimeout);

    // Candidate code: same-line 3-3 / 4-4 hyphenated or space-separated, or contiguous 4-8 ASCII digits.
    // ASCII alphanumeric/underscore boundaries block hex (0xc000006d), UUIDs, and identifiers (token_123456)
    // while allowing adjacent CJK characters (验证码为849201).
    private static readonly Regex CandidateRegex = new(
        @"(?<![A-Za-z0-9_])(?<!\d[-/:.,])(?<raw>[0-9]{3}[- \t\u00A0][0-9]{3}|[0-9]{4}[- \t\u00A0][0-9]{4}|[0-9]{4,8})(?![A-Za-z0-9_])(?![-/:.,]\d)",
        BaseOptions,
        MatchTimeout);

    // Contextual OTP phrasing for short messages without an explicit keyword.
    private static readonly Regex ContextualHintRegex = new(
        @"(?:(?<![A-Za-z])(?:use\s+(?:[0-9]{3}[- \t\u00A0][0-9]{3}|[0-9]{4}[- \t\u00A0][0-9]{4}|[0-9]{4,8})\s+to|" +
        @"enter\s+(?:[0-9]{3}[- \t\u00A0][0-9]{3}|[0-9]{4}[- \t\u00A0][0-9]{4}|[0-9]{4,8})|" +
        @"don['’]?t\s+share|do\s+not\s+share|never\s+share|expires?\s+in|valid\s+for|is\s+your)(?![A-Za-z])|" +
        @"请勿透露|請勿透露|切勿告知|请勿泄露|請勿洩露|nicht\s+weitergeben|gultig\s+fur)",
        IgnoreCaseOptions,
        MatchTimeout);

    // Currency prefix immediately before a candidate (e.g. "$1234", "HKD 1234", "EUR 1234", "CHF 1234", "HK$ 1234").
    private static readonly Regex CurrencyPrefixRegex = new(
        @"(?:(?:HK|US|SG|AU|CA|NZ|NT)\$|[$€£¥₹₩₱฿₽]|(?<![A-Za-z])(?:HKD|USD|EUR|CHF|GBP|CNY|RMB|JPY|SGD|AUD|CAD|TWD|KRW|MOP|MYR|THB|INR|RM))\s*$",
        IgnoreCaseOptions,
        MatchTimeout);

    // Currency suffix immediately after a candidate (e.g. "1234 HKD", "1234 EUR", "1234元").
    private static readonly Regex CurrencySuffixRegex = new(
        @"^\s*(?:(?:HKD|USD|EUR|CHF|GBP|CNY|RMB|JPY|SGD|AUD|CAD|TWD|KRW|MOP|MYR|THB|INR)(?![A-Za-z])|元|港幣|港元|美元|歐元|欧元|人民币|人民幣)",
        IgnoreCaseOptions,
        MatchTimeout);

    // Phone number prefix immediately before a candidate (e.g. "+1 555 0100", "Call 555 0100", "tel: 12345678").
    private static readonly Regex PhonePrefixRegex = new(
        @"(?:\+[0-9]{1,3}[\s\-()]*(?:\([0-9]{1,4}\)[\s\-]*)?|(?:(?<![A-Za-z])(?:tel|telephone|phone|call|hotline|fax|sms|whatsapp|dial)(?![A-Za-z])|致电|致電|电话|電話|热线|熱線|联系|聯繫)[\s:：+0-9\-()]{0,16})$",
        IgnoreCaseOptions,
        MatchTimeout);

    // Non-OTP identifier prefix (order ID, card last 4, account/reference number).
    // "account" requires an explicit identifier marker (#, no., number, id) so "to access your account: 123456" is allowed.
    // Masked-card asterisks are bounded to 2-4 chars on the same line so "************" dividers don't match.
    private static readonly Regex NonOtpIdentifierPrefixRegex = new(
        @"(?:(?<![A-Za-z])(?:order|invoice|ticket|booking|tracking|flight|acct|card|ending\s+in|last\s+4|ref(?:erence)?)(?![A-Za-z])[\s#:：*]{1,8}|" +
        @"(?<![A-Za-z])account\s*(?:#|no\.?|num(?:ber)?|id)[\s#:：]{0,4}|" +
        @"(?:订单|訂單|尾号|尾號|卡号|卡號|账号|賬號|账户|帳戶|单号|單號)[\s#:：*]{0,6}|" +
        @"(?<!\*)\*{2,4}[ \t]*)$",
        IgnoreCaseOptions,
        MatchTimeout);

    // Non-OTP compound phrases ending in bare "code" (e.g. "ZIP code", "postal code", "promo code", "error code").
    private static readonly Regex NonOtpCodeWordPrefixRegex = new(
        @"(?<![A-Za-z])(?:zip|postal|post|area|country|promo(?:tional)?|coupon|discount|voucher|referral|error|status|exit|http|swift|sort|branch|routing|airport|dress|source|colou?r|bar|qr|product|item|stock|sku|tax|mcc|currency|iban|bic|visual\s+studio|vs|t3)\s+$",
        IgnoreCaseOptions,
        MatchTimeout);

    // Non-OTP phrases immediately following bare "code" (e.g. "code review", "code expires on 04 Dec 2026").
    private static readonly Regex NonOtpCodeWordSuffixRegex = new(
        @"^\s+(?:review|changes|base|of\s+conduct|snippet|block|coverage|quality|signing|expires?\b|will\s+expire\b)",
        IgnoreCaseOptions,
        MatchTimeout);

    // Date / copyright year context before a 4-digit year (e.g. "04 Dec 2026", "December 4, 2026", "© 2026").
    private static readonly Regex DateYearPrefixRegex = new(
        @"(?:(?:©|copyright)\s*|(?:(?<![A-Za-z])(?:jan(?:uary)?|feb(?:ruary)?|mar(?:ch)?|apr(?:il)?|may|jun(?:e)?|jul(?:y)?|aug(?:ust)?|sep(?:t(?:ember)?)?|oct(?:ober)?|nov(?:ember)?|dec(?:ember)?)(?![A-Za-z])(?:\s+\d{1,2},?)?|expires?\s+on)\s+)$",
        IgnoreCaseOptions,
        MatchTimeout);

    // Sentence boundary check for keyword-to-candidate distance.
    private static readonly Regex HardSentenceBreakRegex = new(
        @"[.!?。！？]\s+",
        BaseOptions,
        MatchTimeout);

    private static readonly Regex DigitRunRegex = new(@"[0-9]{4,8}", BaseOptions, MatchTimeout);
    private static readonly Regex WhitespaceRegex = new(@"\s+", BaseOptions, MatchTimeout);

    /// <summary>
    /// Extracts a normalized 4–8 digit OTP from <paramref name="body"/>, or returns <c>null</c>
    /// if no valid OTP is found, or if the input is empty, exceeds <see cref="MaxInputLength"/>, or times out.
    /// </summary>
    public static string? Extract(string? body)
    {
        if (string.IsNullOrEmpty(body) || body.Length > MaxInputLength) return null;

        try
        {
            string sanitized = FoldDiacritics(MaskUrls(body));

            // 1. Google G-123456 format (unmistakable when accompanied by Google / keyword / OTP phrasing).
            Match googleMatch = GoogleCodeRegex.Match(sanitized);
            if (googleMatch.Success)
            {
                string code = googleMatch.Groups["code"].Value;
                if (sanitized.Contains("Google", StringComparison.OrdinalIgnoreCase) ||
                    StrongKeywordRegex.IsMatch(sanitized) ||
                    WeakKeywordRegex.IsMatch(sanitized) ||
                    ContextualHintRegex.IsMatch(sanitized))
                {
                    return code;
                }
            }

            MatchCollection candidates = CandidateRegex.Matches(sanitized);
            if (candidates.Count == 0) return null;

            // 2. Prefer strong OTP keywords (verification code, security code, OTP, passcode, TAN, CJK, etc.).
            MatchCollection strongMatches = StrongKeywordRegex.Matches(sanitized);
            if (strongMatches.Count > 0)
            {
                string? fromStrong = MatchWithKeywords(
                    sanitized,
                    strongMatches,
                    candidates,
                    isWeakTier: false,
                    standaloneAfterMaxGap: 160);
                if (fromStrong is not null)
                    return fromStrong;
            }

            // 3. Fallback to weak keywords (bare "code", "verify", "pin") with extra non-OTP phrase guards.
            MatchCollection weakMatches = WeakKeywordRegex.Matches(sanitized);
            if (weakMatches.Count > 0)
            {
                string? fromWeak = MatchWithKeywords(
                    sanitized,
                    weakMatches,
                    candidates,
                    isWeakTier: true,
                    standaloneAfterMaxGap: 120);
                if (fromWeak is not null)
                    return fromWeak;
            }

            // 4. Keyword-free contextual fallback for short SMS (<= 220 chars).
            if (strongMatches.Count == 0 &&
                weakMatches.Count == 0 &&
                sanitized.Length <= MaxContextualFallbackLength &&
                ContextualHintRegex.IsMatch(sanitized))
            {
                foreach (Match cand in candidates)
                {
                    if (TryNormalizeValidCandidate(sanitized, cand, rejectBareYear: true, out string? normalized))
                    {
                        return normalized;
                    }
                }
            }

            return null;
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    /// <summary>
    /// Extracts a verification code from an email's subject and plain-text body.
    /// Checks the subject first, then falls back to subject + body truncated to <see cref="MaxInputLength"/>
    /// so long legal footers or signatures do not prevent extraction.
    /// </summary>
    public static string? ExtractFromEmail(string? subject, string? body)
    {
        if (!string.IsNullOrWhiteSpace(subject))
        {
            string? fromSubject = Extract(subject.Length > MaxInputLength ? subject[..MaxInputLength] : subject);
            if (fromSubject is not null)
                return fromSubject;
        }

        if (string.IsNullOrWhiteSpace(body))
            return null;

        string combined = string.IsNullOrWhiteSpace(subject)
            ? body
            : string.Concat(subject.Trim(), "\n", body);

        if (combined.Length > MaxInputLength)
            combined = combined[..MaxInputLength];

        return Extract(combined);
    }

    private static string? MatchWithKeywords(
        string body,
        MatchCollection keywordMatches,
        MatchCollection candidates,
        bool isWeakTier,
        int standaloneAfterMaxGap)
    {
        // Pass A: Inline candidate shortly AFTER a keyword (no sentence break).
        foreach (Match kw in keywordMatches)
        {
            if (isWeakTier && IsNonOtpWeakKeyword(body, kw, forward: true)) continue;
            int kwEnd = kw.Index + kw.Length;
            foreach (Match cand in candidates)
            {
                if (cand.Index < kwEnd) continue;
                int gap = cand.Index - kwEnd;
                if (gap > 64) break;

                string between = body.Substring(kwEnd, gap);
                if (HardSentenceBreakRegex.IsMatch(between)) break;

                if (TryNormalizeValidCandidate(body, cand, rejectBareYear: false, out string? normalized))
                    return normalized;
            }
        }

        // Pass B: Standalone-line OTP shortly AFTER a keyword (common HTML email layout:
        // "Enter this verification code to continue.\n\n123456\n\nThis code expires...").
        foreach (Match kw in keywordMatches)
        {
            if (isWeakTier && IsNonOtpWeakKeyword(body, kw, forward: true)) continue;
            int kwEnd = kw.Index + kw.Length;
            foreach (Match cand in candidates)
            {
                if (cand.Index < kwEnd) continue;
                int gap = cand.Index - kwEnd;
                if (gap > standaloneAfterMaxGap) break;
                if (!IsStandaloneLine(body, cand)) continue;

                string between = body.Substring(kwEnd, gap);
                if (HardSentenceBreakRegex.Matches(between).Count > 1) break;

                if (TryNormalizeValidCandidate(body, cand, rejectBareYear: true, out string? normalized))
                    return normalized;
            }
        }

        // Pass C: Candidate shortly BEFORE a keyword (e.g. "123456 is your verification code").
        foreach (Match kw in keywordMatches)
        {
            if (isWeakTier && IsNonOtpWeakKeyword(body, kw, forward: false)) continue;
            int kwStart = kw.Index;
            Match? bestBefore = null;
            foreach (Match cand in candidates)
            {
                int candEnd = cand.Index + cand.Length;
                if (candEnd > kwStart) break;
                int gap = kwStart - candEnd;
                if (gap > 32) continue;

                string between = body.Substring(candEnd, gap);
                if (HardSentenceBreakRegex.IsMatch(between)) continue;

                if (TryNormalizeValidCandidate(body, cand, rejectBareYear: false, out _))
                    bestBefore = cand; // closest valid candidate before the keyword
            }

            if (bestBefore is not null &&
                TryNormalizeValidCandidate(body, bestBefore, rejectBareYear: false, out string? normalized))
            {
                return normalized;
            }
        }

        return null;
    }

    private static string MaskUrls(string input) =>
        UrlMaskRegex.Replace(input, static m => new string(' ', m.Length));

    private static string FoldDiacritics(string input)
    {
        bool hasNonAscii = false;
        foreach (char c in input)
        {
            if (c > 0x7F)
            {
                hasNonAscii = true;
                break;
            }
        }
        if (!hasNonAscii) return input;

        string normalized = input.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(normalized.Length);
        foreach (char c in normalized)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                sb.Append(c);
        }
        return sb.ToString();
    }

    private static bool IsStandaloneLine(string body, Match candidate)
    {
        int i = candidate.Index - 1;
        bool sawNewlineBefore = false;
        while (i >= 0)
        {
            char c = body[i];
            if (c is '\n' or '\r') { sawNewlineBefore = true; break; }
            if (c is ' ' or '\t' or '\u00A0' or '*') { i--; continue; }
            return false;
        }

        int j = candidate.Index + candidate.Length;
        bool sawNewlineAfter = false;
        while (j < body.Length)
        {
            char c = body[j];
            if (c is '\n' or '\r') { sawNewlineAfter = true; break; }
            if (c is ' ' or '\t' or '\u00A0' or '*') { j++; continue; }
            return false;
        }

        return sawNewlineBefore || sawNewlineAfter;
    }

    private static bool IsNonOtpWeakKeyword(string body, Match keyword, bool forward)
    {
        if (!keyword.Value.Equals("code", StringComparison.OrdinalIgnoreCase))
            return false;

        int prefixStart = Math.Max(0, keyword.Index - 24);
        string prefix = body.Substring(prefixStart, keyword.Index - prefixStart);
        if (NonOtpCodeWordPrefixRegex.IsMatch(prefix))
            return true;

        if (forward)
        {
            int suffixStart = keyword.Index + keyword.Length;
            int suffixLen = Math.Min(32, body.Length - suffixStart);
            string suffix = body.Substring(suffixStart, suffixLen);
            if (NonOtpCodeWordSuffixRegex.IsMatch(suffix))
                return true;
        }

        return false;
    }

    private static bool TryNormalizeValidCandidate(
        string body,
        Match candidate,
        bool rejectBareYear,
        out string? normalized)
    {
        normalized = null;
        string raw = candidate.Groups["raw"].Value;
        string digits = NormalizeDigits(raw);
        if (digits.Length is < 4 or > 8) return false;

        int start = candidate.Index;
        int end = candidate.Index + candidate.Length;

        // Lookback window (up to 32 chars) and lookahead window (up to 16 chars) for false-positive guards.
        int prefixStart = Math.Max(0, start - 32);
        string prefix = body.Substring(prefixStart, start - prefixStart);

        int suffixLen = Math.Min(16, body.Length - end);
        string suffix = body.Substring(end, suffixLen);

        // Guard 1: Currency amounts (prefix or suffix).
        if (CurrencyPrefixRegex.IsMatch(prefix) || CurrencySuffixRegex.IsMatch(suffix))
            return false;

        // Guard 2: Phone numbers (+1..., tel:, Call ..., etc.).
        if (PhonePrefixRegex.IsMatch(prefix))
            return false;

        // Guard 3: Order IDs, card last-4 digits, account/reference numbers.
        // Exempt symmetric Markdown bold (**123456**).
        bool isMarkdownBold = prefix.EndsWith("**", StringComparison.Ordinal) &&
                              !prefix.EndsWith("***", StringComparison.Ordinal) &&
                              suffix.StartsWith("**", StringComparison.Ordinal);
        if (!isMarkdownBold && NonOtpIdentifierPrefixRegex.IsMatch(prefix))
            return false;

        // Guard 4: Leading '#' without being part of a code phrase (e.g. "#123456" ticket/order).
        if (start > 0 && body[start - 1] == '#')
            return false;

        // Guard 5: Years (1990-2099) in date/copyright contexts, or bare years in fallback/standalone mode.
        if (digits.Length == 4 && int.TryParse(digits, out int year) && year is >= 1990 and <= 2099)
        {
            if (rejectBareYear ||
                DateYearPrefixRegex.IsMatch(prefix) ||
                suffix.StartsWith("年", StringComparison.Ordinal))
            {
                return false;
            }
        }

        // Guard 6: Hyphenated/spaced candidate that is actually part of a longer phone-like sequence (e.g. "+1 (415) 123-4567").
        if (raw.Length != digits.Length && prefix.TrimEnd().EndsWith(')'))
            return false;

        normalized = digits;
        return true;
    }

    private static string NormalizeDigits(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            if (c is >= '0' and <= '9') sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>
    /// Masks an OTP for display (all bullets for &lt;= 4 digits, otherwise first 2 and last 2 visible).
    /// </summary>
    public static string Mask(string? code)
    {
        if (string.IsNullOrEmpty(code)) return string.Empty;
        return code.Length <= 4
            ? new string('•', code.Length)
            : $"{code[..2]}{new string('•', code.Length - 4)}{code[^2..]}";
    }

    /// <summary>
    /// Produces a single-line masked preview of notification text for in-memory diagnostics.
    /// Never reveals unmasked digit runs.
    /// </summary>
    public static string Preview(string? body, int maxLength = 120)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxLength);
        if (maxLength == 0 || string.IsNullOrEmpty(body)) return string.Empty;

        bool inputTruncated = body.Length > MaxInputLength;
        string bounded = inputTruncated ? body[..MaxInputLength] : body;
        try
        {
            string flattened = WhitespaceRegex.Replace(bounded, " ").Trim();
            string masked = DigitRunRegex.Replace(flattened, m => Mask(m.Value));
            if (masked.Length <= maxLength && !inputTruncated) return masked;

            int take = Math.Min(masked.Length, maxLength - 1);
            return string.Concat(masked.AsSpan(0, take), "…");
        }
        catch (RegexMatchTimeoutException)
        {
            return string.Empty;
        }
    }
}
