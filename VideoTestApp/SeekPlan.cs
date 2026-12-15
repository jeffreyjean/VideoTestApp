namespace VideoTestApp;

/// <summary>
/// The user actions a <c>-Seek</c> stress run performs on every file: three seeks, then a pause and a resume.
/// Each action must show a new frame within <see cref="RecoveryTimeout"/>.
/// </summary>
public static class SeekPlan
{
    public enum ActionKind { Seek, Pause, Resume }

    public sealed record Action(ActionKind Kind, double Fraction, string Label);

    /// <summary>Playback before the first action.</summary>
    public static readonly TimeSpan FirstActionAfter = TimeSpan.FromSeconds(5);

    /// <summary>Normal playback between one action's recovery and the next action.</summary>
    public static readonly TimeSpan Spacing = TimeSpan.FromSeconds(2);

    public static readonly TimeSpan PauseLength = TimeSpan.FromSeconds(1);

    public static readonly TimeSpan RecoveryTimeout = TimeSpan.FromSeconds(2);

    public static IReadOnlyList<Action> Actions { get; } =
    [
        new(ActionKind.Seek, 0.25, "seek to 25%"),
        new(ActionKind.Seek, 0.60, "seek to 60%"),
        new(ActionKind.Seek, 0.10, "seek back to 10%"),
        new(ActionKind.Pause, 0, "pause"),
        new(ActionKind.Resume, 0, "resume"),
    ];

    public static TimeSpan Target(TimeSpan duration, double fraction) =>
        TimeSpan.FromTicks((long)(duration.Ticks * Math.Clamp(fraction, 0, 1)));

    /// <summary>When the action after <paramref name="action"/> may start, given when this one recovered.</summary>
    public static TimeSpan NextActionAt(Action action, TimeSpan recoveredAt) =>
        recoveredAt + (action.Kind == ActionKind.Pause ? PauseLength : Spacing);
}
