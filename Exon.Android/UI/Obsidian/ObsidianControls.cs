using System;
using System.Collections.Generic;
using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Util;
using Android.Views;
using Android.Widget;
using Exon.Core.Domain;

namespace Exon.Android.UI.Obsidian;

public static partial class ObsidianColors
{
    public static Color Blend(Color from, Color to, float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return Color.Rgb((int)(from.R + (to.R - from.R) * t),
            (int)(from.G + (to.G - from.G) * t), (int)(from.B + (to.B - from.B) * t));
    }

    public static readonly Color BgCanvas = Color.ParseColor("#06090E");
    public static readonly Color BgSurface = Color.ParseColor("#0E141E");
    public static readonly Color BgElevated = Color.ParseColor("#131C29");
    public static readonly Color BgChip = Color.ParseColor("#101722");
    public static readonly Color BorderSubtle = Color.ParseColor("#18FFFFFF");
    public static readonly Color TextPrimary = Color.ParseColor("#F8FAFC");
    public static readonly Color TextMuted = Color.ParseColor("#94A3B8");
    public static readonly Color TextDim = Color.ParseColor("#64748B");
    public static readonly Color AccentNavidrome = Color.ParseColor("#38BDF8");
    public static readonly Color AccentYouTube = Color.ParseColor("#34D399");
    public static readonly Color HeartRose = Color.ParseColor("#FF4D6D");
    public static readonly Color OfflineGreenBg = Color.ParseColor("#1F34D399");
    public static readonly Color OfflineGreenText = Color.ParseColor("#6EE7B7");

    public static Color ForSection(MediaSection section) => section switch
    {
        MediaSection.Navidrome => AccentNavidrome,
        MediaSection.YouTube => AccentYouTube,
        _ => AccentNavidrome
    };

    public static Color WithAlpha(Color c, int alpha)
        => Color.Argb(Math.Clamp(alpha, 0, 255), c.R, c.G, c.B);

    public static GradientDrawable RoundedRect(Color fill, float radiusPx, Color? stroke = null, int strokeWidthPx = 0)
    {
        var d = new GradientDrawable();
        d.SetShape(ShapeType.Rectangle);
        d.SetCornerRadius(radiusPx);
        d.SetColor(fill);
        if (stroke.HasValue && strokeWidthPx > 0)
            d.SetStroke(strokeWidthPx, stroke.Value);
        return d;
    }

    public static GradientDrawable TopRoundedRect(Color fill, float topRadiusPx)
    {
        var d = new GradientDrawable();
        d.SetShape(ShapeType.Rectangle);
        d.SetColor(fill);
        d.SetCornerRadii(new[] { topRadiusPx, topRadiusPx, topRadiusPx, topRadiusPx, 0f, 0f, 0f, 0f });
        return d;
    }

    public static GradientDrawable Circle(Color fill, Color? stroke = null, int strokeWidthPx = 0)
    {
        var d = new GradientDrawable();
        d.SetShape(ShapeType.Oval);
        d.SetColor(fill);
        if (stroke.HasValue && strokeWidthPx > 0)
            d.SetStroke(strokeWidthPx, stroke.Value);
        return d;
    }
}

/// <summary>
/// Sliding pill tab strip that tracks continuous ViewPager/pager position 1:1
/// and supports both tap selection and horizontal finger scrubbing.
/// </summary>
public sealed class SlidingTabStripView : FrameLayout
{
    private readonly float _density;
    private readonly View _glider;
    private readonly LinearLayout _row;
    private readonly List<TextView> _labels = new();
    private float _position;
    private Color _accent = ObsidianColors.AccentNavidrome;
    private int _padPx;

    public event Action<int>? TabTapped;
    public event Action? DragScrubStarted;
    public event Action<float>? DragScrubDelta;
    public event Action<float>? DragScrubEnded;

    private float _downX;
    private float _lastX;
    private bool _isDragging;
    private VelocityTracker? _vt;

    public SlidingTabStripView(Context context) : base(context)
    {
        _density = context.Resources?.DisplayMetrics?.Density ?? 2.75f;
        _padPx = Dp(3);
        SetPadding(_padPx, _padPx, _padPx, _padPx);
        Background = ObsidianColors.RoundedRect(
            ObsidianColors.BgSurface,
            Dp(12),
            ObsidianColors.BorderSubtle,
            Math.Max(1, Dp(1)));

        _glider = new View(context);
        _glider.Background = ObsidianColors.RoundedRect(_accent, Dp(9));
        AddView(_glider, new LayoutParams(0, ViewGroup.LayoutParams.MatchParent));

        _row = new LinearLayout(context) { Orientation = Orientation.Horizontal };
        AddView(_row, new LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
    }

    public void SetTabs(IReadOnlyList<string> titles, int selectedIndex, Color accent)
    {
        _accent = accent;
        _glider.Background = ObsidianColors.RoundedRect(_accent, Dp(9));
        _row.RemoveAllViews();
        _labels.Clear();

        for (int i = 0; i < titles.Count; i++)
        {
            int captured = i;
            var tv = new TextView(Context)
            {
                Text = titles[i],
                TextSize = 11.8f,
                Gravity = GravityFlags.Center,
                Typeface = Typeface.DefaultBold
            };
            tv.SetSingleLine(true);
            tv.Click += (_, _) => TabTapped?.Invoke(captured);
            _labels.Add(tv);
            _row.AddView(tv, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.MatchParent, 1f));
        }

        SetScrollPosition(selectedIndex);
    }

    public void SetScrollPosition(float continuousPosition)
    {
        _position = continuousPosition;
        UpdateGliderGeometry();
    }

    protected override void OnLayout(bool changed, int left, int top, int right, int bottom)
    {
        base.OnLayout(changed, left, top, right, bottom);
        UpdateGliderGeometry();
    }

