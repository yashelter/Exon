using Android.Content;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Views;
using AndroidX.RecyclerView.Widget;
using Exon.Core.Domain;

namespace Exon.Android.UI.Obsidian;

internal sealed class TrackSwipeCallback(Context context, TrackListAdapter adapter, Action<TrackDescriptor> download)
    : ItemTouchHelper.SimpleCallback(0, ItemTouchHelper.Left | ItemTouchHelper.Right)
{
    private const float TRIGGER = 0.32f;
    private const float ICON_DP = 24f;
    private const float COMMIT_SCALE = 1.25f;
    private readonly Drawable _heart = context.GetDrawable(Resource.Drawable.ic_heart_filled)!;
    private readonly Drawable _download = context.GetDrawable(Resource.Drawable.ic_download)!;
    private readonly Paint _paint = new(PaintFlags.AntiAlias);
    private bool _armed;

    public override int GetSwipeDirs(RecyclerView recyclerView, RecyclerView.ViewHolder viewHolder)
    {
        TrackDescriptor? track = adapter.TrackAt(viewHolder.BindingAdapterPosition);
        return track switch
        {
            null => 0,
            { Section: MediaSection.Navidrome, IsDownloadedLocally: false } => ItemTouchHelper.Left | ItemTouchHelper.Right,
            _ => ItemTouchHelper.Right
        };
    }

    public override float GetSwipeThreshold(RecyclerView.ViewHolder viewHolder) => TRIGGER;

    public override bool OnMove(RecyclerView recyclerView, RecyclerView.ViewHolder viewHolder,
        RecyclerView.ViewHolder target) => false;

    public override void OnSwiped(RecyclerView.ViewHolder viewHolder, int direction)
    {
        int position = viewHolder.BindingAdapterPosition;
        if (adapter.TrackAt(position) is not { } track)
        {
            return;
        }
        adapter.NotifyItemChanged(position);
        if (direction == ItemTouchHelper.Right)
        {
            adapter.ToggleFavorite(track);
        }
        else
        {
            download(track);
        }
    }

    public override void OnChildDraw(Canvas canvas, RecyclerView recyclerView, RecyclerView.ViewHolder viewHolder,
        float dX, float dY, int actionState, bool isCurrentlyActive)
    {
        View view = viewHolder.ItemView;
        bool armed = isCurrentlyActive && Math.Abs(dX) >= recyclerView.Width * TRIGGER;
        if (armed && !_armed)
        {
            view.PerformHapticFeedback(FeedbackConstants.ClockTick);
        }
        _armed = armed;
        if (dX != 0)
        {
            bool favorite = dX > 0;
            _paint.Color = favorite ? ObsidianColors.HeartRose : ObsidianColors.AccentYouTube;
            int iconSize = ObsidianUiFactory.Dp(context, ICON_DP);
            int half = (int)(iconSize * (armed ? COMMIT_SCALE : 1f) / 2);
            int x = favorite ? view.Left + iconSize : view.Right - iconSize;
            int y = (view.Top + view.Bottom) / 2;
            canvas.Save();
            canvas.ClipRect(favorite ? view.Left : view.Right + dX, view.Top,
                favorite ? view.Left + dX : view.Right, view.Bottom);
            canvas.DrawRoundRect(view.Left, view.Top, view.Right, view.Bottom, half, half, _paint);
            Drawable icon = favorite ? _heart : _download;
            icon.SetBounds(x - half, y - half, x + half, y + half);
            icon.Draw(canvas);
            canvas.Restore();
        }
        base.OnChildDraw(canvas, recyclerView, viewHolder, dX, dY, actionState, isCurrentlyActive);
    }
}
