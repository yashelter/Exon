using System;
using Android.Content;
using Android.Content.Res;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Views;
using Android.Widget;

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
        ColorStateList colors = ColorStateList.ValueOf(rippleColor ?? Color.ParseColor("#33FFFFFF"));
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
            fill ?? Color.ParseColor("#0EFFFFFF"),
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
        tv.SetMinimumWidth(touchWidthPx);
        tv.SetMinimumHeight(touchHeightPx);
        tv.SetPadding(padH, insetY, padH, insetY);
        return tv;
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
