namespace VideoTestApp;

/// <summary>
/// -Toggle measurements for one clip: rendered frames and time per display mode, and the longest frame gap in
/// the <see cref="SwitchWindow"/> after each switch between window and full screen.
/// </summary>
public sealed class DisplayModeMeter
{
    public static readonly TimeSpan SwitchWindow = TimeSpan.FromSeconds(1);

    private readonly TimeSpan[] _time = new TimeSpan[2];
    private readonly int[] _frames = new int[2];
    private TimeSpan? _lastFrame;
    private bool _lastFrameFullScreen;
    private TimeSpan? _switchedAt;
    private bool _fullScreen;

    public int Switches { get; private set; }
    public TimeSpan MaxSwitchGap { get; private set; }
    public double WindowFps => Fps(0);
    public double FullScreenFps => Fps(1);

    /// <summary>Starts a new clip; the current display mode is kept.</summary>
    public void Reset()
    {
        Array.Clear(_time);
        Array.Clear(_frames);
        _lastFrame = null;
        _switchedAt = null;
        Switches = 0;
        MaxSwitchGap = TimeSpan.Zero;
    }

    public void SetFullScreen(bool fullScreen, TimeSpan now)
    {
        if (fullScreen == _fullScreen)
        {
            return;
        }

        _fullScreen = fullScreen;
        Switches++;
        _switchedAt = now;
    }

    public void RecordFrame(TimeSpan now)
    {
        if (_lastFrame is TimeSpan last)
        {
            // The interval belongs to the mode the previous frame was shown in.
            var gap = now - last;
            var mode = _lastFrameFullScreen ? 1 : 0;
            _time[mode] += gap;
            _frames[mode]++;
            if (_switchedAt is TimeSpan switched && now >= switched && now - switched <= SwitchWindow && gap > MaxSwitchGap)
            {
                MaxSwitchGap = gap;
            }
        }

        _lastFrame = now;
        _lastFrameFullScreen = _fullScreen;
    }

    private double Fps(int mode) => _time[mode] > TimeSpan.Zero ? _frames[mode] / _time[mode].TotalSeconds : 0;
}
