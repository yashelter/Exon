using System;
using Android.Content;
using ColorStateList = Android.Content.Res.ColorStateList;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Views;
using Android.Widget;
using Android.Views.Animations;
using AndroidX.Core.Widget;
using Google.Android.Material.BottomSheet;

namespace Exon.Android.UI.Obsidian;

/// <summary>
/// Centralized factory for Obsidian UI sizing, accessible 48dp+ touch targets,
/// ContentDescription accessibility metadata, and RippleDrawable feedback.
/// </summary>
public static class ObsidianUiFactory
{
    public const int MinTouchTargetDp = 48;

    public static float GetDensity(Context? context)
        => context?.Resources?.DisplayMetrics?.Density ?? 2.75f;

    public static int Dp(Context? context, float dp)
        => (int)MathF.Round(dp * GetDensity(context));

    public static int Dp(float density, float dp)
        => (int)MathF.Round(dp * density);

    public static Drawable WithRipple(Drawable? content, Color? rippleColor = null)
    {
        ColorStateList colors = ColorStateList.ValueOf(rippleColor ?? ObsidianColors.TintMedium);
        return content is null
            ? new RippleDrawable(colors, null, new ColorDrawable(Color.White))
            : new RippleDrawable(colors, content, null);
    }

    public static (FrameLayout Host, ImageView Icon, int TouchSizePx) CreateCircleIconButton(
        Context context,
        int drawableRes,
        int visualSizeDp,
        int iconSizeDp,
        Color? fill = null,
        Color? stroke = null,
        int strokeWidthPx = 0,
        Color? iconTint = null,
        string? contentDescription = null,
        int minTouchDp = MinTouchTargetDp)
    {
        int visualPx = Dp(context, visualSizeDp);
        int touchPx = Math.Max(visualPx, Dp(context, minTouchDp));
        int iconPx = Dp(context, iconSizeDp);

        GradientDrawable circle = ObsidianColors.Circle(
            fill ?? ObsidianColors.TintFaint,
            stroke,
            strokeWidthPx);
        Drawable bg = WrapWithInsetAndRipple(circle, touchPx, touchPx, visualPx, visualPx);

        var host = new FrameLayout(context)
        {
            Clickable = true,
            Focusable = true,
            ContentDescription = contentDescription,
            Background = bg
        };
        host.SetMinimumWidth(touchPx);
        host.SetMinimumHeight(touchPx);

        var iv = new ImageView(context)
        {
            ImportantForAccessibility = ImportantForAccessibility.No
        };
        iv.SetImageResource(drawableRes);
        iv.SetColorFilter(iconTint ?? ObsidianColors.TextPrimary, PorterDuff.Mode.SrcIn);
        iv.SetScaleType(ImageView.ScaleType.FitCenter);
        host.AddView(iv, new FrameLayout.LayoutParams(iconPx, iconPx, GravityFlags.Center));
        return (host, iv, touchPx);
    }

    public static (FrameLayout Host, ImageView Icon, int TouchWidthPx, int TouchHeightPx) CreateRoundedIconButton(
        Context context,
        int drawableRes,
        int visualWidthDp,
        int visualHeightDp,
        int iconSizeDp,
        float cornerRadiusDp,
        Color fill,
        Color? stroke = null,
        int strokeWidthPx = 0,
        Color? iconTint = null,
        string? contentDescription = null,
        int minTouchDp = MinTouchTargetDp)
    {
        int visualWPx = Dp(context, visualWidthDp);
        int visualHPx = Dp(context, visualHeightDp);
        int touchWPx = Math.Max(visualWPx, Dp(context, minTouchDp));
        int touchHPx = Math.Max(visualHPx, Dp(context, minTouchDp));
        int iconPx = Dp(context, iconSizeDp);

        GradientDrawable rect = ObsidianColors.RoundedRect(fill, Dp(context, cornerRadiusDp), stroke, strokeWidthPx);
        Drawable bg = WrapWithInsetAndRipple(rect, touchWPx, touchHPx, visualWPx, visualHPx);

        var host = new FrameLayout(context)
        {
            Clickable = true,
            Focusable = true,
            ContentDescription = contentDescription,
            Background = bg
        };
        host.SetMinimumWidth(touchWPx);
        host.SetMinimumHeight(touchHPx);

        var iv = new ImageView(context)
        {
            ImportantForAccessibility = ImportantForAccessibility.No
        };
        iv.SetImageResource(drawableRes);
        iv.SetColorFilter(iconTint ?? ObsidianColors.TextPrimary, PorterDuff.Mode.SrcIn);
        iv.SetScaleType(ImageView.ScaleType.FitCenter);
        host.AddView(iv, new FrameLayout.LayoutParams(iconPx, iconPx, GravityFlags.Center));
        return (host, iv, touchWPx, touchHPx);
    }