    private void UpdateGliderGeometry()
    {
        int count = _labels.Count;
        if (count == 0)
            return;

        int innerW = Width - PaddingLeft - PaddingRight;
        if (innerW <= 0)
            return;

        float slotW = (float)innerW / count;
        float clamped = Math.Clamp(_position, 0f, count - 1);

        if (_glider.LayoutParameters is LayoutParams lp && Math.Abs(lp.Width - (int)MathF.Round(slotW)) > 1)
        {
            lp.Width = (int)MathF.Round(slotW);
            _glider.LayoutParameters = lp;
        }

        _glider.TranslationX = clamped * slotW;

        int nearest = Math.Clamp((int)MathF.Round(clamped), 0, count - 1);
        for (int i = 0; i < count; i++)
        {
            _labels[i].SetTextColor(i == nearest ? ObsidianColors.BgCanvas : ObsidianColors.TextMuted);
        }
    }

    public override bool OnInterceptTouchEvent(MotionEvent? ev)
    {
        if (ev is null) return false;
        switch (ev.ActionMasked)
        {
            case MotionEventActions.Down:
                _downX = _lastX = ev.GetX();
                _isDragging = false;
                _vt?.Recycle();
                _vt = VelocityTracker.Obtain();
                _vt?.AddMovement(ev);
                return false;

            case MotionEventActions.Move:
                _vt?.AddMovement(ev);
                if (MathF.Abs(ev.GetX() - _downX) > Dp(10))
                {
                    _isDragging = true;
                    _lastX = ev.GetX();
                    DragScrubStarted?.Invoke();
                    return true;
                }
                return false;

            case MotionEventActions.Up:
            case MotionEventActions.Cancel:
                _vt?.Recycle();
                _vt = null;
                _isDragging = false;
                return false;
        }
        return false;
    }

    protected override void OnDetachedFromWindow()
    {
        _vt?.Recycle();
        _vt = null;
        base.OnDetachedFromWindow();
    }

    public override bool OnTouchEvent(MotionEvent? e)
    {
        if (e is null) return false;
        _vt?.AddMovement(e);

        switch (e.ActionMasked)
        {
            case MotionEventActions.Move:
                if (_isDragging)
                {
                    float dx = e.GetX() - _lastX;
                    _lastX = e.GetX();
                    DragScrubDelta?.Invoke(dx);
                }
                return true;

            case MotionEventActions.Up:
            case MotionEventActions.Cancel:
                if (_isDragging)
                {
                    _vt?.ComputeCurrentVelocity(1000);
                    float vx = _vt?.XVelocity ?? 0f;
                    _isDragging = false;
                    DragScrubEnded?.Invoke(vx);
                }
                _vt?.Recycle();
                _vt = null;
                return true;
        }

        return base.OnTouchEvent(e);
    }

    private int Dp(float v) => ObsidianUiFactory.Dp(_density, v);
}

/// <summary>
/// 1:1 continuous horizontal Tab Pager supporting partial-swipe stopping,
/// interruptible damped spring settle, and rubber-band edge overscroll to switch sections.
/// Cooperates seamlessly with inner RecyclerView vertical scroll and ItemTouchHelper row swipes.
/// </summary>
public sealed class ObsidianTabPagerLayout : FrameLayout
{
    private readonly float _density;
    private readonly int _touchSlop;
    private readonly SpringFloat _pageSpring;
    private readonly List<View> _pages = new();

    private float _downX;
    private float _downY;
    private float _startPage;
    private bool _isDragging;
    private bool _blockInterceptForChild;
    private VelocityTracker? _vt;

    public int CurrentPage { get; private set; }
    public int PageCount => _pages.Count;
    public Func<MotionEvent, bool>? ShouldYieldHorizontalToChild { get; set; }

    public event Action<float>? PageScrolled;
    public event Action<int>? PageSettled;
    public event Action<int>? EdgeSectionShiftRequested; // -1 = previous section, +1 = next section

    public ObsidianTabPagerLayout(Context context, SpringDriver driver) : base(context)
    {
        _density = context.Resources?.DisplayMetrics?.Density ?? 2.75f;
        _touchSlop = ViewConfiguration.Get(context)?.ScaledTouchSlop ?? Dp(8);
        _pageSpring = driver.Create(0f, stiffness: 320f, damping: 28f, OnSpringValue);
        SetClipChildren(true);
    }

