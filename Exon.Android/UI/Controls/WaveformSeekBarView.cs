using System;
using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Views;
using Exon.Core.Domain;

namespace Exon.Android.UI.Controls;

/// <summary>
/// Ultra-low-power native Canvas waveform seekbar (80 crisp Symfonium-style visual bars from 160-byte profile).
/// - Automatically expands dynamic contrast on both legacy -42 dBFS profiles (no re-indexing required!)
///   and new presence-weighted linear profiles so song cycles (intro / verse / drop / breakdown) stand out clearly.
/// - Zero allocations in OnDraw; adaptive refresh rate (~5-7 Hz only when visible and playing, 0 Hz when hidden/screen-off).
/// </summary>
public sealed class WaveformSeekBarView : View
{
    private const int VisualBarCount = 128;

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
            Color = Color.ParseColor("#2B394D")
        };
        _unplayedPaint.SetStyle(Paint.Style.Fill);

        _playedPaint = new Paint(PaintFlags.AntiAlias)
        {
            Color = Color.ParseColor("#38BDF8")
        };
        _playedPaint.SetStyle(Paint.Style.Fill);

        _cursorPaint = new Paint(PaintFlags.AntiAlias)
        {
            Color = Color.ParseColor("#FFFFFF"),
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
        if (peaks is null || peaks.Length == 0)
        {
            SetDefaultPlaceholderBars();
            Invalidate();
            return;
        }

        // 1. Peak-preserving downsample (160 raw bytes -> 80 expressive visual bars)
        Span<float> raw = stackalloc float[VisualBarCount];
        for (int i = 0; i < VisualBarCount; i++)
        {
            int start = i * peaks.Length / VisualBarCount;
            int end = Math.Max(start + 1, (i + 1) * peaks.Length / VisualBarCount);
            float sum = 0f;
            float maxV = 0f;
            int count = 0;
            for (int j = start; j < end && j < peaks.Length; j++)
            {
                float v = peaks[j] / 255f;
                sum += v;
                if (v > maxV) maxV = v;
                count++;
            }
            float avg = count > 0 ? sum / count : 0f;
            raw[i] = (maxV * 0.58f) + (avg * 0.42f);
        }

        // 2. Analyze active (non-silent) distribution to auto-detect legacy -42 dBFS log profiles
        Span<float> active = stackalloc float[VisualBarCount];
        int activeCount = 0;
        for (int i = 0; i < VisualBarCount; i++)
        {
            if (raw[i] > 0.06f)
                active[activeCount++] = raw[i];
        }

        if (activeCount < 4)
        {
            for (int i = 0; i < VisualBarCount; i++)
                _normalizedBars[i] = Math.Clamp(raw[i], 0.08f, 1.0f);
            Invalidate();
            return;
        }

        var activeSlice = active[..activeCount];
        activeSlice.Sort();
        float rawP15 = activeSlice[(int)(activeCount * 0.15f)];
        float rawP96 = activeSlice[Math.Min(activeCount - 1, (int)(activeCount * 0.96f))];

        // Legacy -42 dBFS profiles bunch almost all music in [0.60..1.00]:
        // invert the -42 dB log curve back into linear amplitude so verse/chorus cycles immediately pop!
        bool looksLegacyLogCompressed = rawP15 > 0.52f && (rawP96 - rawP15) < 0.38f;

        Span<float> energy = stackalloc float[VisualBarCount];
        int energyActiveCount = 0;
        for (int i = 0; i < VisualBarCount; i++)
        {
            float v = raw[i];
            if (v <= 0.05f)
            {
                energy[i] = 0f;
                continue;
            }

            if (looksLegacyLogCompressed)
            {
                // Reverse old quantizer: mapped = (v - 8/255) / (247/255), db = -42 + mapped * 42
                float mapped = Math.Clamp((v - 0.0314f) / 0.9686f, 0f, 1f);
                float db = -42f + (mapped * 42f);
                energy[i] = MathF.Pow(10f, db / 20f);
            }
            else
            {
                energy[i] = v;
            }

            if (energy[i] > 0.01f)
                active[energyActiveCount++] = energy[i];
        }

        if (energyActiveCount < 4)
        {
            for (int i = 0; i < VisualBarCount; i++)
                _normalizedBars[i] = Math.Clamp(energy[i], 0.08f, 1.0f);
            Invalidate();
            return;
        }

        // 3. Adaptive per-track contrast stretch [floor .. p96] + perceptual gamma (1.35)
        var eSlice = active[..energyActiveCount];
        eSlice.Sort();
        float eP10 = eSlice[(int)(energyActiveCount * 0.10f)];
        float eP96 = MathF.Max(eSlice[Math.Min(energyActiveCount - 1, (int)(energyActiveCount * 0.96f))], 1e-4f);

        float floor = MathF.Min(eP10 * 0.72f, eP96 * 0.45f);
        float range = MathF.Max(eP96 - floor, eP96 * 0.25f);

        for (int i = 0; i < VisualBarCount; i++)
        {
            if (energy[i] <= 0.005f)
            {
                _normalizedBars[i] = 0.07f;
                continue;
            }

            float norm = Math.Clamp((energy[i] - floor) / range, 0f, 1f);
            float contrasted = MathF.Pow(norm, 1.35f);
            _normalizedBars[i] = Math.Clamp(0.08f + (contrasted * 0.92f), 0.07f, 1.0f);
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

        float step = (float)w / VisualBarCount;
        float barWidth = Math.Max(1.6f, step * 0.58f);
        float cornerRadius = barWidth * 0.5f;

        float progressFraction = _isScrubbing
            ? _scrubFraction
            : Math.Clamp((float)_positionMs / _durationMs, 0f, 1f);
        float splitX = leftStart + (w * progressFraction);

        for (int i = 0; i < VisualBarCount; i++)
        {
            float x = leftStart + (i * step) + ((step - barWidth) * 0.5f);
            float right = x + barWidth;
            float halfH = Math.Max(cornerRadius, (_normalizedBars[i] * maxBarHeight) * 0.5f);
            float top = centerY - halfH;
            float bottom = centerY + halfH;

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

    private void SetDefaultPlaceholderBars()
    {
        for (int i = 0; i < VisualBarCount; i++)
        {
            float t = (float)i / VisualBarCount;
            float wave = 0.22f + 0.32f * MathF.Sin(t * MathF.PI) + 0.16f * MathF.Sin(i * 0.45f) + 0.08f * MathF.Cos(i * 1.15f);
            _normalizedBars[i] = Math.Clamp(wave, 0.10f, 0.78f);
        }
    }
}
