using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Windows.Media.Playback;

namespace VideoTestApp;

public partial class MainWindow : Window
{
    private static readonly TimeSpan StressOpenTimeout = TimeSpan.FromSeconds(30);
    // A stress file fails when no frame arrives for this long while its playback position keeps advancing.
    private static readonly TimeSpan StressFreezeTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan StressFreezeMinAdvance = TimeSpan.FromSeconds(1);

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly FrameRateMeter _fps = new(TimeSpan.FromSeconds(2));
    private readonly FramePacing _pacing = new();
    private double _refreshHz = 60;
    private int _pacingFramesSeen;
    private TimeSpan _positionAtLastFrame;
    // -Seek stress state for the current file.
    private int _seekStep;
    private TimeSpan _seekNextAt;
    private TimeSpan _seekActionAt;
    private TimeSpan _seekTarget;
    private TimeSpan _seekFrom;
    private bool _seekPending;
    private bool _seekPaused;
    private readonly List<double> _seekRecoveriesMs = new();
    private double _resumeRecoveryMs = -1;
    private readonly DispatcherTimer _timer;
    private readonly StartupOptions _options;
    private readonly string _mediaFolder;
    private readonly Stopwatch _filePlayTime = new();
    private readonly Stopwatch _stressElapsed = new();
    private VideoPlayback? _playback;
    private VideoInfo? _info;
    private StressRun? _stress;
    private TimeSpan _stressFileStartedAt;
    private bool _stressFileDone;
    private int _fileFrames;
    private bool _opening;
    private bool _seeking;
    private bool _updatingSeek;
    private bool _closing;
    private bool _closed;
    private bool _ready;
    private bool _ended;

    public MainWindow(StartupOptions options, string mediaFolder)
    {
        _options = options;
        _mediaFolder = mediaFolder;
        InitializeComponent();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _timer.Tick += (_, _) => OnTimerTick();
        _timer.Start();
        Loaded += async (_, _) =>
        {
            _ = ShowSystemInfoAsync();
            if (_options.Warnings.Count > 0)
            {
                SetStatus(string.Join(" ", _options.Warnings), true);
            }

            if (_options.Stress)
            {
                StartStress();
            }
            else if (_options.FilePath is not null)
            {
                await OpenVideoAsync(_options.FilePath);
            }
        };
    }

    private async Task ShowSystemInfoAsync()
    {
        SystemInfo info;
        try
        {
            info = await Task.Run(SystemInfo.Collect);
        }
        catch (Exception exception) when (exception is COMException or UnauthorizedAccessException
                                          or System.Security.SecurityException)
        {
            WindowsNameText.Text = $"System information unavailable: {exception.Message}";
            GpuPanel.Children.Clear();
            HevcPanel.Children.Clear();
            return;
        }

        WindowsNameText.Text = info.WindowsName;
        WindowsVersionText.Text = info.WindowsVersion;

        GpuPanel.Children.Clear();
        var hardware = info.Adapters.Where(adapter => adapter.IsHardware).ToList();
        if (hardware.Count == 0)
        {
            AddInfoLine(GpuPanel, "No hardware GPU detected", bold: true);
            var software = info.Adapters.FirstOrDefault();
            AddInfoLine(GpuPanel, $"Render adapter: {software?.Name ?? "none"}");
            AddInfoLine(GpuPanel, "Expected video decoding: software (CPU)", warning: true);
        }
        else
        {
            for (var index = 0; index < hardware.Count; index++)
            {
                AddInfoLine(GpuPanel, hardware[index].Name, bold: true, top: index == 0 ? 0 : 8);
                AddInfoLine(GpuPanel, $"Driver version: {hardware[index].DriverVersion ?? "unknown"}");
            }

            AddInfoLine(GpuPanel, "Expected video decoding: GPU hardware, when the GPU supports the codec", top: 8);
        }

        HevcPanel.Children.Clear();
        if (info.HevcPackages.Count == 0)
        {
            AddInfoLine(HevcPanel, "Not installed - HEVC (H.265) playback may fail", warning: true);
        }

        foreach (var package in info.HevcPackages)
        {
            AddInfoLine(HevcPanel, package.Name, bold: true);
            AddInfoLine(HevcPanel, $"Version {package.Version}");
        }
    }