    public void SetPages(IReadOnlyList<View> pages, int initialPage)
    {
        RemoveAllViews();
        _pages.Clear();

        foreach (var p in pages)
        {
            if (p.Parent is ViewGroup oldParent)
                oldParent.RemoveView(p);
            _pages.Add(p);
            AddView(p, new LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
        }

        CurrentPage = Math.Clamp(initialPage, 0, Math.Max(0, _pages.Count - 1));
        _pageSpring.SetImmediate(CurrentPage);
        ApplyPageTranslations(CurrentPage);
    }

    public void AnimateToPage(int pageIndex, float velocityPagesPerSec = 0f)
    {
        if (_pages.Count == 0) return;
        CurrentPage = Math.Clamp(pageIndex, 0, _pages.Count - 1);
        _pageSpring.AnimateTo(CurrentPage, velocityPagesPerSec, () => PageSettled?.Invoke(CurrentPage));
    }

    public void JumpToPageImmediate(int pageIndex)
    {
        if (_pages.Count == 0) return;
        CurrentPage = Math.Clamp(pageIndex, 0, _pages.Count - 1);
        _pageSpring.SetImmediate(CurrentPage);
    }

    public void BeginExternalScrub()
    {
        _pageSpring.BeginDrag();
    }

    public void ApplyExternalScrubPixelDelta(float dxPx)
    {
        if (_pages.Count == 0 || Width <= 0) return;
        float maxPage = _pages.Count - 1;
        float cur = _pageSpring.Value;
        float delta = -(dxPx / Width);
        if ((cur <= 0f && delta < 0f) || (cur >= maxPage && delta > 0f))
        {
            delta *= 0.45f;
        }
        float next = cur + delta;
        _pageSpring.DragTo(Math.Clamp(next, -0.45f, maxPage + 0.45f));
    }

    public void FinishExternalScrub(float vxPxPerSec)
    {
        FinishDragWithVelocity(vxPxPerSec);
    }

    protected override void OnLayout(bool changed, int left, int top, int right, int bottom)
    {
        base.OnLayout(changed, left, top, right, bottom);
        ApplyPageTranslations(_pageSpring.Value);
    }

    public override bool OnInterceptTouchEvent(MotionEvent? ev)
    {
        if (ev is null || _pages.Count <= 1) return false;

        switch (ev.ActionMasked)
        {
            case MotionEventActions.Down:
                _downX = ev.GetX();
                _downY = ev.GetY();
                _isDragging = false;
                _blockInterceptForChild = ShouldYieldHorizontalToChild?.Invoke(ev) == true;
                _startPage = _pageSpring.Value;
                _vt?.Recycle();
                _vt = VelocityTracker.Obtain();
                _vt?.AddMovement(ev);
                return false;

            case MotionEventActions.Move:
                if (_blockInterceptForChild)
                    return false;

                _vt?.AddMovement(ev);
                float dx = ev.GetX() - _downX;
                float dy = ev.GetY() - _downY;
                if (MathF.Abs(dy) > _touchSlop && MathF.Abs(dy) > MathF.Abs(dx) * 1.15f)
                {
                    // Vertical scroll won -> lock out horizontal paging until next finger down
                    _blockInterceptForChild = true;
                    return false;
                }
                if (MathF.Abs(dx) > _touchSlop && MathF.Abs(dx) > MathF.Abs(dy) * 1.15f)
                {
                    _isDragging = true;
                    _downX = ev.GetX();
                    _startPage = _pageSpring.Value;
                    _pageSpring.BeginDrag();
                    Parent?.RequestDisallowInterceptTouchEvent(true);
                    return true;
                }
                return false;

            case MotionEventActions.Up:
            case MotionEventActions.Cancel:
                _vt?.Recycle();
                _vt = null;
                _isDragging = false;
                return false;
        }

        return false;
    }

    public override bool OnTouchEvent(MotionEvent? e)
    {
        if (e is null || _pages.Count <= 1) return false;
        _vt?.AddMovement(e);

        switch (e.ActionMasked)
        {
            case MotionEventActions.Move:
                if (!_isDragging)
                {
                    _isDragging = true;
                    _downX = e.GetX();
                    _startPage = _pageSpring.Value;
                    _pageSpring.BeginDrag();
                }

                int w = Math.Max(1, Width);
                float dx = e.GetX() - _downX;
                float maxPage = _pages.Count - 1;
                float raw = _startPage - (dx / w);
                // Rubber-band edge overscroll before section shift
                if (raw < 0f) raw *= 0.42f;
                else if (raw > maxPage) raw = maxPage + (raw - maxPage) * 0.42f;
                _pageSpring.DragTo(Math.Clamp(raw, -0.45f, maxPage + 0.45f));
                return true;

            case MotionEventActions.Up:
            case MotionEventActions.Cancel:
                _vt?.ComputeCurrentVelocity(1000);
                float vx = _vt?.XVelocity ?? 0f;
                _vt?.Recycle();
                _vt = null;
                _isDragging = false;
                Parent?.RequestDisallowInterceptTouchEvent(false);
                FinishDragWithVelocity(vx);
                return true;
        }

        return base.OnTouchEvent(e);
    }

    protected override void OnDetachedFromWindow()
    {
        _vt?.Recycle();
        _vt = null;
        base.OnDetachedFromWindow();
    }

    private void FinishDragWithVelocity(float vxPxPerSec)
    {
        if (_pages.Count == 0) return;
        int w = Math.Max(1, Width);
        float maxPage = _pages.Count - 1;
        float pos = _pageSpring.Value;

        if (pos < -0.22f)
        {
            _pageSpring.AnimateTo(0f);
            EdgeSectionShiftRequested?.Invoke(-1);
            return;
        }
        if (pos > maxPage + 0.22f)
        {
            _pageSpring.AnimateTo(maxPage);
            EdgeSectionShiftRequested?.Invoke(+1);
            return;
        }

        int target = (int)MathF.Round(pos);
        float velThreshold = 420f * _density;
        if (vxPxPerSec < -velThreshold)
            target = Math.Min((int)maxPage, (int)MathF.Ceiling(pos));
        else if (vxPxPerSec > velThreshold)
            target = Math.Max(0, (int)MathF.Floor(pos));

        AnimateToPage(target, -vxPxPerSec / w);
    }

    private void OnSpringValue(float val)
    {
        ApplyPageTranslations(val);
        PageScrolled?.Invoke(val);
    }

    private void ApplyPageTranslations(float pos)
    {
        int w = Width;
        if (w <= 0) return;
        for (int i = 0; i < _pages.Count; i++)
        {
            float tx = (i - pos) * w;
            _pages[i].TranslationX = tx;
            // Keep adjacent pages visible during partial swipe; hide far offscreen pages for GPU savings
            bool near = MathF.Abs(i - pos) < 1.35f;
            _pages[i].Visibility = near ? ViewStates.Visible : ViewStates.Invisible;
        }
    }

    private int Dp(float v) => ObsidianUiFactory.Dp(_density, v);
}

/// <summary>
/// Obsidian Studio 3-Tab Bottom Navigation Bar (Navidrome | YouTube | Настройки)
/// with 1:1 gliding luminous pill indicator, error indicator dot on Settings, and horizontal scrub support.
/// </summary>
public sealed class ObsidianBottomNavBar : FrameLayout
{
    public const int TabNavidrome = 0;
    public const int TabYouTube = 1;
    public const int TabSettings = 2;

