using Xunit;

namespace VideoTestApp.Tests;

public sealed class FrameRateMeterTests
{
    [Theory]
    [InlineData(24)]
    [InlineData(30)]
    [InlineData(60)]
    public void MeasuresDeliveredFramesDuringWarmup(int fps)
    {
        var meter = new FrameRateMeter(TimeSpan.FromSeconds(2));
        meter.Reset(TimeSpan.Zero);
        for (var frame = 1; frame <= fps; frame++)
        {
            meter.RecordFrame(TimeSpan.FromSeconds((double)frame / fps));
        }

        Assert.Equal(fps, meter.GetFramesPerSecond(TimeSpan.FromSeconds(1)), 6);
    }

    [Fact]
    public void RollingWindowExcludesOldFramesAndDecaysToZeroAfterStall()
    {
        var meter = new FrameRateMeter(TimeSpan.FromSeconds(2));
        meter.Reset(TimeSpan.Zero);
        for (var frame = 1; frame <= 120; frame++)
        {
            meter.RecordFrame(TimeSpan.FromSeconds(frame / 30.0));
        }

        Assert.Equal(30, meter.GetFramesPerSecond(TimeSpan.FromSeconds(4)), 6);
        Assert.Equal(15, meter.GetFramesPerSecond(TimeSpan.FromSeconds(5)), 6);
        Assert.Equal(0, meter.GetFramesPerSecond(TimeSpan.FromSeconds(6)));
    }

    [Fact]
    public void ResetExcludesFramesBeforePauseOrSeek()
    {
        var meter = new FrameRateMeter(TimeSpan.FromSeconds(2));
        meter.RecordFrame(TimeSpan.FromSeconds(1));
        meter.Reset(TimeSpan.FromSeconds(10));
        Assert.Equal(0, meter.GetFramesPerSecond(TimeSpan.FromSeconds(10)));

        meter.RecordFrame(TimeSpan.FromSeconds(10.5));
        Assert.Equal(2, meter.GetFramesPerSecond(TimeSpan.FromSeconds(10.5)), 6);
    }

    private static TimeSpan Ms(double ms) => TimeSpan.FromMilliseconds(ms);

    [Fact]
    public void DisplayModeMeterSplitsFpsByModeAndKeepsTheWorstGapAfterASwitch()
    {
        var meter = new DisplayModeMeter();
        // 60 FPS in window for 1 s, a 150 ms stall across the switch, then 30 FPS in full screen for 1 s.
        var now = 0.0;
        for (var i = 0; i <= 60; i++, now += 1000.0 / 60) meter.RecordFrame(Ms(now));
        now -= 1000.0 / 60;
        meter.SetFullScreen(true, Ms(now + 10));
        now += 150;
        meter.RecordFrame(Ms(now));
        for (var i = 0; i < 30; i++) meter.RecordFrame(Ms(now += 1000.0 / 30));

        Assert.Equal(1, meter.Switches);
        Assert.Equal(150, meter.MaxSwitchGap.TotalMilliseconds, 6);
        Assert.Equal(61 / 1.15, meter.WindowFps, 3); // the stall is the last window interval: 61 intervals in 1.15 s
        Assert.Equal(30, meter.FullScreenFps, 6);
    }

    [Fact]
    public void DisplayModeMeterIgnoresGapsLongAfterASwitch()
    {
        var meter = new DisplayModeMeter();
        meter.RecordFrame(Ms(0));
        meter.SetFullScreen(true, Ms(5));
        meter.RecordFrame(Ms(20));
        meter.RecordFrame(Ms(1500)); // 1.5 s after the switch: a stall, but not the switch's
        Assert.Equal(20, meter.MaxSwitchGap.TotalMilliseconds, 6);
    }

    [Fact]
    public void DisplayModeMeterResetKeepsTheCurrentMode()
    {
        var meter = new DisplayModeMeter();
        meter.SetFullScreen(true, Ms(0));
        meter.RecordFrame(Ms(100));
        meter.Reset();
        meter.RecordFrame(Ms(200));
        meter.RecordFrame(Ms(250));

        Assert.Equal(0, meter.Switches);
        Assert.Equal(TimeSpan.Zero, meter.MaxSwitchGap);
        Assert.Equal(0, meter.WindowFps);
        Assert.Equal(20, meter.FullScreenFps, 6);
    }
}
