using Exon.Android.UI.Obsidian;
using System;
using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Exon.Core.Domain;

namespace Exon.Android.UI.Controls;

public sealed class WaveformSeekBarView : View
{
    private const int VisualBarCount = TrackAudioProfile.WaveformBarCount;
    private const float MORPH_MS = 220f;
    private readonly float[] _previous = new float[VisualBarCount];
    private readonly Paint _lens = new(PaintFlags.AntiAlias) { Color = Color.White };
    private long _changedAt;

    private readonly Paint _unplayedPaint;
    private readonly Paint _playedPaint;
    private readonly Paint _cursorPaint;
    private readonly float[] _normalizedBars = new float[VisualBarCount];
    private readonly Handler _uiHandler = new(Looper.MainLooper!);
    private readonly Action _tickAction;

    private Func<(long PositionMs, long DurationMs, bool IsPlaying)>? _playbackPositionProvider;
    private long _durationMs = 1;
    private long _positionMs;
    private bool _isPlaying;
    private bool _isScrubbing;
    private float _scrubFraction;
    private bool _isHostActive = true;

    public event Action<long>? UserSeekRequested;
    public event Action<long, bool>? ScrubPreviewChanged;
    public event Action<long, float, bool>? ScrubFractionChanged;

    public WaveformSeekBarView(Context context) : base(context)
    {
        float density = context.Resources?.DisplayMetrics?.Density ?? 2.75f;

        _unplayedPaint = new Paint(PaintFlags.AntiAlias)
        {
            Color = ObsidianColors.WaveformIdle
        };
        _unplayedPaint.SetStyle(Paint.Style.Fill);

        _playedPaint = new Paint(PaintFlags.AntiAlias)
        {
            Color = ObsidianColors.AccentNavidrome
        };
        _playedPaint.SetStyle(Paint.Style.Fill);

        _cursorPaint = new Paint(PaintFlags.AntiAlias)
        {
            Color = ObsidianColors.White,
            StrokeWidth = Math.Max(2f, 2f * density)
        };
        _cursorPaint.SetStyle(Paint.Style.Stroke);

        SetDefaultPlaceholderBars();
        _tickAction = OnAdaptiveTick;
        Clickable = true;
    }

    public void SetAccentColor(Color accentColor)
    {
        _playedPaint.Color = accentColor;
        Invalidate();
    }

    public void SetUnplayedColor(Color unplayedColor)
    {
        _unplayedPaint.Color = unplayedColor;
        Invalidate();
    }

    public void BindPositionProvider(Func<(long PositionMs, long DurationMs, bool IsPlaying)> provider)
    {
        _playbackPositionProvider = provider;
        UpdateSchedule();
    }

    public void SetHostActive(bool isActive)
    {
        if (_isHostActive == isActive)
            return;

        _isHostActive = isActive;
        UpdateSchedule();
    }

    public void SetWaveform(byte[]? peaks)
    {
        float progress = MorphProgress();
        bool changed = false;
        for (int i = 0; i < VisualBarCount; i++)
        {
            float value = peaks is { Length: > 0 } ? peaks[i * peaks.Length / VisualBarCount] / 255f : 0.06f;
            if (value != _normalizedBars[i])
            {
                changed = true;
            }
        }
        if (!changed)
        {
            return;
        }
        for (int i = 0; i < VisualBarCount; i++)
        {
            _previous[i] += (_normalizedBars[i] - _previous[i]) * progress;
            _normalizedBars[i] = peaks is { Length: > 0 } ? peaks[i * peaks.Length / VisualBarCount] / 255f : 0.06f;
        }
        _changedAt = SystemClock.UptimeMillis();
        Invalidate();
    }

    private float MorphProgress() => Math.Min(1f, (SystemClock.UptimeMillis() - _changedAt) / MORPH_MS);