    private static readonly Color AccentSettings = ObsidianColors.TextSecondary;

    private readonly float _density;
    private readonly SpringFloat _gliderSpring;
    private readonly View _glider;
    private readonly GradientDrawable _gliderDrawable;
    private readonly ImageView[] _icons = new ImageView[3];
    private readonly TextView[] _labels = new TextView[3];
    private readonly View _settingsErrorDot;
    private int _activeTab;
    private int _lastPreviewTab = -1;

    private float _downRawX;
    private float _startPos;
    private bool _scrubbing;

    public event Action<int>? TabSelected;

    public ObsidianBottomNavBar(Context context, SpringDriver driver) : base(context)
    {
        _density = context.Resources?.DisplayMetrics?.Density ?? 2.75f;
        _gliderSpring = driver.Create(0f, stiffness: 340f, damping: 29f, _ => UpdateGliderPosition());

        _glider = new View(context);
        _gliderDrawable = ObsidianColors.RoundedRect(
            ObsidianColors.WithAlpha(ObsidianColors.AccentNavidrome, 54),
            Dp(14));
        _glider.Background = _gliderDrawable;
        AddView(_glider, new LayoutParams(Dp(56), Dp(28)) { TopMargin = Dp(4) });

        var row = new LinearLayout(context) { Orientation = Orientation.Horizontal };
        (int idx, int iconRes, string title)[] items =
        {
            (TabNavidrome, Resource.Drawable.ic_cloud, "Navidrome"),
            (TabYouTube, Resource.Drawable.ic_youtube, "YouTube"),
            (TabSettings, Resource.Drawable.ic_settings, "Настройки")
        };

        View? errDot = null;
        for (int i = 0; i < 3; i++)
        {
            var item = items[i];
            var col = new LinearLayout(context)
            {
                Orientation = Orientation.Vertical,
                Clickable = true,
                Focusable = true,
                ContentDescription = item.title,
                Background = ObsidianUiFactory.WithRipple(null)
            };
            col.SetGravity(GravityFlags.CenterHorizontal);
            col.SetPadding(0, Dp(4), 0, Dp(4));

            var iconHost = new FrameLayout(context);
            var iv = new ImageView(context);
            iv.SetImageResource(item.iconRes);
            iv.SetScaleType(ImageView.ScaleType.FitCenter);
            iconHost.AddView(iv, new LayoutParams(Dp(20), Dp(20), GravityFlags.Center));

            if (item.idx == TabSettings)
            {
                errDot = new View(context)
                {
                    Background = ObsidianColors.Circle(ObsidianColors.HeartRose),
                    Visibility = ViewStates.Gone
                };
                iconHost.AddView(errDot, new LayoutParams(Dp(7), Dp(7), GravityFlags.Top | GravityFlags.End)
                {
                    TopMargin = Dp(3),
                    RightMargin = Dp(12)
                });
            }

            var tv = new TextView(context)
            {
                Text = item.title,
                TextSize = 10.5f,
                Typeface = Typeface.DefaultBold,
                Gravity = GravityFlags.Center
            };
            tv.SetSingleLine(true);

            col.AddView(iconHost, new LinearLayout.LayoutParams(Dp(56), Dp(28)));
            col.AddView(tv, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { TopMargin = Dp(2) });
            col.Click += (_, _) => TabSelected?.Invoke(item.idx);

            _icons[i] = iv;
            _labels[i] = tv;
            row.AddView(col, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        }

        _settingsErrorDot = errDot!;
        AddView(row, new LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        SetActiveTab(TabNavidrome, animate: false);
    }

    public void SetHasErrorsBadge(bool hasErrors)
    {
        _settingsErrorDot.Visibility = hasErrors ? ViewStates.Visible : ViewStates.Gone;
    }

    public void SetActiveTab(int tabIndex, bool animate = true)
    {
        _activeTab = Math.Clamp(tabIndex, 0, 2);
        _lastPreviewTab = _activeTab;
        Color accent = AccentForTab(_activeTab);

        _gliderDrawable.SetColor(ObsidianColors.WithAlpha(accent, 52));
        for (int i = 0; i < 3; i++)
        {
            bool active = i == _activeTab;
            _icons[i].SetColorFilter(active ? accent : ObsidianColors.TextDim, PorterDuff.Mode.SrcIn);
            _labels[i].SetTextColor(active ? ObsidianColors.TextPrimary : ObsidianColors.TextDim);
        }

        if (animate)
            _gliderSpring.AnimateTo(_activeTab);
        else
            _gliderSpring.SetImmediate(_activeTab);
    }

    protected override void OnLayout(bool changed, int left, int top, int right, int bottom)
    {
        base.OnLayout(changed, left, top, right, bottom);
        UpdateGliderPosition();
    }

    private void UpdateGliderPosition()
    {
        if (Width <= 0) return;
        float colW = Width / 3f;
        for (int i = 0; i < _icons.Length; i++)
        {
            float weight = 1f - Math.Abs(i - _gliderSpring.Value);
            _icons[i].SetColorFilter(ObsidianColors.Blend(ObsidianColors.TextDim, AccentForTab(i), weight), PorterDuff.Mode.SrcIn);
            _labels[i].SetTextColor(ObsidianColors.Blend(ObsidianColors.TextDim, ObsidianColors.TextPrimary, weight));
        }
        float x = (_gliderSpring.Value * colW) + ((colW - Dp(56)) * 0.5f);
        _glider.TranslationX = x;
    }

    public override bool OnInterceptTouchEvent(MotionEvent? ev)
    {
        if (ev is null) return false;
        switch (ev.ActionMasked)
        {
            case MotionEventActions.Down:
                _downRawX = ev.RawX;
                _startPos = _gliderSpring.Value;
                _scrubbing = false;
                return false;
            case MotionEventActions.Move:
                if (MathF.Abs(ev.RawX - _downRawX) > Dp(12))
                {
                    _scrubbing = true;
                    _gliderSpring.BeginDrag();
                    return true;
                }
                return false;
        }
        return false;
    }

    public override bool OnTouchEvent(MotionEvent? e)
    {
        if (e is null) return false;
        switch (e.ActionMasked)
        {
            case MotionEventActions.Move:
                if (_scrubbing && Width > 0)
                {
                    float colW = Width / 3f;
                    float val = Math.Clamp(_startPos + (e.RawX - _downRawX) / colW, 0f, 2f);
                    _gliderSpring.DragTo(val);
                    int previewIdx = Math.Clamp((int)MathF.Round(val), 0, 2);
                    if (previewIdx != _lastPreviewTab)
                    {
                        _lastPreviewTab = previewIdx;
                        _gliderDrawable.SetColor(ObsidianColors.WithAlpha(AccentForTab(previewIdx), 52));
                    }
                }
                return true;

            case MotionEventActions.Up:
            case MotionEventActions.Cancel:
                if (_scrubbing)
                {
                    _scrubbing = false;
                    int chosen = Math.Clamp((int)MathF.Round(_gliderSpring.Value), 0, 2);
                    SetActiveTab(chosen, animate: true);
                    TabSelected?.Invoke(chosen);
                }
                return true;
        }
        return base.OnTouchEvent(e);
    }

    private static Color AccentForTab(int tab) => tab switch
    {
        TabNavidrome => ObsidianColors.AccentNavidrome,
        TabYouTube => ObsidianColors.AccentYouTube,
        _ => AccentSettings
    };

    private int Dp(float v) => ObsidianUiFactory.Dp(_density, v);
}

/// <summary>
/// Soft radial ambient glow behind the Full Player artwork that smoothly blends
/// into each track's cover-art accent color.
/// </summary>
public sealed class AmbientGlowView : View
{
    private Color _color = ObsidianColors.AccentNavidrome;
    private readonly Paint _paint = new(PaintFlags.AntiAlias);
    private RadialGradient? _shader;
    private int _lastW;
    private int _lastH;

    public AmbientGlowView(Context context) : base(context) { }

    private Color _from;
    private Color _target;
    private long _start;
    private const float FADE_MS = 380f;

    public void SetGlowColor(Color color)
    {
        if (_target == color)
        {
            return;
        }
        _from = _color;
        _target = color;
        _start = SystemClock.UptimeMillis();
        Invalidate();
    }

    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);
        if (Width <= 0 || Height <= 0) return;

        if (_color != _target && _start > 0)
        {
            float progress = Math.Min(1f, (SystemClock.UptimeMillis() - _start) / FADE_MS);
            _color = ObsidianColors.Blend(_from, _target, progress);
            _shader?.Dispose();
            _shader = null;
            if (progress < 1f)
            {
                PostInvalidateOnAnimation();
            }
        }
        if (_shader is null || _lastW != Width || _lastH != Height)
        {
            _lastW = Width;
            _lastH = Height;
            float cx = Width * 0.5f;
            float cy = Height * 0.28f;
            float radius = MathF.Max(Width, Height) * 0.65f;
            _shader = new RadialGradient(
                cx, cy, MathF.Max(1f, radius),
                new[]
                {
                    ObsidianColors.WithAlpha(_color, 118).ToArgb(),
                    ObsidianColors.WithAlpha(_color, 44).ToArgb(),
                    Color.Transparent.ToArgb()
                },
                new[] { 0f, 0.48f, 1f },
                Shader.TileMode.Clamp!);
            _paint.SetShader(_shader);
        }

        canvas.DrawRect(0, 0, Width, Height, _paint);
    }
}

/// <summary>
/// Ultra-low-power 3-bar equalizer indicator for the currently playing track row.
/// Stops ticking immediately when paused, invisible, or detached.
/// </summary>
public sealed class EqualizerBarsView : View
{
    private readonly Paint _paint = new(PaintFlags.AntiAlias);
    private readonly Handler _handler = new(Looper.MainLooper!);
    private readonly Action _tick;
    private float _phase;
    private bool _playing;

