using Xunit;

namespace VideoTestApp.Tests;

public sealed class FramePacingTests
{
    private static FramePacing Record(TimeSpan start, IEnumerable<double> frameSeconds)
    {
        var pacing = new FramePacing();
        pacing.Start(start);
        foreach (var seconds in frameSeconds)
        {
            pacing.RecordFrame(TimeSpan.FromSeconds(seconds));
        }

        return pacing;
    }

    [Fact]
    public void SteadyFramesAtTheSourceRateReportNoDropsOrStutter()
    {
        var pacing = Record(TimeSpan.Zero, Enumerable.Range(0, 601).Select(i => 0.1 + i / 60.0));

        var summary = pacing.Summarize(sourceFps: 60, refreshHz: 60);

        Assert.Equal(601, summary.Frames);
        Assert.Equal(0.1, summary.FirstFrameSeconds!.Value, 6);
        Assert.Equal(1000 / 60.0, summary.P50IntervalMs, 3);
        Assert.Equal(1000 / 60.0, summary.P99IntervalMs, 3);
        Assert.Equal(1000 / 60.0, summary.MaxGapMs, 3);
        Assert.Equal(60, summary.OnePercentLowFps, 3);
        Assert.Equal(0, summary.DroppedPercent, 3);
    }

    [Fact]
    public void OneLongGapShowsInMaxGapOnePercentLowAndDrops()
    {
        // 300 frames at 60 FPS, a 500 ms stall, then 300 more frames.
        var times = Enumerable.Range(0, 300).Select(i => i / 60.0)
            .Concat(Enumerable.Range(0, 300).Select(i => 299 / 60.0 + 0.5 + i / 60.0));

        var summary = Record(TimeSpan.Zero, times).Summarize(sourceFps: 60, refreshHz: 60);

        Assert.Equal(500, summary.MaxGapMs, 3);
        Assert.Equal(1000 / 60.0, summary.P50IntervalMs, 3);
        // 599 intervals -> the worst 5 (1%) average (500 + 4 x 16.7) ms.
        Assert.Equal(1000 / ((500 + 4 * 1000 / 60.0) / 5), summary.OnePercentLowFps, 3);
        Assert.InRange(summary.DroppedPercent, 4.5, 4.7);
    }

    [Fact]
    public void ExpectedRateIsCappedByTheDisplayRefresh()
    {
        // A 120 FPS file on a 60 Hz panel that shows every refresh has dropped nothing.
        var summary = Record(TimeSpan.Zero, Enumerable.Range(0, 121).Select(i => i / 60.0))
            .Summarize(sourceFps: 120, refreshHz: 60);

        Assert.Equal(0, summary.DroppedPercent, 3);
    }

    [Fact]
    public void HalfRateDeliveryReportsHalfTheFramesDropped()
    {
        var summary = Record(TimeSpan.Zero, Enumerable.Range(0, 301).Select(i => i / 30.0))
            .Summarize(sourceFps: 60, refreshHz: 60);

        Assert.Equal(50, summary.DroppedPercent, 3);
    }

    [Fact]
    public void LastActivityFollowsTheNewestFrameOrTheStartTime()
    {
        var pacing = new FramePacing();
        pacing.Start(TimeSpan.FromSeconds(5));
        Assert.Equal(TimeSpan.FromSeconds(5), pacing.LastActivity);

        pacing.RecordFrame(TimeSpan.FromSeconds(5.5));
        pacing.RecordFrame(TimeSpan.FromSeconds(5.6));
        Assert.Equal(TimeSpan.FromSeconds(5.6), pacing.LastActivity);
        Assert.Equal(2, pacing.FrameCount);
    }

    [Fact]
    public void NoFramesGivesAnEmptySummary()
    {
        var summary = new FramePacing().Summarize(sourceFps: 24, refreshHz: 60);

        Assert.Equal(0, summary.Frames);
        Assert.Null(summary.FirstFrameSeconds);
        Assert.Equal("first-frame --s  p50 0.0ms  p99 0.0ms  max-gap 0ms  1%-low 0.0 FPS  dropped 0.0%  max-gap-at --s  gaps>100ms 0",
            summary.ToString());
    }

    [Fact]
    public void SummaryTextFollowsTheStressLogFormat()
    {
        var summary = new FramePacingSummary(10, 0.25, 16.7, 33.4, 50, 30, 1.24, 12.34, 2);

        Assert.Equal("first-frame 0.25s  p50 16.7ms  p99 33.4ms  max-gap 50ms  1%-low 30.0 FPS  dropped 1.2%  max-gap-at 12.3s  gaps>100ms 2",
            summary.ToString());
    }

    [Fact]
    public void LongestGapReportsItsPlaybackPositionAndLongGapsAreCounted()
    {
        var pacing = new FramePacing();
        pacing.Start(TimeSpan.Zero);
        var t = 0.0;
        for (var i = 0; i < 120; i++)
        {
            // Gaps of 150 ms before frame 40 and 120 ms before frame 90; 1/60 s otherwise.
            t += i == 40 ? 0.150 : i == 90 ? 0.120 : 1 / 60.0;
            pacing.RecordFrame(TimeSpan.FromSeconds(t), TimeSpan.FromSeconds(10 + t));
        }

        var summary = pacing.Summarize(sourceFps: 60, refreshHz: 60);

        Assert.Equal(150, summary.MaxGapMs, 3);
        Assert.Equal(10 + 40 / 60.0 + 0.150, summary.MaxGapAtSeconds!.Value, 3);
        Assert.Equal(2, summary.LongGaps);
    }

    [Fact]
    public void BreakExcludesADeliberateInterruptionFromTheStatistics()
    {
        var pacing = new FramePacing();
        pacing.Start(TimeSpan.Zero);
        for (var i = 0; i < 60; i++)
        {
            pacing.RecordFrame(TimeSpan.FromSeconds(i / 60.0));
        }

        pacing.Break(); // e.g. a 1 s pause
        for (var i = 0; i < 60; i++)
        {
            pacing.RecordFrame(TimeSpan.FromSeconds(2 + i / 60.0));
        }

        var summary = pacing.Summarize(sourceFps: 60, refreshHz: 60);

        Assert.Equal(120, summary.Frames);
        Assert.Equal(1000 / 60.0, summary.MaxGapMs, 3);
        Assert.Equal(0, summary.LongGaps);
        Assert.Equal(0, summary.DroppedPercent, 3);
    }
}