    private static void AddInfoLine(Panel panel, string text, bool bold = false, bool warning = false, double top = 0)
    {
        panel.Children.Add(new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            FontSize = bold ? 14 : 12,
            FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = warning ? Brushes.Gold : bold ? Brushes.White : (Brush)new BrushConverter().ConvertFrom("#CBD5E1")!,
            Margin = new Thickness(0, top, 0, 0)
        });
    }

    /// <summary>Process exit code: 0 when a stress run had no failures; 1 otherwise.</summary>
    public int ExitCode { get; private set; }

    public string? StressLogPath { get; private set; }

    private async void OnOpen(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Open a test video",
            Filter = "Video files|" + string.Join(";", MediaLibrary.VideoExtensions.Select(ext => "*" + ext)) +
                     "|All files|*.*"
        };
        if (dialog.ShowDialog(this) == true)
        {
            await OpenVideoAsync(dialog.FileName);
        }
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (_stress is null && e.Data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } paths)
        {
            await OpenVideoAsync(paths[0]);
        }
    }

    private async Task OpenVideoAsync(string path)
    {
        if (_opening || _closing)
        {
            return;
        }

        _opening = true;
        OpenButton.IsEnabled = false;
        SetControls(false);
        _ready = false;
        _ended = false;
        _info = null;
        _fps.Reset(_clock.Elapsed);
        VideoImage.Source = null;
        EmptyMessage.Text = "Open or drop a local test video";
        EmptyMessage.Visibility = Visibility.Visible;
        FileNameText.Text = path;
        VideoDetails.Text = "Opening...";
        FpsOverlay.Text = "Source: -- FPS   |   App-rendered: 0.0 FPS";
        TimeText.Text = "00:00 / 00:00";
        _updatingSeek = true;
        SeekSlider.Value = 0;
        _updatingSeek = false;
        SetStatus("Opening video...");

        try
        {
            var previous = _playback;
            _playback = null;
            if (previous is not null)
            {
                await previous.DisposeAsync();
            }

            if (_closing)
            {
                return;
            }

            var playback = new VideoPlayback(Dispatcher);
            _playback = playback;
            playback.Volume = VolumeSlider.Value;
            playback.IsLooping = LoopCheckBox.IsChecked == true;
            playback.Opened += info =>
            {
                if (!ReferenceEquals(_playback, playback) || _closing)
                {
                    return;
                }

                _info = info;
                _ready = true;
                VideoDetails.Text = $"{info.Codec}  |  {info.Width} x {info.Height}";
                SetControls(true);
                _fps.Reset(_clock.Elapsed);
                _pacing.Start(_clock.Elapsed);
                _pacingFramesSeen = 0;
                _positionAtLastFrame = playback.Position;
                _seekStep = 0;
                _seekPending = false;
                _seekPaused = false;
                _seekRecoveriesMs.Clear();
                _resumeRecoveryMs = -1;
                _seekNextAt = _clock.Elapsed + SeekPlan.FirstActionAfter;
                playback.Play();
                _filePlayTime.Restart();
                SetStatus("Playing. Source FPS is nominal metadata; app-rendered FPS uses a rolling 2-second window.");
            };
            playback.FrameRendered += () =>
            {
                if (ReferenceEquals(_playback, playback) && _ready && !_closing)
                {
                    VideoImage.Source = playback.Image;
                    EmptyMessage.Visibility = Visibility.Collapsed;
                    if (playback.State == MediaPlaybackState.Playing)
                    {
                        _fps.RecordFrame(_clock.Elapsed);
                        var position = playback.Position;
                        _pacing.RecordFrame(_clock.Elapsed, position);
                        _fileFrames++;
                        CheckSeekRecovered(position);
                    }
                }
            };
            playback.Failed += message =>
            {
                if (ReferenceEquals(_playback, playback) && !_closing)
                {
                    ShowFailure(message);
                    CompleteStressFile(message);
                }
            };
            playback.Ended += () =>
            {
                if (ReferenceEquals(_playback, playback) && !_closing)
                {
                    _ended = true;
                    _fps.Reset(_clock.Elapsed);
                    SetStatus("Playback ended. Press Play to replay.");
                    CompleteStressFile(null);
                }
            };
            await playback.OpenAsync(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                                          or COMException or ArgumentException or InvalidOperationException)
        {
            if (!_closing)
            {
                var message = $"Could not open video: {exception.Message} (0x{exception.HResult:X8})";
                ShowFailure(message);
                CompleteStressFile(message);
            }
        }
        finally
        {
            _opening = false;
            OpenButton.IsEnabled = !_closing && _stress is null;
        }
    }

    private void StartStress()
    {
        var files = MediaLibrary.FindVideos(_mediaFolder);
        _stress = new StressRun(files, _options.Loop, StressRun.CreateLogPath());
        _stressElapsed.Restart();
        StressLogPath = _stress.LogPath;
        _refreshHz = FramePacing.PrimaryDisplayRefreshHz();
        _stress.Log($"Display refresh: {_refreshHz:0.##} Hz. Freeze check: fail when no frame arrives for " +
                    $"{StressFreezeTimeout.TotalSeconds:0.#} s while playback advances.");
        if (_options.Seek)
        {
            _stress.Log("Seek stress: per file, after " +
                        $"{SeekPlan.FirstActionAfter.TotalSeconds:0} s: " +
                        string.Join(", ", SeekPlan.Actions.Select(a => a.Label)) +
                        $"; each must show a new frame within {SeekPlan.RecoveryTimeout.TotalSeconds:0} s.");
        }
        if (_options.LoopDuration is TimeSpan duration)
        {
            _stress.Log($"Loop duration: {duration.TotalMinutes:0.###} minutes ({duration.TotalSeconds:0.###} seconds).");
        }
        foreach (var warning in _options.Warnings)
        {
            _stress.Log("WARNING  " + warning);
        }

        OpenButton.IsEnabled = false;
        LoopCheckBox.IsChecked = false;
        LoopCheckBox.IsEnabled = false;

        if (files.Count == 0)
        {
            EndStress($"No video files were found in '{_mediaFolder}'.", completed: false);
            ExitCode = 1;
            Close();
            return;
        }

        AdvanceStress();
    }

    private async void AdvanceStress()
    {
        // A failure can be reported while the previous file is still opening.
        while (_opening)
        {
            await Task.Delay(50);
        }

        if (_stress is null || _closing)
        {
            return;
        }

        if (TryEndTimedStress())
        {
            return;
        }

        var next = _stress.MoveNext();
        if (next is null)
        {
            EndStress("Every media file played once.", completed: true);
            Close();
            return;
        }

        _stressFileDone = false;
        _fileFrames = 0;
        _filePlayTime.Reset();
        _stressFileStartedAt = _clock.Elapsed;
        var open = OpenVideoAsync(next);
        FileNameText.Text = $"[Stress pass {_stress.Pass} | file {_stress.FileNumber}/{_stress.FileCount}]  {next}";
        await open;
    }

    private void CompleteStressFile(string? failure)
    {
        if (_stress is null || _stressFileDone)
        {
            return;
        }

        _stressFileDone = true;
        _filePlayTime.Stop();
        if (failure is null && _fileFrames == 0)
        {
            failure = "No video frames were rendered.";
        }

        if (failure is null)
        {
            var seconds = _filePlayTime.Elapsed.TotalSeconds;
            _stress.RecordPass(_filePlayTime.Elapsed, _info?.SourceFps, seconds > 0 ? _fileFrames / seconds : 0,
                _pacing.Summarize(_info?.SourceFps, _refreshHz), _options.Seek ? SeekSummary() : null);
        }
        else
        {
            _stress.RecordFailure(failure);
        }

        AdvanceStress();
    }

    private void EndStress(string reason, bool completed)
    {
        if (_stress is null)
        {
            return;
        }

        var stress = _stress;
        _stress = null;
        _stressElapsed.Stop();
        stress.Finish(reason);
        stress.Dispose();
        ExitCode = stress.TotalFailed == 0 && (completed || stress.Loop) ? 0 : 1;
        OpenButton.IsEnabled = !_closing && !_opening;
        LoopCheckBox.IsEnabled = true;
        StopButton.IsEnabled = _ready;
        SetStatus($"Stress run ended: {reason} Passed: {stress.TotalPassed}, failed: {stress.TotalFailed}. " +
                  $"Log: {stress.LogPath}", stress.TotalFailed > 0);
    }

    private void OnTimerTick()
    {
        if (TryEndTimedStress())
        {
            return;
        }

        if (_stress is not null && !_stressFileDone && !_ready && !_opening &&
            _clock.Elapsed - _stressFileStartedAt > StressOpenTimeout)
        {
            var message = $"Timed out after {StressOpenTimeout.TotalSeconds:0} seconds waiting for the video to open.";
            ShowFailure(message);
            CompleteStressFile(message);
        }

        CheckStressFreeze();
        RunSeekPlan();
        UpdateTelemetry();
    }

    private string SeekSummary() => string.Create(System.Globalization.CultureInfo.InvariantCulture,
        $"seek-steps {_seekStep}/{SeekPlan.Actions.Count}  " +
        $"seek-recovery-max {(_seekRecoveriesMs.Count > 0 ? _seekRecoveriesMs.Max() : 0):0}ms  " +
        $"resume-recovery {(_resumeRecoveryMs >= 0 ? _resumeRecoveryMs.ToString("0", System.Globalization.CultureInfo.InvariantCulture) : "--")}ms");

    // -Seek: performs the next planned user action, and fails the file when one doesn't show a new frame in time.
    private void RunSeekPlan()
    {
        if (!_options.Seek || _stress is null || _stressFileDone || !_ready || _ended || _playback is not { } playback)
        {
            return;
        }

        var now = _clock.Elapsed;
        if (_seekPending)
        {
            if (now - _seekActionAt > SeekPlan.RecoveryTimeout)
            {
                var action = SeekPlan.Actions[_seekStep];
                var message = $"{action.Label} ({_seekTarget:hh\\:mm\\:ss\\.f}): no new frame within " +
                              $"{SeekPlan.RecoveryTimeout.TotalSeconds:0} s.";
                ShowFailure(message);
                CompleteStressFile(message);
            }

            return;
        }

        if (_seekStep >= SeekPlan.Actions.Count || now < _seekNextAt || !playback.CanSeek ||
            playback.Duration <= TimeSpan.Zero)
        {
            return;
        }

        var next = SeekPlan.Actions[_seekStep];
        _pacing.Break();
        _seekActionAt = now;
        switch (next.Kind)
        {
            case SeekPlan.ActionKind.Seek:
                _seekTarget = SeekPlan.Target(playback.Duration, next.Fraction);
                _seekFrom = playback.Position;
                _filePlayTime.Stop();
                _positionAtLastFrame = _seekTarget;
                _seekPending = true;
                playback.Position = _seekTarget;
                break;
            case SeekPlan.ActionKind.Pause:
                _seekTarget = playback.Position;
                _filePlayTime.Stop();
                _seekPaused = true;
                playback.Pause();
                _stress.Log($"SEEK  {Path.GetFileName(_stress.CurrentFile)}  {next.Label} at {_seekTarget:hh\\:mm\\:ss\\.f}");
                _seekNextAt = SeekPlan.NextActionAt(next, now);
                _seekStep++;
                break;
            case SeekPlan.ActionKind.Resume:
                _seekTarget = playback.Position;
                _seekPaused = false;
                _positionAtLastFrame = _seekTarget;
                _seekPending = true;
                playback.Play();
                break;
        }
    }

    private void CheckSeekRecovered(TimeSpan position)
    {
        if (!_seekPending || _stress is null)
        {
            return;
        }

        var action = SeekPlan.Actions[_seekStep];
        // A frame queued before the seek can still arrive: ignore frames still at the pre-seek position. (The new
        // position can land well before the target on formats that seek to the previous keyframe, such as MPEG-TS.)
        if (action.Kind == SeekPlan.ActionKind.Seek &&
            (position - _seekFrom).Duration() < TimeSpan.FromSeconds(0.5) &&
            (position - _seekTarget).Duration() > TimeSpan.FromSeconds(0.5))
        {
            return;
        }

        var now = _clock.Elapsed;
        var ms = (now - _seekActionAt).TotalMilliseconds;
        if (action.Kind == SeekPlan.ActionKind.Resume)
        {
            _resumeRecoveryMs = ms;
        }
        else
        {
            _seekRecoveriesMs.Add(ms);
        }

        _stress.Log($"SEEK  {Path.GetFileName(_stress.CurrentFile)}  {action.Label} to {_seekTarget:hh\\:mm\\:ss\\.f}  " +
                    $"first frame after {ms:0} ms");
        _seekPending = false;
        _filePlayTime.Start();
        _seekNextAt = SeekPlan.NextActionAt(action, now);
        _seekStep++;
    }

    // Catches video that stops updating while playback carries on, such as a frozen picture after resume
    // or a first frame held while audio plays.
    private void CheckStressFreeze()
    {
        if (_stress is null || _stressFileDone || !_ready || _ended || _seekPending || _seekPaused ||
            _playback is not { State: MediaPlaybackState.Playing } playback)
        {
            return;
        }

        var position = playback.Position;
        if (_pacing.FrameCount != _pacingFramesSeen)
        {
            _pacingFramesSeen = _pacing.FrameCount;
            _positionAtLastFrame = position;
            return;
        }

        var stalled = _clock.Elapsed - _pacing.LastActivity;
        var advanced = position - _positionAtLastFrame;
        if (stalled > StressFreezeTimeout && advanced > StressFreezeMinAdvance)
        {
            var what = _pacing.FrameCount == 0 ? "no first frame" : "no new frame";
            var message = $"Video froze: {what} for {stalled.TotalSeconds:0.0} s while playback advanced " +
                          $"{advanced.TotalSeconds:0.0} s (position {position:hh\\:mm\\:ss\\.f}).";
            ShowFailure(message);
            CompleteStressFile(message);
        }
    }

    private bool TryEndTimedStress()
    {
        if (_stress is null || _options.LoopDuration is not TimeSpan duration || _stressElapsed.Elapsed < duration)
        {
            return false;
        }

        EndStress($"Loop duration reached ({duration.TotalMinutes:0.###} minutes).", completed: true);
        Close();
        return true;
    }

    private void OnPlay(object sender, RoutedEventArgs e)
    {
        if (_ready && _playback is not null)
        {
            if (_ended && _playback.CanSeek)
            {
                _playback.Position = TimeSpan.Zero;
            }

            _ended = false;
            _fps.Reset(_clock.Elapsed);
            _playback.Play();
            _filePlayTime.Start();
            SetStatus("Playing.");
        }
    }

    private void OnPause(object sender, RoutedEventArgs e)
    {
        if (_ready && _playback is not null)
        {
            _playback.Pause();
            _filePlayTime.Stop();
            _fps.Reset(_clock.Elapsed);
            SetStatus(_stress is null ? "Paused." : "Stress run paused. Press Play to resume or Stop to end it.");
            UpdateTelemetry();
        }
    }

    private void OnStop(object sender, RoutedEventArgs e)
    {
        var stoppingStress = _stress is not null;
        EndStress("Stopped by user.", completed: false);
        if (_ready && _playback is not null)
        {
            _playback.Pause();
            if (_playback.CanSeek)
            {
                _playback.Position = TimeSpan.Zero;
            }

            _ended = false;
            _fps.Reset(_clock.Elapsed);
            if (!stoppingStress)
            {
                SetStatus("Stopped.");
            }

            UpdateTelemetry();
        }
    }

    private void OnSeekStarted(object sender, MouseButtonEventArgs e) => _seeking = true;

    private void OnSeekFinished(object sender, MouseButtonEventArgs e)
    {
        _seeking = false;
        Seek();
    }

    private void OnSeekValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_seeking && !_updatingSeek && _ready)
        {
            Seek();
        }
    }

    private void Seek()
    {
        if (_ready && _playback is { CanSeek: true })
        {
            _playback.Position = TimeSpan.FromSeconds(SeekSlider.Value);
            _ended = false;
            _fps.Reset(_clock.Elapsed);
        }
    }

    private void OnVolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_playback is not null)
        {
            _playback.Volume = e.NewValue;
        }
    }

    private void OnLoopChanged(object sender, RoutedEventArgs e)
    {
        if (_playback is not null)
        {
            _playback.IsLooping = LoopCheckBox.IsChecked == true;
        }
    }

    private void UpdateTelemetry()
    {
        if (_closing)
        {
            return;
        }

        var source = _info?.SourceFps is double sourceFps ? sourceFps.ToString("0.###") : "--";
        var playing = _ready && !_ended && _playback?.State == MediaPlaybackState.Playing;
        var rendered = playing ? _fps.GetFramesPerSecond(_clock.Elapsed) : 0;
        FpsOverlay.Text = $"Source: {source} FPS   |   App-rendered: {rendered:0.0} FPS";

        if (_ready && _playback is not null)
        {
            var duration = _playback.Duration;
            var position = _playback.Position;
            TimeText.Text = $"{FormatTime(position)} / {FormatTime(duration)}";
            if (!_seeking)
            {
                _updatingSeek = true;
                SeekSlider.Maximum = Math.Max(1, duration.TotalSeconds);
                SeekSlider.Value = Math.Clamp(position.TotalSeconds, 0, SeekSlider.Maximum);
                _updatingSeek = false;
            }

            SeekSlider.IsEnabled = _playback.CanSeek && duration > TimeSpan.Zero;
        }
    }

    private static string FormatTime(TimeSpan time) =>
        time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss") : time.ToString(@"mm\:ss");

    private void SetControls(bool enabled)
    {
        PlayButton.IsEnabled = enabled;
        PauseButton.IsEnabled = enabled;
        StopButton.IsEnabled = enabled || _stress is not null;
        SeekSlider.IsEnabled = enabled;
    }

    private void ShowFailure(string message)
    {
        _ready = false;
        _playback?.Pause();
        _fps.Reset(_clock.Elapsed);
        SetControls(false);
        VideoImage.Source = null;
        EmptyMessage.Text = "Playback failed - see details below";
        EmptyMessage.Visibility = Visibility.Visible;
        VideoDetails.Text = "Playback failed";
        SetStatus(message, true);
        UpdateTelemetry();
        Trace.TraceError(message);
    }

    private void SetStatus(string message, bool error = false)
    {
        StatusText.Text = message;
        StatusText.Foreground = error ? Brushes.Salmon : Brushes.LightGray;
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_closed)
        {
            return;
        }

        e.Cancel = true;
        if (_closing)
        {
            return;
        }

        _closing = true;
        _timer.Stop();
        IsEnabled = false;
        EndStress("Application closed.", completed: false);
        if (_playback is not null)
        {
            await _playback.DisposeAsync();
        }

        _closed = true;
        _ = Dispatcher.BeginInvoke(Close);
    }
}