    public EqualizerBarsView(Context context) : base(context)
    {
        _paint.Color = ObsidianColors.AccentNavidrome;
        _paint.SetStyle(Paint.Style.Fill);
        _tick = OnTick;
    }

    public void Configure(Color color, bool isPlaying)
    {
        _paint.Color = color;
        _playing = isPlaying;
        UpdateSchedule();
        Invalidate();
    }

    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);
        int w = Width;
        int h = Height;
        if (w <= 0 || h <= 0) return;

        float barW = w / 5f;
        float gap = barW;
        float radius = barW * 0.5f;

        for (int i = 0; i < 3; i++)
        {
            float amp = _playing
                ? 0.28f + 0.68f * MathF.Abs(MathF.Sin(_phase + i * 1.15f))
                : 0.30f;
            float bh = MathF.Max(barW, h * amp);
            float x = i * (barW + gap);
            canvas.DrawRoundRect(x, h - bh, x + barW, h, radius, radius, _paint);
        }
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
        _handler.RemoveCallbacks(_tick);
        base.OnDetachedFromWindow();
    }

    private void OnTick()
    {
        if (!ShouldTick()) return;
        _phase += 0.36f;
        Invalidate();
        _handler.PostDelayed(_tick, 90L);
    }

    private bool ShouldTick()
        => _playing && Visibility == ViewStates.Visible && WindowVisibility == ViewStates.Visible && IsShown;

    private void UpdateSchedule()
    {
        _handler.RemoveCallbacks(_tick);
        if (ShouldTick())
            _handler.PostDelayed(_tick, 90L);
    }
}