    public void SetProgressState(long positionMs, long durationMs, bool isPlaying)
    {
        _durationMs = Math.Max(1L, durationMs);
        if (!_isScrubbing)
        {
            _positionMs = Math.Clamp(positionMs, 0L, _durationMs);
        }
        _isPlaying = isPlaying;
        Invalidate();
        UpdateSchedule();
    }

    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);

        int w = Width - PaddingLeft - PaddingRight;
        int h = Height - PaddingTop - PaddingBottom;
        if (w <= 0 || h <= 0)
            return;

        float leftStart = PaddingLeft;
        float morph = MorphProgress();
        if (morph < 1f && _isHostActive)
        {
            PostInvalidateOnAnimation();
        }
        float centerY = PaddingTop + (h * 0.64f);
        float maxBarHeight = h * 0.88f;

        float step = (float)w / VisualBarCount;
        float barWidth = Math.Max(1f, step * 0.64f);
        float cornerRadius = barWidth * 0.5f;

        float progressFraction = _isScrubbing
            ? _scrubFraction
            : Math.Clamp((float)_positionMs / _durationMs, 0f, 1f);
        float splitX = leftStart + (w * progressFraction);

        for (int i = 0; i < VisualBarCount; i++)
        {
            float x = leftStart + (i * step) + ((step - barWidth) * 0.5f);
            float right = x + barWidth;
            float lens = _isScrubbing ? Math.Max(0f, 1f - Math.Abs(i + 0.5f - progressFraction * VisualBarCount) / 3.5f) : 0f;
            float amplitude = _previous[i] + (_normalizedBars[i] - _previous[i]) * morph;
            float height = Math.Max(barWidth, amplitude * maxBarHeight * (1f + 0.15f * lens));
            float top = centerY - height * 0.64f;
            float bottom = centerY + height * 0.36f;

            if (right <= splitX)
            {
                canvas.DrawRoundRect(x, top, right, bottom, cornerRadius, cornerRadius, _playedPaint);
            }
            else if (x >= splitX)
            {
                canvas.DrawRoundRect(x, top, right, bottom, cornerRadius, cornerRadius, _unplayedPaint);
            }
            else
            {
                int savePlayed = canvas.Save();
                canvas.ClipRect(x, top, splitX, bottom);
                canvas.DrawRoundRect(x, top, right, bottom, cornerRadius, cornerRadius, _playedPaint);
                canvas.RestoreToCount(savePlayed);

                int saveUnplayed = canvas.Save();
                canvas.ClipRect(splitX, top, right, bottom);
                canvas.DrawRoundRect(x, top, right, bottom, cornerRadius, cornerRadius, _unplayedPaint);
                canvas.RestoreToCount(saveUnplayed);
            }
            if (lens > 0f)
            {
                _lens.Alpha = (int)(lens * 235);
                canvas.DrawRoundRect(x, top, right, bottom, cornerRadius, cornerRadius, _lens);
            }
        }

        // Draw crisp playhead indicator line
        canvas.DrawLine(splitX, PaddingTop + (h * 0.06f), splitX, PaddingTop + (h * 0.94f), _cursorPaint);
    }

    public override bool OnTouchEvent(MotionEvent? e)
    {
        if (e is null)
            return false;

        int usableWidth = Math.Max(1, Width - PaddingLeft - PaddingRight);
        float frac = Math.Clamp((e.GetX() - PaddingLeft) / usableWidth, 0f, 1f);
        long previewMs = (long)(frac * _durationMs);

        switch (e.ActionMasked)
        {
            case MotionEventActions.Down:
                Parent?.RequestDisallowInterceptTouchEvent(true);
                _isScrubbing = true;
                _scrubFraction = frac;
                ScrubPreviewChanged?.Invoke(previewMs, true);
                ScrubFractionChanged?.Invoke(previewMs, frac, true);
                Invalidate();
                return true;

            case MotionEventActions.Move:
                _scrubFraction = frac;
                ScrubPreviewChanged?.Invoke(previewMs, true);
                ScrubFractionChanged?.Invoke(previewMs, frac, true);
                Invalidate();
                return true;

            case MotionEventActions.Up:
                Parent?.RequestDisallowInterceptTouchEvent(false);
                _isScrubbing = false;
                _positionMs = previewMs;
                ScrubPreviewChanged?.Invoke(previewMs, false);
                ScrubFractionChanged?.Invoke(previewMs, frac, false);
                UserSeekRequested?.Invoke(previewMs);
                Invalidate();
                UpdateSchedule();
                return true;

            case MotionEventActions.Cancel:
                Parent?.RequestDisallowInterceptTouchEvent(false);
                _isScrubbing = false;
                ScrubPreviewChanged?.Invoke(_positionMs, false);
                ScrubFractionChanged?.Invoke(_positionMs, Math.Clamp((float)_positionMs / _durationMs, 0f, 1f), false);
                Invalidate();
                UpdateSchedule();
                return true;
        }

        return base.OnTouchEvent(e);
    }

    protected override void OnWindowVisibilityChanged(ViewStates visibility)
    {
        base.OnWindowVisibilityChanged(visibility);
        UpdateSchedule();
    }

    protected override void OnVisibilityChanged(View changedView, ViewStates visibility)
    {
        base.OnVisibilityChanged(changedView, visibility);
        UpdateSchedule();
    }

    protected override void OnDetachedFromWindow()
    {
        _uiHandler.RemoveCallbacks(_tickAction);
        base.OnDetachedFromWindow();
    }

    private void OnAdaptiveTick()
    {
        if (!ShouldTick())
            return;

        if (_playbackPositionProvider is not null)
        {
            var (pos, dur, playing) = _playbackPositionProvider();
            _durationMs = Math.Max(1L, dur);
            _isPlaying = playing;
            if (!_isScrubbing)
                _positionMs = Math.Clamp(pos, 0L, _durationMs);
            Invalidate();
        }

        if (ShouldTick())
        {
            // Redraw only when playhead moves by ~0.5 pixel (bounded to 140..900 ms)
            long pixelStepMs = _durationMs / Math.Max(240L, Width * 2L);
            long nextDelay = Math.Clamp(pixelStepMs, 140L, 900L);
            _uiHandler.PostDelayed(_tickAction, nextDelay);
        }
    }

    private bool ShouldTick()
        => _isHostActive
           && _isPlaying
           && !_isScrubbing
           && WindowVisibility == ViewStates.Visible
           && Visibility == ViewStates.Visible
           && IsShown;

    private void UpdateSchedule()
    {
        _uiHandler.RemoveCallbacks(_tickAction);
        if (ShouldTick())
        {
            _uiHandler.PostDelayed(_tickAction, 150L);
        }
    }

    private void SetDefaultPlaceholderBars() => Array.Fill(_normalizedBars, 0.06f);
}