    public static TextView CreatePillButton(
        Context context,
        string text,
        float textSizeSp = 11f,
        int horizontalPaddingDp = 11,
        string? contentDescription = null,
        int visualHeightDp = 32,
        int minTouchHeightDp = MinTouchTargetDp)
    {
        int touchHeightPx = Math.Max(Dp(context, visualHeightDp), Dp(context, minTouchHeightDp));
        int touchWidthPx = Dp(context, minTouchHeightDp);
        int padH = Dp(context, horizontalPaddingDp);
        int insetY = Math.Max(0, (touchHeightPx - Dp(context, visualHeightDp)) / 2);

        var tv = new TextView(context)
        {
            Text = text,
            TextSize = textSizeSp,
            Typeface = Typeface.DefaultBold,
            Gravity = GravityFlags.Center,
            Clickable = true,
            Focusable = true,
            ContentDescription = contentDescription ?? text,
            Tag = insetY
        };
        tv.SetSingleLine(true);
        tv.Ellipsize = global::Android.Text.TextUtils.TruncateAt.End;
        tv.SetMinimumWidth(touchWidthPx);
        tv.SetMinimumHeight(touchHeightPx);
        tv.SetPadding(padH, insetY, padH, insetY);
        return tv;
    }

    public static void AttachSpringPress(View button, bool pulse = false)
    {
        const float PRESSED_SCALE = 0.93f;
        const float PULSE_SCALE = 1.25f;
        const int PRESS_MS = 90;
        const int RELEASE_MS = 240;
        button.Touch += (_, args) =>
        {
            args.Handled = false;
            switch (args.Event?.ActionMasked)
            {
                case MotionEventActions.Down:
                    button.Animate()!.ScaleX(PRESSED_SCALE).ScaleY(PRESSED_SCALE)
                        .SetInterpolator(new DecelerateInterpolator()).SetDuration(PRESS_MS).Start();
                    break;
                case MotionEventActions.Up:
                case MotionEventActions.Cancel:
                    if (args.Event.ActionMasked == MotionEventActions.Up)
                    {
                        button.PerformHapticFeedback(FeedbackConstants.ClockTick);
                        if (pulse)
                        {
                            button.ScaleX = button.ScaleY = PULSE_SCALE;
                        }
                    }
                    button.Animate()!.ScaleX(1f).ScaleY(1f)
                        .SetInterpolator(new OvershootInterpolator()).SetDuration(RELEASE_MS).Start();
                    break;
            }
        };
    }

    public static void ShowChoices(Context context, string title, IReadOnlyList<string> choices,
        Action<int> onSelect, Action? onDismiss = null, ImageView? cover = null, IReadOnlyList<int>? icons = null)
    {
        BottomSheetDialog sheet = new(context);
        NestedScrollView scroll = new(context);
        LinearLayout body = new(context) { Orientation = Orientation.Vertical };
        int gap = Dp(context, 16);
        int target = Dp(context, MinTouchTargetDp);
        body.SetPadding(gap, gap, gap, gap);
        LinearLayout header = new(context) { Orientation = Orientation.Horizontal };
        header.SetGravity(GravityFlags.CenterVertical);
        if (cover is not null)
        {
            header.AddView(cover, new LinearLayout.LayoutParams(target, target) { RightMargin = gap });
        }
        TextView heading = new(context)
        {
            Text = title,
            TextSize = 18f,
            Typeface = Typeface.DefaultBold,
            Gravity = GravityFlags.CenterVertical,
            Ellipsize = global::Android.Text.TextUtils.TruncateAt.End
        };
        heading.SetMaxLines(2);
        heading.SetTextColor(ObsidianColors.TextPrimary);
        header.AddView(heading, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        body.AddView(header, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, target) { BottomMargin = gap });
        for (int i = 0; i < choices.Count; i++)
        {
            int index = i;
            TextView row = new(context)
            {
                Text = choices[index],
                TextSize = 15f,
                Gravity = GravityFlags.CenterVertical,
                Focusable = true,
                Background = WithRipple(null),
                CompoundDrawablePadding = gap
            };
            row.SetTextColor(ObsidianColors.TextPrimary);
            row.SetMinimumHeight(target);
            if (icons is not null)
            {
                row.SetCompoundDrawablesRelativeWithIntrinsicBounds(icons[index], 0, 0, 0);
            }
            row.Click += (_, _) =>
            {
                onSelect(index);
                sheet.Dismiss();
            };
            body.AddView(row);
        }
        scroll.AddView(body);
        sheet.SetContentView(scroll);
        sheet.DismissEvent += (_, _) => onDismiss?.Invoke();
        sheet.Show();
    }

    public static void StylePill(
        TextView pill,
        Color fill,
        Color textColor,
        float cornerRadiusDp,
        Color? stroke = null,
        int strokeWidthPx = 0,
        Color? rippleColor = null)
    {
        int insetY = pill.Tag is Java.Lang.Integer jInt ? jInt.IntValue() : 0;
        GradientDrawable shape = ObsidianColors.RoundedRect(
            fill,
            Dp(pill.Context, cornerRadiusDp),
            stroke,
            strokeWidthPx);
        Drawable bg = insetY > 0
            ? new InsetDrawable(shape, 0, insetY, 0, insetY)
            : shape;
        pill.Background = WithRipple(bg, rippleColor);
        pill.SetTextColor(textColor);
    }

    private static Drawable WrapWithInsetAndRipple(
        Drawable inner, int outerWidthPx, int outerHeightPx, int visualWidthPx, int visualHeightPx)
    {
        int insetX = Math.Max(0, (outerWidthPx - visualWidthPx) / 2);
        int insetY = Math.Max(0, (outerHeightPx - visualHeightPx) / 2);
        Drawable shaped = (insetX == 0 && insetY == 0)
            ? inner
            : new InsetDrawable(inner, insetX, insetY, insetX, insetY);
        return WithRipple(shaped);
    }
}