/// <summary>
/// 1:1 Interactive 3-Card Artwork Carousel for the Full Player:
/// - Horizontal drag tracks prev / current / next album covers with scale, subtle tilt, and opacity
/// - Vertical drag down forwards seamlessly to the Full Player collapse sheet
/// - Double-tap triggers Play/Pause with center icon burst; Long-press toggles Favorite with heart burst
/// </summary>
public sealed class ArtworkCarouselView : FrameLayout
{
    private readonly float _density;
    private readonly int _touchSlop;
    private readonly SpringFloat _dragSpring;

    private readonly FrameLayout _prevCard;
    private readonly FrameLayout _currCard;
    private readonly FrameLayout _nextCard;
    private readonly FrameLayout _burstBadge;
    private readonly ImageView _burstIcon;

    public ImageView PrevCoverImage { get; }
    public ImageView CurrentCoverImage { get; }
    public ImageView NextCoverImage { get; }

    public event Action? SwipeNextRequested;
    public event Action? SwipePreviousRequested;
    public event Action? DoubleTapRequested;
    public event Action? LongPressRequested;
    public Func<bool>? CanSwipeNext { get; set; }
    public Func<bool>? CanSwipePrevious { get; set; }

    // Vertical sheet drag hooks using SCREEN-SPACE RawY (zero feedback jitter while sheet translates!)
    public Action? VerticalDragStarted;
    public Action<float>? VerticalDragTotalDelta;
    public Action<float>? VerticalDragEnded;

    private enum DragAxis { None, Horizontal, Vertical }
    private DragAxis _axis = DragAxis.None;
    private float _downRawX;
    private float _downRawY;
    private float _prevRawX;
    private float _prevRawY;
    private long _prevEventMs;
    private float _emaVx;
    private float _emaVy;
    private float _startDragVal;
    private long _lastTapTimeMs;
    private bool _longPressTriggered;
    private readonly Handler _handler = new(Looper.MainLooper!);
    private readonly Action _longPressAction;

    public ArtworkCarouselView(Context context, SpringDriver driver)
        : base(context)
    {
        _density = context.Resources?.DisplayMetrics?.Density ?? 2.75f;
        _touchSlop = ViewConfiguration.Get(context)?.ScaledTouchSlop ?? Dp(8);
        _dragSpring = driver.Create(0f, stiffness: 310f, damping: 28f, ApplyCardTransforms);
        SetClipChildren(false);
        SetClipToPadding(false);

        (_prevCard, PrevCoverImage) = CreateArtCard(context);
        (_currCard, CurrentCoverImage) = CreateArtCard(context);
        (_nextCard, NextCoverImage) = CreateArtCard(context);

        AddView(_prevCard, new LayoutParams(Dp(260), Dp(260), GravityFlags.Center));
        AddView(_nextCard, new LayoutParams(Dp(260), Dp(260), GravityFlags.Center));
        AddView(_currCard, new LayoutParams(Dp(260), Dp(260), GravityFlags.Center));

        // Center burst feedback badge (Play/Pause or Heart)
        _burstBadge = new FrameLayout(context) { Alpha = 0f, Visibility = ViewStates.Invisible };
        _burstBadge.Background = ObsidianColors.Circle(ObsidianColors.Burst);
        _burstIcon = new ImageView(context);
        _burstIcon.SetScaleType(ImageView.ScaleType.FitCenter);
        _burstBadge.AddView(_burstIcon, new LayoutParams(Dp(30), Dp(30), GravityFlags.Center));
        AddView(_burstBadge, new LayoutParams(Dp(72), Dp(72), GravityFlags.Center));

        _longPressAction = () =>
        {
            if (_axis == DragAxis.None)
            {
                _longPressTriggered = true;
                PerformHapticFeedback(FeedbackConstants.LongPress);
                LongPressRequested?.Invoke();
            }
        };

        Clickable = true;
    }

    private string? _previousId;
    private string? _currentId;
    private string? _nextId;

    public void SetTracks(string? previous, string? current, string? next)
    {
        _prevCard.Visibility = previous is null ? ViewStates.Invisible : ViewStates.Visible;
        _nextCard.Visibility = next is null ? ViewStates.Invisible : ViewStates.Visible;
        if (_currentId is not null && current is not null && _currentId != current)
        {
            bool forward = current == _nextId;
            if (forward || current == _previousId)
            {
                ImageView incoming = forward ? NextCoverImage : PrevCoverImage;
                ImageView outgoing = forward ? PrevCoverImage : NextCoverImage;
                outgoing.SetImageDrawable(CurrentCoverImage.Drawable);
                outgoing.Tag = CurrentCoverImage.Tag;
                CurrentCoverImage.SetImageDrawable(incoming.Drawable);
                CurrentCoverImage.Tag = incoming.Tag;
                AnimateTrackTransition(forward ? 1 : -1);
            }
        }
        _previousId = previous;
        _currentId = current;
        _nextId = next;
    }

    private void AnimateTrackTransition(int direction)
    {
        // direction: +1 = moved to next track, -1 = moved to prev track
        _dragSpring.SetImmediate(Math.Clamp(_dragSpring.Value + direction, -0.75f, 0.75f));
        _dragSpring.AnimateTo(0f);
    }

