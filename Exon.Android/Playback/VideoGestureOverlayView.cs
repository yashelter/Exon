using System;
using Android.Content;
using Android.OS;
using Android.Views;
using Android.Widget;
using Exon.Android.UI.Obsidian;

namespace Exon.Android.Playback;

/// <summary>
/// Full-bleed transparent gesture surface for the Obsidian cinema video player:
/// - Single tap: toggle controls (instant in center or when locked; 260ms disambiguated on sides)
/// - Double tap &amp; rapid multi-tap left/right: -10s / +10s seek
/// - Long press (380ms): temporary 2.0x playback boost until finger release
/// - Vertical drag left/right (with 44dp top/bottom system edge guard): brightness / volume
/// - Pinch-to-zoom: switch between Fit and Zoom/Fill
/// </summary>
public sealed class VideoGestureOverlayView : FrameLayout
{
    private const long LongPressDelayMs = 380L;
    private const long DoubleTapWindowMs = 260L;
    private const long SeekStreakWindowMs = 650L;

    private enum DragMode { None, Brightness, Volume }

    private readonly int _touchSlop;
    private readonly int _edgeGuardPx;
    private readonly Handler _handler = new(Looper.MainLooper!);
    private readonly Action _longPressAction;
    private readonly Action _singleTapAction;
    private readonly ScaleGestureDetector _scaleDetector;

    private float _downX;
    private float _downY;
    private float _lastY;
    private bool _movedPastSlop;
    private bool _ignoreVerticalEdge;
    private bool _isSpeedBoostActive;
    private bool _isScaling;
    private bool _pinchHandled;
    private float _pinchScaleAccum = 1f;
    private DragMode _dragMode = DragMode.None;

    private long _lastTapMs;
    private int _pendingTapSide;
    private int _streakSide;
    private bool _inSeekStreak;

    public Func<int>? BottomInset { get; set; }
    public bool IsLocked { get; set; }

    public event Action? SingleTap;
    public event Action<int>? DoubleTapSeekRequested;
    public event Action<bool>? SpeedBoostHoldChanged;
    public event Action<float>? BrightnessDragDelta;
    public event Action<float>? VolumeDragDelta;
    public event Action? VerticalGestureEnded;
    public event Action<bool>? PinchZoomRequested;

    public VideoGestureOverlayView(Context context) : base(context)
    {
        _touchSlop = ViewConfiguration.Get(context)?.ScaledTouchSlop ?? ObsidianUiFactory.Dp(context, 8);
        _edgeGuardPx = ObsidianUiFactory.Dp(context, 44);
        Clickable = true;

        _longPressAction = () =>
        {
            if (IsLocked || _movedPastSlop || _isScaling || _dragMode != DragMode.None)
                return;

            _isSpeedBoostActive = true;
            _pendingTapSide = 0;
            _inSeekStreak = false;
            _handler.RemoveCallbacks(_singleTapAction!);
            PerformHapticFeedback(FeedbackConstants.LongPress);
            SpeedBoostHoldChanged?.Invoke(true);
        };

        _singleTapAction = () =>
        {
            _pendingTapSide = 0;
            _inSeekStreak = false;
            SingleTap?.Invoke();
        };

        _scaleDetector = new ScaleGestureDetector(context, new PinchListener(this));
    }

    public override bool OnTouchEvent(MotionEvent? e)
    {
        if (e is null)
            return false;

        if (!IsLocked)
            _scaleDetector.OnTouchEvent(e);

        if (_scaleDetector.IsInProgress || e.PointerCount > 1)
        {
            CancelLongPressAndPendingTap();
            if (!_isScaling)
            {
                _isScaling = true;
                EndActiveSpeedBoostOrDrag();
            }
            return true;
        }

        switch (e.ActionMasked)
        {
            case MotionEventActions.Down:
                _downX = e.GetX();
                _downY = _lastY = e.GetY();
                _movedPastSlop = false;
                _isScaling = false;
                _pinchHandled = false;
                _pinchScaleAccum = 1f;
                _dragMode = DragMode.None;
                _ignoreVerticalEdge = _downY < _edgeGuardPx || _downY > Math.Max(_edgeGuardPx, Height - Math.Max(_edgeGuardPx, BottomInset?.Invoke() ?? 0));

                _handler.RemoveCallbacks(_longPressAction);
                if (!IsLocked)
                {
                    _handler.PostDelayed(_longPressAction, LongPressDelayMs);
                }
                return true;

            case MotionEventActions.Move:
                if (_isScaling)
                    return true;

                float dx = e.GetX() - _downX;
                float dy = e.GetY() - _downY;
                if (!_movedPastSlop && (MathF.Abs(dx) > _touchSlop || MathF.Abs(dy) > _touchSlop))
                {
                    _movedPastSlop = true;
                    if (IsLocked)
                    {
                        SingleTap?.Invoke();
                    }
                    _handler.RemoveCallbacks(_longPressAction);
                }

                if (_isSpeedBoostActive || IsLocked)
                    return true;

                if (_dragMode == DragMode.None &&
                    !_ignoreVerticalEdge &&
                    MathF.Abs(dy) > _touchSlop &&
                    MathF.Abs(dy) > MathF.Abs(dx) * 1.25f)
                {
                    _dragMode = _downX < Width * 0.5f ? DragMode.Brightness : DragMode.Volume;
                    _lastY = e.GetY();
                    Parent?.RequestDisallowInterceptTouchEvent(true);
                    return true;
                }

                if (_dragMode != DragMode.None)
                {
                    float stepY = e.GetY() - _lastY;
                    _lastY = e.GetY();
                    float usableHeight = MathF.Max(ObsidianUiFactory.Dp(Context, 120), Height * 0.65f);
                    float normDelta = -stepY / usableHeight;
                    if (_dragMode == DragMode.Brightness)
                        BrightnessDragDelta?.Invoke(normDelta);
                    else
                        VolumeDragDelta?.Invoke(normDelta);
                }
                return true;

            case MotionEventActions.Up:
                _handler.RemoveCallbacks(_longPressAction);
                Parent?.RequestDisallowInterceptTouchEvent(false);

                if (_isSpeedBoostActive)
                {
                    _isSpeedBoostActive = false;
                    SpeedBoostHoldChanged?.Invoke(false);
                    return true;
                }

                if (_dragMode != DragMode.None)
                {
                    _dragMode = DragMode.None;
                    VerticalGestureEnded?.Invoke();
                    return true;
                }

                if (_isScaling)
                {
                    _isScaling = false;
                    return true;
                }

                if (!_movedPastSlop)
                {
                    HandleTap(e.GetX(), e.EventTime);
                }
                return true;

            case MotionEventActions.Cancel:
                _handler.RemoveCallbacks(_longPressAction);
                Parent?.RequestDisallowInterceptTouchEvent(false);
                _isScaling = false;
                EndActiveSpeedBoostOrDrag();
                return true;
        }

        return base.OnTouchEvent(e);
    }

