namespace OtpClipboard.Desktop;

internal readonly record struct LayoutRect(int Left, int Top, int Width, int Height)
{
    public int Right => Left + Width;
    public int Bottom => Top + Height;
}

internal sealed record SettingsLayoutResult(
    int WindowX,
    int WindowY,
    int WindowWidth,
    int WindowHeight,
    int ClientWidth,
    int ClientHeight,
    int ContentHeight,
    bool NeedsVerticalScroll,
    int MaxScrollOffset,
    int ScrollOffset,
    IReadOnlyDictionary<int, LayoutRect> ControlRects);

/// <summary>
/// Pure DPI-aware and small-screen-aware layout engine for <see cref="SettingsWindow"/>.
/// Computes monitor-clamped window bounds, vertical scroll metrics, and non-overlapping
/// child control rectangles.
/// </summary>
internal static class SettingsLayout
{
    internal const int IdIntro = 1001;
    internal const int IdSourcesHeader = 1002;
    internal const int IdPhoneCheck = 1003;
    internal const int IdPhoneNote = 1004;
    internal const int IdOutlookCheck = 1005;
    internal const int IdOutlookNote = 1006;

    internal const int IdProtectionHeader = 1007;
    internal const int IdRequireUnlockCheck = 1008;
    internal const int IdRequireUnlockNote = 1009;
    internal const int IdShowPopupCheck = 1010;
    internal const int IdAutoClearCheck = 1011;
    internal const int IdClipboardNote = 1012;
    internal const int IdStartupCheck = 1013;
    internal const int IdStartupNote = 1014;

    internal const int IdAdvancedHeader = 1015;
    internal const int IdOtherAppsCheck = 1016;
    internal const int IdBridgeCheck = 1017;
    internal const int IdAdvancedNote = 1018;
    internal const int IdAdvancedConfirmCheck = 1019;

    internal const int IdSampleHeader = 1020;
    internal const int IdSampleCard = 1021;
    internal const int IdSamplePrompt = 1022;
    internal const int IdSampleEdit = 1023;
    internal const int IdSampleInsertButton = 1024;
    internal const int IdSampleNote = 1025;

    internal const int IdStatusLabel = 1026;
    internal const int IdOpenPrivacyButton = 1027;
    internal const int IdTrySampleButton = 1028;
    internal const int IdSaveButton = 1029;
    internal const int IdCloseButton = 1030;

    internal const int PreferredClientWidthDip = 640;
    internal const int MinClientWidthDip = 360;
    internal const int MinClientHeightDip = 300;
    internal const int WorkAreaMarginDip = 24;

    internal static int Scale(int dip, uint dpi)
    {
        uint effectiveDpi = dpi < 72 ? 96u : dpi;
        return (int)Math.Round(dip * effectiveDpi / 96.0);
    }

    internal static SettingsLayoutResult Compute(
        SettingsState state,
        uint dpi,
        int workLeft,
        int workTop,
        int workRight,
        int workBottom,
        int nonClientWidth,
        int nonClientHeight,
        int scrollbarWidth,
        int? overrideClientWidth = null,
        int? overrideClientHeight = null,
        int requestedScrollOffset = 0)
    {
        int s(int dip) => Scale(dip, dpi);

        int workWidth = Math.Max(s(MinClientWidthDip) + nonClientWidth, workRight - workLeft);
        int workHeight = Math.Max(s(MinClientHeightDip) + nonClientHeight, workBottom - workTop);
        int margin = s(WorkAreaMarginDip);

        int maxOuterWidth = Math.Max(s(MinClientWidthDip) + nonClientWidth, workWidth - margin * 2);
        int maxOuterHeight = Math.Max(s(MinClientHeightDip) + nonClientHeight, workHeight - margin * 2);

        int desiredClientWidth = overrideClientWidth
            ?? Math.Min(s(PreferredClientWidthDip), Math.Max(s(MinClientWidthDip), maxOuterWidth - nonClientWidth));

        // First pass: measure total content height without scrollbar reservation.
        var measured = LayoutControls(state, dpi, desiredClientWidth, scrollOffset: 0);
        int preferredOuterHeight = measured.ContentHeight + nonClientHeight;

        int clientHeight;
        int outerWidth;
        int outerHeight;

        if (overrideClientHeight.HasValue)
        {
            clientHeight = Math.Max(1, overrideClientHeight.Value);
            outerWidth = desiredClientWidth + nonClientWidth;
            outerHeight = clientHeight + nonClientHeight;
        }
        else
        {
            outerHeight = Math.Min(preferredOuterHeight, maxOuterHeight);
            clientHeight = Math.Max(s(MinClientHeightDip), outerHeight - nonClientHeight);
            outerWidth = Math.Min(desiredClientWidth + nonClientWidth, maxOuterWidth);
            desiredClientWidth = Math.Max(s(MinClientWidthDip), outerWidth - nonClientWidth);
        }

        bool needsScroll = measured.ContentHeight > clientHeight;
        int effectiveContentWidth = desiredClientWidth;

        // If vertical scrolling is needed and we aren't sized from an explicit client width
        // (which already excludes the WS_VSCROLL bar), reserve scrollbar width in layout.
        if (needsScroll && !overrideClientWidth.HasValue)
        {
            effectiveContentWidth = Math.Max(s(MinClientWidthDip) - scrollbarWidth, desiredClientWidth - scrollbarWidth);
            measured = LayoutControls(state, dpi, effectiveContentWidth, scrollOffset: 0);
            needsScroll = measured.ContentHeight > clientHeight;
        }

        int maxScroll = Math.Max(0, measured.ContentHeight - clientHeight);
        int clampedScroll = Math.Clamp(requestedScrollOffset, 0, maxScroll);
        var finalPass = clampedScroll == 0
            ? measured
            : LayoutControls(state, dpi, effectiveContentWidth, clampedScroll);

        int windowX = workLeft + Math.Max(0, (workWidth - outerWidth) / 2);
        int windowY = workTop + Math.Max(0, (workHeight - outerHeight) / 2);

        return new SettingsLayoutResult(
            WindowX: windowX,
            WindowY: windowY,
            WindowWidth: outerWidth,
            WindowHeight: outerHeight,
            ClientWidth: effectiveContentWidth,
            ClientHeight: clientHeight,
            ContentHeight: finalPass.ContentHeight,
            NeedsVerticalScroll: needsScroll,
            MaxScrollOffset: maxScroll,
            ScrollOffset: clampedScroll,
            ControlRects: finalPass.Rects);
    }

