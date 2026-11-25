using System;
using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Exon.Core.Domain;

namespace Exon.Android.UI.Controls;

/// <summary>
/// Ultra-low-power native Canvas waveform seekbar (160 bars).
/// Zero allocations in OnDraw; adaptive refresh rate (~5-7 Hz only when visible and playing, 0 Hz when hidden/screen-off).
/// </summary>
public sealed class WaveformSeekBarView : View
{
    private const int BarCount = TrackAudioProfile.WaveformBarCount;

    private readonly Paint _unplayedPaint;
    private readonly Paint _playedPaint;
    private readonly Paint _cursorPaint;
    private readonly float[] _normalizedBars = new float[BarCount];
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

    public WaveformSeekBarView(Context context) : base(context)
    {
        float density = context.Resources?.DisplayMetrics?.Density ?? 2.75f;

        _unplayedPaint = new Paint(PaintFlags.AntiAlias)
        {
            Color = Color.ParseColor("#334155")
        };
        _unplayedPaint.SetStyle(Paint.Style.Fill);

        _playedPaint = new Paint(PaintFlags.AntiAlias)
        {
            Color = Color.ParseColor("#38BDF8")
        };
        _playedPaint.SetStyle(Paint.Style.Fill);

        _cursorPaint = new Paint(PaintFlags.AntiAlias)
        {
            Color = Color.ParseColor("#F8FAFC"),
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
        if (peaks is null || peaks.Length == 0)
        {
            SetDefaultPlaceholderBars();
        }
        else
        {
            for (int i = 0; i < BarCount; i++)
            {
                int srcIdx = i * peaks.Length / BarCount;
                float norm = Math.Clamp(peaks[srcIdx] / 255f, 0.08f, 1.0f);
                _normalizedBars[i] = norm;
            }
        }

        Invalidate();
    }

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
        float centerY = PaddingTop + (h * 0.5f);
        float maxBarHeight = h * 0.88f;

        float step = (float)w / BarCount;
        float barWidth = Math.Max(1.5f, step * 0.64f);
        float cornerRadius = barWidth * 0.5f;

        float progressFraction = _isScrubbing
            ? _scrubFraction
            : Math.Clamp((float)_positionMs / _durationMs, 0f, 1f);
        float splitX = leftStart + (w * progressFraction);

        // 1. Draw unplayed portion (clipped to right of splitX)
        int saveUnplayed = canvas.Save();
        canvas.ClipRect(splitX, PaddingTop, leftStart + w, PaddingTop + h);
        DrawBars(canvas, leftStart, centerY, maxBarHeight, step, barWidth, cornerRadius, _unplayedPaint);
        canvas.RestoreToCount(saveUnplayed);

        // 2. Draw played portion (clipped to left of splitX)
        int savePlayed = canvas.Save();
        canvas.ClipRect(leftStart, PaddingTop, splitX, PaddingTop + h);
        DrawBars(canvas, leftStart, centerY, maxBarHeight, step, barWidth, cornerRadius, _playedPaint);
        canvas.RestoreToCount(savePlayed);

        // 3. Draw crisp playhead indicator line
        canvas.DrawLine(splitX, PaddingTop + (h * 0.06f), splitX, PaddingTop + (h * 0.94f), _cursorPaint);
    }

    private void DrawBars(
        Canvas canvas,
        float leftStart,
        float centerY,
        float maxBarHeight,
        float step,
        float barWidth,
        float cornerRadius,
        Paint paint)
    {
        for (int i = 0; i < BarCount; i++)
        {
            float x = leftStart + (i * step) + ((step - barWidth) * 0.5f);
            float halfH = Math.Max(cornerRadius, (_normalizedBars[i] * maxBarHeight) * 0.5f);
            canvas.DrawRoundRect(x, centerY - halfH, x + barWidth, centerY + halfH, cornerRadius, cornerRadius, paint);
        }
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
                Invalidate();
                return true;

            case MotionEventActions.Move:
                _scrubFraction = frac;
                ScrubPreviewChanged?.Invoke(previewMs, true);
                Invalidate();
                return true;

            case MotionEventActions.Up:
                Parent?.RequestDisallowInterceptTouchEvent(false);
                _isScrubbing = false;
                _positionMs = previewMs;
                ScrubPreviewChanged?.Invoke(previewMs, false);
                UserSeekRequested?.Invoke(previewMs);
                Invalidate();
                UpdateSchedule();
                return true;

            case MotionEventActions.Cancel:
                Parent?.RequestDisallowInterceptTouchEvent(false);
                _isScrubbing = false;
                ScrubPreviewChanged?.Invoke(_positionMs, false);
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

    private void SetDefaultPlaceholderBars()
    {
        for (int i = 0; i < BarCount; i++)
        {
            float wave = 0.22f + 0.14f * MathF.Sin(i * 0.22f) + 0.08f * MathF.Cos(i * 0.57f);
            _normalizedBars[i] = Math.Clamp(wave, 0.10f, 0.55f);
        }
    }
}
