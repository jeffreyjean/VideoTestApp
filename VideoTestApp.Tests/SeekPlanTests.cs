using Xunit;

namespace VideoTestApp.Tests;

public sealed class SeekPlanTests
{
    [Fact]
    public void PlanSeeksThreeTimesThenPausesAndResumes()
    {
        Assert.Equal(
            [SeekPlan.ActionKind.Seek, SeekPlan.ActionKind.Seek, SeekPlan.ActionKind.Seek,
             SeekPlan.ActionKind.Pause, SeekPlan.ActionKind.Resume],
            SeekPlan.Actions.Select(a => a.Kind));
    }

    [Theory]
    [InlineData(0.25, 15)]
    [InlineData(0.60, 36)]
    [InlineData(0.10, 6)]
    [InlineData(1.5, 60)]
    public void TargetIsAFractionOfTheDurationClampedToTheClip(double fraction, double seconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(seconds), SeekPlan.Target(TimeSpan.FromSeconds(60), fraction));
    }

    [Fact]
    public void ResumeFollowsAPauseAfterThePauseLengthAndOtherActionsAfterTheSpacing()
    {
        var recovered = TimeSpan.FromSeconds(10);
        var pause = SeekPlan.Actions.Single(a => a.Kind == SeekPlan.ActionKind.Pause);
        var seek = SeekPlan.Actions[0];

        Assert.Equal(recovered + SeekPlan.PauseLength, SeekPlan.NextActionAt(pause, recovered));
        Assert.Equal(recovered + SeekPlan.Spacing, SeekPlan.NextActionAt(seek, recovered));
    }

    [Fact]
    public void SeekOptionEnablesSeekStressOnlyWithStress()
    {
        var stress = StartupOptions.Parse(["-Stress", "-Loop", "10", "-seek"]);
        Assert.True(stress.Seek);
        Assert.Equal(TimeSpan.FromMinutes(10), stress.LoopDuration);
        Assert.Empty(stress.Warnings);

        var noStress = StartupOptions.Parse(["-Seek"]);
        Assert.False(noStress.Seek);
        Assert.Contains(noStress.Warnings, w => w.Contains("-Seek only applies"));
    }
}