    private static (int ContentHeight, Dictionary<int, LayoutRect> Rects) LayoutControls(
        SettingsState state,
        uint dpi,
        int clientWidth,
        int scrollOffset)
    {
        int s(int dip) => Scale(dip, dpi);
        var rects = new Dictionary<int, LayoutRect>(32);

        int pad = s(16);
        int indent = s(22);
        int gapSmall = s(4);
        int gapMed = s(8);
        int gapSection = s(14);
        int contentWidth = Math.Max(s(280), clientWidth - pad * 2);
        int indentWidth = Math.Max(s(240), contentWidth - indent);

        int headerH = s(20);
        int checkH = s(clientWidth < s(455) ? 40 : 22);
        int buttonH = s(30);
        int editH = s(26);

        // Estimate wrapped static-text height conservatively based on available width in DIPs.
        int WrapHeight(string text, int widthPx, int minLines = 1)
        {
            double widthDip = widthPx * 96.0 / Math.Max(72u, dpi);
            int charsPerLine = Math.Max(28, (int)Math.Floor(widthDip / 7.3));
            int lines = Math.Max(minLines, (int)Math.Ceiling(text.Length / (double)charsPerLine));
            return s(lines * 20 + 4);
        }

        int y = pad;

        void Place(int id, int x, int w, int h)
        {
            rects[id] = new LayoutRect(x, y - scrollOffset, w, h);
            y += h;
        }

        // Intro
        Place(IdIntro, pad, contentWidth, WrapHeight(state.IntroText, contentWidth, 2));
        y += gapSection;

        // Sources section
        Place(IdSourcesHeader, pad, contentWidth, headerH);
        y += gapSmall;
        Place(IdPhoneCheck, pad, contentWidth, checkH);
        Place(IdPhoneNote, pad + indent, indentWidth, WrapHeight(SettingsCopy.PhoneNote, indentWidth, 2));
        y += gapMed;
        Place(IdOutlookCheck, pad, contentWidth, checkH);
        Place(IdOutlookNote, pad + indent, indentWidth, WrapHeight(SettingsCopy.OutlookNote, indentWidth, 2));
        y += gapSection;

        // Protection & behavior section
        Place(IdProtectionHeader, pad, contentWidth, headerH);
        y += gapSmall;
        Place(IdRequireUnlockCheck, pad, contentWidth, checkH);
        Place(IdRequireUnlockNote, pad + indent, indentWidth, WrapHeight(SettingsCopy.RequireUnlockNote, indentWidth, 2));
        y += gapMed;
        Place(IdShowPopupCheck, pad, contentWidth, checkH);
        y += gapSmall;
        Place(IdAutoClearCheck, pad, contentWidth, checkH);
        Place(IdClipboardNote, pad + indent, indentWidth, WrapHeight(SettingsCopy.ClipboardScopeNote, indentWidth, 2));
        y += gapMed;
        Place(IdStartupCheck, pad, contentWidth, checkH);
        if (!state.Draft.CanChangeStartup)
        {
            Place(IdStartupNote, pad + indent, indentWidth, WrapHeight(SettingsCopy.StartupUnavailableNote, indentWidth, 1));
        }
        y += gapSection;

        // Advanced section
        Place(IdAdvancedHeader, pad, contentWidth, headerH);
        y += gapSmall;
        Place(IdOtherAppsCheck, pad, contentWidth, checkH);
        y += gapSmall;
        Place(IdBridgeCheck, pad, contentWidth, checkH);
        Place(IdAdvancedNote, pad + indent, indentWidth, WrapHeight(SettingsCopy.AdvancedNote, indentWidth, 2));
        if (state.NeedsAdvancedConfirmation)
        {
            y += gapSmall;
            Place(IdAdvancedConfirmCheck, pad + indent, indentWidth, checkH + s(6));
        }
        y += gapSection;

        // Synthetic sample section (only occupies space when opened)
        if (state.SampleVisible)
        {
            Place(IdSampleHeader, pad, contentWidth, headerH);
            y += gapSmall;
            Place(IdSampleCard, pad, contentWidth, WrapHeight(SettingsCopy.SampleCardHeader, contentWidth, 1));
            y += gapSmall;
            Place(IdSamplePrompt, pad, contentWidth, WrapHeight(SettingsCopy.SampleFieldPrompt, contentWidth, 1));
            y += gapSmall;

            int insertBtnW = s(128);
            int editW = Math.Max(s(120), contentWidth - insertBtnW - gapMed);
            rects[IdSampleEdit] = new LayoutRect(pad, y - scrollOffset, editW, editH);
            rects[IdSampleInsertButton] = new LayoutRect(pad + editW + gapMed, y - scrollOffset, insertBtnW, editH);
            y += editH + gapSmall;

            if (state.SampleInserted)
            {
                Place(IdSampleNote, pad, contentWidth, WrapHeight(SettingsCopy.SampleInsertedNote, contentWidth, 1));
            }
            y += gapSection;
        }

        // Status / recovery banner
        string statusText = state.StatusBannerText;
        if (!string.IsNullOrWhiteSpace(statusText))
        {
            Place(IdStatusLabel, pad, contentWidth, WrapHeight(statusText, contentWidth, 2));
            y += gapMed;
        }

        // Action row(s)
        int btnGap = s(8);
        int sampleBtnW = s(112);
        int privacyBtnW = s(156);
        int saveBtnW = s(106);
        int closeBtnW = s(82);

        if (state.ShowPrivacySettings)
        {
            // Place Open Windows settings on its own row if the width is narrow, otherwise share left side.
            int totalWithPrivacy = sampleBtnW + privacyBtnW + saveBtnW + closeBtnW + btnGap * 3;
            if (totalWithPrivacy <= contentWidth)
            {
                rects[IdTrySampleButton] = new LayoutRect(pad, y - scrollOffset, sampleBtnW, buttonH);
                rects[IdOpenPrivacyButton] = new LayoutRect(pad + sampleBtnW + btnGap, y - scrollOffset, privacyBtnW, buttonH);
                rects[IdCloseButton] = new LayoutRect(pad + contentWidth - closeBtnW, y - scrollOffset, closeBtnW, buttonH);
                rects[IdSaveButton] = new LayoutRect(pad + contentWidth - closeBtnW - btnGap - saveBtnW, y - scrollOffset, saveBtnW, buttonH);
                y += buttonH;
            }
            else
            {
                rects[IdTrySampleButton] = new LayoutRect(pad, y - scrollOffset, sampleBtnW, buttonH);
                rects[IdOpenPrivacyButton] = new LayoutRect(pad + sampleBtnW + btnGap, y - scrollOffset, privacyBtnW, buttonH);
                y += buttonH + gapMed;
                rects[IdCloseButton] = new LayoutRect(pad + contentWidth - closeBtnW, y - scrollOffset, closeBtnW, buttonH);
                rects[IdSaveButton] = new LayoutRect(pad + contentWidth - closeBtnW - btnGap - saveBtnW, y - scrollOffset, saveBtnW, buttonH);
                y += buttonH;
            }
        }
        else
        {
            rects[IdTrySampleButton] = new LayoutRect(pad, y - scrollOffset, sampleBtnW, buttonH);
            rects[IdCloseButton] = new LayoutRect(pad + contentWidth - closeBtnW, y - scrollOffset, closeBtnW, buttonH);
            rects[IdSaveButton] = new LayoutRect(pad + contentWidth - closeBtnW - btnGap - saveBtnW, y - scrollOffset, saveBtnW, buttonH);
            y += buttonH;
        }

        y += pad;
        return (y, rects);
    }
}