    public void ShowBurstFeedback(int drawableRes, Color tint)
    {
        ViewPropertyAnimator? prev = _burstBadge.Animate();
        prev?.SetListener(null);
        prev?.Cancel();

        _burstIcon.SetImageResource(drawableRes);
        _burstIcon.SetColorFilter(tint, PorterDuff.Mode.SrcIn);
        _burstBadge.Visibility = ViewStates.Visible;
        _burstBadge.Alpha = 0f;
        _burstBadge.ScaleX = 0.55f;
        _burstBadge.ScaleY = 0.55f;
        _burstBadge.Animate()!
            .Alpha(1f)
            .ScaleX(1.06f)
            .ScaleY(1.06f)
            .SetDuration(160)
            .WithEndAction(new Java.Lang.Runnable(() =>
            {
                _burstBadge.Animate()!
                    .Alpha(0f)
                    .ScaleX(1.22f)
                    .ScaleY(1.22f)
                    .SetDuration(280)
                    .Start();
            }))
            .Start();
    }

    protected override void OnDetachedFromWindow()
    {
        _handler.RemoveCallbacks(_longPressAction);
        ViewPropertyAnimator? anim = _burstBadge.Animate();
        anim?.SetListener(null);
        anim?.Cancel();
        base.OnDetachedFromWindow();
    }

    protected override void OnSizeChanged(int w, int h, int oldw, int oldh)
    {
        base.OnSizeChanged(w, h, oldw, oldh);
        UpdateCardSizes();
    }

    private void UpdateCardSizes()
    {
        if (Width <= 0 || Height <= 0) return;

        int maxSquare = Math.Clamp(Math.Min(Width - Dp(44), Height - Dp(12)), Dp(160), Dp(310));
        ResizeCard(_currCard, maxSquare, maxSquare);
        ResizeCard(_prevCard, maxSquare, maxSquare);
        ResizeCard(_nextCard, maxSquare, maxSquare);
        ApplyCardTransforms(_dragSpring.Value);
    }

    private static void ResizeCard(FrameLayout card, int w, int h)
    {
        if (card.LayoutParameters is LayoutParams lp && (lp.Width != w || lp.Height != h))
        {
            lp.Width = w;
            lp.Height = h;
            card.LayoutParameters = lp;
        }
    }

    private void ApplyCardTransforms(float dragNorm)
    {
        float spread = MathF.Max(Dp(240), Width * 0.82f);
        TransformCard(_prevCard, -1f + dragNorm, spread);
        TransformCard(_currCard, dragNorm, spread);
        TransformCard(_nextCard, +1f + dragNorm, spread);
    }

    private static void TransformCard(FrameLayout card, float offset, float spread)
    {
        float dist = MathF.Abs(offset);
        float scale = MathF.Max(0.84f, 1f - dist * 0.14f);
        float alpha = MathF.Max(0.22f, 1f - dist * 0.68f);
        card.TranslationX = offset * spread;
        card.ScaleX = scale;
        card.ScaleY = scale;
        card.Rotation = offset * 2.5f;
        card.Alpha = alpha;
    }

    public override bool OnTouchEvent(MotionEvent? e)
    {
        if (e is null) return false;
        long nowMs = e.EventTime;

        switch (e.ActionMasked)
        {
            case MotionEventActions.Down:
                _downRawX = _prevRawX = e.RawX;
                _downRawY = _prevRawY = e.RawY;
                _prevEventMs = nowMs;
                _emaVx = 0f;
                _emaVy = 0f;
                _axis = DragAxis.None;
                _longPressTriggered = false;
                _startDragVal = _dragSpring.Value;
                _handler.RemoveCallbacks(_longPressAction);
                _handler.PostDelayed(_longPressAction, 460L);
                Parent?.RequestDisallowInterceptTouchEvent(true);
                return true;

            case MotionEventActions.Move:
                long dtMs = nowMs - _prevEventMs;
                if (dtMs >= 2)
                {
                    float dtSec = Math.Clamp(dtMs / 1000f, 0.004f, 0.08f);
                    float instVx = (e.RawX - _prevRawX) / dtSec;
                    float instVy = (e.RawY - _prevRawY) / dtSec;
                    _emaVx = (_emaVx * 0.55f) + (instVx * 0.45f);
                    _emaVy = (_emaVy * 0.55f) + (instVy * 0.45f);
                    _prevRawX = e.RawX;
                    _prevRawY = e.RawY;
                    _prevEventMs = nowMs;
                }

                float dx = e.RawX - _downRawX;
                float dy = e.RawY - _downRawY;
                if (_axis == DragAxis.None && (MathF.Abs(dx) > _touchSlop || MathF.Abs(dy) > _touchSlop))
                {
                    _handler.RemoveCallbacks(_longPressAction);
                    if (MathF.Abs(dx) >= MathF.Abs(dy))
                    {
                        _axis = DragAxis.Horizontal;
                        _downRawX = e.RawX;
                        _startDragVal = _dragSpring.Value;
                        _dragSpring.BeginDrag();
                    }
                    else
                    {
                        _axis = DragAxis.Vertical;
                        _downRawY = e.RawY;
                        VerticalDragStarted?.Invoke();
                    }
                }

                if (_axis == DragAxis.Horizontal)
                {
                    float denom = MathF.Max(Dp(200), Width * 0.78f);
                    float norm = Math.Clamp(_startDragVal + (e.RawX - _downRawX) / denom, -1.08f, 1.08f);
                    if ((norm > 0 && _previousId is null) || (norm < 0 && _nextId is null))
                    {
                        norm *= 0.25f;
                    }
                    _dragSpring.DragTo(norm);
                }
                else if (_axis == DragAxis.Vertical)
                {
                    VerticalDragTotalDelta?.Invoke(e.RawY - _downRawY);
                }
                return true;

            case MotionEventActions.Up:
            case MotionEventActions.Cancel:
                _handler.RemoveCallbacks(_longPressAction);
                Parent?.RequestDisallowInterceptTouchEvent(false);

                if (_axis == DragAxis.Horizontal)
                {
                    float v = _dragSpring.Value;
                    float velThresh = 460f * _density;
                    if ((v < -0.32f || _emaVx < -velThresh) && (CanSwipeNext?.Invoke() ?? true))
                    {
                        SwipeNextRequested?.Invoke();
                        _dragSpring.AnimateTo(0f, _emaVx / MathF.Max(Dp(220), Width));
                    }
                    else if ((v > 0.32f || _emaVx > velThresh) && (CanSwipePrevious?.Invoke() ?? true))
                    {
                        SwipePreviousRequested?.Invoke();
                        _dragSpring.AnimateTo(0f, _emaVx / MathF.Max(Dp(220), Width));
                    }
                    else
                    {
                        _dragSpring.AnimateTo(0f, _emaVx / MathF.Max(Dp(220), Width));
                    }
                }
                else if (_axis == DragAxis.Vertical)
                {
                    VerticalDragEnded?.Invoke(_emaVy);
                }
                else if (!_longPressTriggered && e.ActionMasked == MotionEventActions.Up)
                {
                    long now = SystemClock.UptimeMillis();
                    if (now - _lastTapTimeMs < 300L)
                    {
                        _lastTapTimeMs = 0;
                        DoubleTapRequested?.Invoke();
                    }
                    else
                    {
                        _lastTapTimeMs = now;
                    }
                }

                _axis = DragAxis.None;
                return true;
        }

        return base.OnTouchEvent(e);
    }

