namespace OtpClipboard.Core;

public sealed class PopupCountdown(TimeProvider clock)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(20);
    private long _started = clock.GetTimestamp();
    private TimeSpan _remaining = Lifetime;
    public bool Paused { get; private set; }

    public TimeSpan Remaining
    {
        get
        {
            var left = Paused ? _remaining : _remaining - clock.GetElapsedTime(_started);
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }
    }

    public void SetPaused(bool paused)
    {
        if (paused == Paused) return;
        _remaining = Remaining;
        _started = clock.GetTimestamp();
        Paused = paused;
    }

    public static string FormatDigits(string code) => code.Length switch
    {
        6 => code.Insert(3, " "),
        8 => code.Insert(4, " "),
        _ => code,
    };

    public static string FormatMasked(int length) => length switch
    {
        6 => "\u2022\u2022\u2022 \u2022\u2022\u2022",
        8 => "\u2022\u2022\u2022\u2022 \u2022\u2022\u2022\u2022",
        _ when length > 0 => new string('\u2022', length),
        _ => string.Empty,
    };
}
