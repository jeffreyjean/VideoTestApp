using System.Globalization;
using System.Runtime.InteropServices;

namespace VideoTestApp;

/// <summary>Frame pacing for one played file, from the times its frames reached the display surface.</summary>
public sealed record FramePacingSummary(
    int Frames,
    double? FirstFrameSeconds,
    double P50IntervalMs,
    double P99IntervalMs,
    double MaxGapMs,
    double OnePercentLowFps,
    double DroppedPercent)
{
    public override string ToString() => string.Create(CultureInfo.InvariantCulture,
        $"first-frame {(FirstFrameSeconds is double first ? first.ToString("0.00", CultureInfo.InvariantCulture) : "--")}s  " +
        $"p50 {P50IntervalMs:0.0}ms  p99 {P99IntervalMs:0.0}ms  max-gap {MaxGapMs:0}ms  " +
        $"1%-low {OnePercentLowFps:0.0} FPS  dropped {DroppedPercent:0.0}%");
}

/// <summary>
/// Records frame times for one file and reports stutter that an average FPS hides: time to first frame,
/// median and 99th-percentile frame interval, the longest gap, 1% low FPS and the share of expected frames missing.
/// </summary>
public sealed class FramePacing
{
    private readonly List<TimeSpan> _frames = new();
    private TimeSpan _startedAt;

    public int FrameCount => _frames.Count;

    /// <summary>Time of the newest frame, or of <see cref="Start"/> when none has arrived yet.</summary>
    public TimeSpan LastActivity => _frames.Count > 0 ? _frames[^1] : _startedAt;

    public void Start(TimeSpan now)
    {
        _frames.Clear();
        _startedAt = now;
    }

    public void RecordFrame(TimeSpan now) => _frames.Add(now);

    /// <param name="sourceFps">The file's nominal frame rate, when known.</param>
    /// <param name="refreshHz">The display refresh rate; frames above it can't be shown, so it caps the expected rate.</param>
    public FramePacingSummary Summarize(double? sourceFps, double refreshHz)
    {
        if (_frames.Count == 0)
        {
            return new FramePacingSummary(0, null, 0, 0, 0, 0, 0);
        }

        var first = (_frames[0] - _startedAt).TotalSeconds;
        if (_frames.Count < 2)
        {
            return new FramePacingSummary(1, first, 0, 0, 0, 0, 0);
        }

        var intervals = new double[_frames.Count - 1];
        for (var i = 1; i < _frames.Count; i++)
        {
            intervals[i - 1] = (_frames[i] - _frames[i - 1]).TotalMilliseconds;
        }

        Array.Sort(intervals);
        var worstCount = Math.Max(1, intervals.Length / 100);
        var worstMean = intervals.AsSpan(intervals.Length - worstCount).ToArray().Average();

        var expectedFps = sourceFps is double fps && fps > 0 ? Math.Min(fps, refreshHz) : refreshHz;
        var spanSeconds = (_frames[^1] - _frames[0]).TotalSeconds;
        var dropped = spanSeconds > 0 && expectedFps > 0
            ? Math.Max(0, 1 - intervals.Length / (spanSeconds * expectedFps)) * 100
            : 0;

        return new FramePacingSummary(
            _frames.Count,
            first,
            Percentile(intervals, 0.50),
            Percentile(intervals, 0.99),
            intervals[^1],
            worstMean > 0 ? 1000 / worstMean : 0,
            dropped);
    }

    // Nearest-rank percentile of an ascending array.
    private static double Percentile(double[] sorted, double fraction) =>
        sorted[Math.Clamp((int)Math.Ceiling(fraction * sorted.Length) - 1, 0, sorted.Length - 1)];

    /// <summary>Refresh rate of the primary display in Hz, or 60 when Windows doesn't report one.</summary>
    public static double PrimaryDisplayRefreshHz()
    {
        var mode = new DevMode { dmSize = (short)Marshal.SizeOf<DevMode>() };
        return EnumDisplaySettingsW(null, EnumCurrentSettings, ref mode) && mode.dmDisplayFrequency > 1
            ? mode.dmDisplayFrequency
            : 60;
    }

    private const int EnumCurrentSettings = -1;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplaySettingsW(string? deviceName, int modeNum, ref DevMode devMode);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public short dmSpecVersion;
        public short dmDriverVersion;
        public short dmSize;
        public short dmDriverExtra;
        public int dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public int dmDisplayOrientation;
        public int dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel;
        public int dmPelsWidth;
        public int dmPelsHeight;
        public int dmDisplayFlags;
        public int dmDisplayFrequency;
        public int dmICMMethod;
        public int dmICMIntent;
        public int dmMediaType;
        public int dmDitherType;
        public int dmReserved1;
        public int dmReserved2;
        public int dmPanningWidth;
        public int dmPanningHeight;
    }
}