    private (FrameLayout Card, ImageView Image) CreateArtCard(Context context)
    {
        var card = new FrameLayout(context)
        {
            Background = ObsidianColors.RoundedRect(
                ObsidianColors.BgElevated,
                Dp(22),
                ObsidianColors.BorderSubtle,
                Math.Max(1, Dp(1))),
            ClipToOutline = true,
            Elevation = Dp(10)
        };
        var iv = new ImageView(context);
        iv.SetScaleType(ImageView.ScaleType.CenterCrop);
        iv.SetBackgroundResource(Resource.Drawable.ic_music_note);
        card.AddView(iv, new LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
        return (card, iv);
    }

    private int Dp(float v) => ObsidianUiFactory.Dp(_density, v);
}

/// <summary>
/// Full Player sheet root container that intercepts downward drags anywhere on the sheet
/// using screen-absolute RawY coordinates and EMA velocity (eliminating moving-view jitter).
/// </summary>
public sealed class FullPlayerSheetContainer : FrameLayout
{
    private readonly int _touchSlop;
    private float _downRawX;
    private float _downRawY;
    private float _prevRawY;
    private long _prevTimeMs;
    private float _emaVy;
    private bool _dragging;

    public Func<MotionEvent, bool>? ShouldIgnoreTouch { get; set; }
    public Action? DragStarted;
    public Action<float>? DragTotalDeltaY;
    public Action<float>? DragEndedWithVelocityY;

    public FullPlayerSheetContainer(Context context) : base(context)
    {
        _touchSlop = ViewConfiguration.Get(context)?.ScaledTouchSlop ?? 24;
    }

    public override bool OnInterceptTouchEvent(MotionEvent? ev)
    {
        if (ev is null) return false;
        if (ShouldIgnoreTouch?.Invoke(ev) == true) return false;

        switch (ev.ActionMasked)
        {
            case MotionEventActions.Down:
                _downRawX = ev.RawX;
                _downRawY = _prevRawY = ev.RawY;
                _prevTimeMs = ev.EventTime;
                _emaVy = 0f;
                _dragging = false;
                return false;

            case MotionEventActions.Move:
                float dx = ev.RawX - _downRawX;
                float dy = ev.RawY - _downRawY;
                if (dy > _touchSlop && MathF.Abs(dy) > MathF.Abs(dx) * 1.15f)
                {
                    _dragging = true;
                    _downRawY = ev.RawY;
                    _prevRawY = ev.RawY;
                    _prevTimeMs = ev.EventTime;
                    DragStarted?.Invoke();
                    return true;
                }
                return false;
        }
        return false;
    }

    public override bool OnTouchEvent(MotionEvent? e)
    {
        if (e is null) return false;
        switch (e.ActionMasked)
        {
            case MotionEventActions.Down:
                _downRawX = e.RawX;
                _downRawY = _prevRawY = e.RawY;
                _prevTimeMs = e.EventTime;
                _emaVy = 0f;
                return true;

            case MotionEventActions.Move:
                long dtMs = e.EventTime - _prevTimeMs;
                if (dtMs >= 2)
                {
                    float dtSec = Math.Clamp(dtMs / 1000f, 0.004f, 0.08f);
                    float instVy = (e.RawY - _prevRawY) / dtSec;
                    _emaVy = (_emaVy * 0.55f) + (instVy * 0.45f);
                    _prevRawY = e.RawY;
                    _prevTimeMs = e.EventTime;
                }

                if (!_dragging && MathF.Abs(e.RawY - _downRawY) > _touchSlop)
                {
                    _dragging = true;
                    _downRawY = e.RawY;
                    _prevRawY = e.RawY;
                    _prevTimeMs = e.EventTime;
                    DragStarted?.Invoke();
                    return true;
                }

                if (_dragging)
                    DragTotalDeltaY?.Invoke(e.RawY - _downRawY);
                return true;

            case MotionEventActions.Up:
            case MotionEventActions.Cancel:
                if (_dragging)
                {
                    _dragging = false;
                    DragEndedWithVelocityY?.Invoke(_emaVy);
                }
                return true;
        }
        return base.OnTouchEvent(e);
    }
}