    protected override void OnDetachedFromWindow()
    {
        CancelLongPressAndPendingTap();
        EndActiveSpeedBoostOrDrag();
        base.OnDetachedFromWindow();
    }

    private void HandleTap(float x, long eventTimeMs)
    {
        if (IsLocked)
        {
            _pendingTapSide = 0;
            _inSeekStreak = false;
            _handler.RemoveCallbacks(_singleTapAction);
            SingleTap?.Invoke();
            return;
        }

        int w = Math.Max(1, Width);
        float normX = x / w;
        int side = normX < 0.38f ? -1 : (normX > 0.62f ? +1 : 0);
        if (side == 0)
        {
            _pendingTapSide = 0;
            _inSeekStreak = false;
            _handler.RemoveCallbacks(_singleTapAction);
            SingleTap?.Invoke();
            return;
        }

        if (_inSeekStreak && _streakSide == side && (eventTimeMs - _lastTapMs) <= SeekStreakWindowMs)
        {
            _handler.RemoveCallbacks(_singleTapAction);
            _lastTapMs = eventTimeMs;
            DoubleTapSeekRequested?.Invoke(side > 0 ? +10 : -10);
            return;
        }

        if (_pendingTapSide == side && (eventTimeMs - _lastTapMs) <= DoubleTapWindowMs)
        {
            _handler.RemoveCallbacks(_singleTapAction);
            _pendingTapSide = 0;
            _inSeekStreak = true;
            _streakSide = side;
            _lastTapMs = eventTimeMs;
            DoubleTapSeekRequested?.Invoke(side > 0 ? +10 : -10);
            return;
        }

        _inSeekStreak = false;
        _pendingTapSide = side;
        _lastTapMs = eventTimeMs;
        _handler.RemoveCallbacks(_singleTapAction);
        _handler.PostDelayed(_singleTapAction, DoubleTapWindowMs);
    }

    private void CancelLongPressAndPendingTap()
    {
        _handler.RemoveCallbacks(_longPressAction);
        _handler.RemoveCallbacks(_singleTapAction);
        _pendingTapSide = 0;
    }

    private void EndActiveSpeedBoostOrDrag()
    {
        if (_isSpeedBoostActive)
        {
            _isSpeedBoostActive = false;
            SpeedBoostHoldChanged?.Invoke(false);
        }

        if (_dragMode != DragMode.None)
        {
            _dragMode = DragMode.None;
            VerticalGestureEnded?.Invoke();
        }
    }

    private sealed class PinchListener(VideoGestureOverlayView owner) : ScaleGestureDetector.SimpleOnScaleGestureListener
    {
        public override bool OnScaleBegin(ScaleGestureDetector detector)
        {
            owner._pinchScaleAccum = 1f;
            owner._pinchHandled = false;
            return !owner.IsLocked;
        }

        public override bool OnScale(ScaleGestureDetector detector)
        {
            if (owner.IsLocked || owner._pinchHandled)
                return false;

            owner._pinchScaleAccum *= detector.ScaleFactor;
            if (owner._pinchScaleAccum > 1.14f)
            {
                owner._pinchHandled = true;
                owner.PinchZoomRequested?.Invoke(true);
            }
            else if (owner._pinchScaleAccum < 0.88f)
            {
                owner._pinchHandled = true;
                owner.PinchZoomRequested?.Invoke(false);
            }
            return true;
        }
    }
}
