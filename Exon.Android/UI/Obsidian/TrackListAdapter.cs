using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using static Exon.Android.MainActivity;
using Android;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Provider;
using Android.Util;
using Android.Views;
using Android.Widget;
using AndroidX.AppCompat.App;
using AndroidX.Core.View;
using AndroidX.RecyclerView.Widget;
using AndroidX.SwipeRefreshLayout.Widget;
using Exon.Android.Diagnostics;
using Exon.Android.Playback;
using Exon.Android.Sections.YouTube;
using Exon.Android.UI.Controls;
using Exon.Android.UI.Obsidian;
using Exon.Core.Domain;

namespace Exon.Android.UI.Obsidian;

internal sealed class TrackListAdapter : RecyclerView.Adapter
{
    private const int HERO = 0;
    private const int TRACK = 1;
    private const int PLAYLIST = 2;
    private const int EMPTY = 3;

    private sealed record Row(int Kind, string Id, TrackDescriptor? Track = null, PlaylistSummary? Playlist = null,
        bool IsCurrent = false, bool IsPlaying = false, bool Downloading = false, string Progress = "");

    private sealed class Changes(IReadOnlyList<Row> before, IReadOnlyList<Row> after) : DiffUtil.Callback
    {
        public override int OldListSize => before.Count;
        public override int NewListSize => after.Count;

        public override bool AreItemsTheSame(int oldItemPosition, int newItemPosition) =>
            before[oldItemPosition].Kind == after[newItemPosition].Kind &&
            before[oldItemPosition].Id == after[newItemPosition].Id;

        public override bool AreContentsTheSame(int oldItemPosition, int newItemPosition) =>
            before[oldItemPosition] == after[newItemPosition];
    }

    private readonly Context _ctx;
    private readonly ExonServiceContainer _svc;
    private readonly bool _includeHeroCard;
    private readonly Action _onHeroClicked;
    private readonly Action<IReadOnlyList<TrackDescriptor>, int> _onTrackClicked;
    private readonly Action<TrackDescriptor> _onTrackFavClicked;
    private readonly Action<TrackDescriptor> _onTrackLongClicked;
    private readonly Action<PlaylistSummary> _onPlaylistClicked;
    private readonly Action<PlaylistSummary> _onPlaylistLongClicked;

    private IReadOnlyList<Row> _rows = [];
    private int _revision;
    private Action? _emptyAction;
    public IReadOnlyList<TrackDescriptor> Tracks { get; private set; } = [];
    private MediaSection _section = MediaSection.Navidrome;
    private Color _accent = ObsidianColors.AccentNavidrome;

    public TrackListAdapter(
        Context ctx,
        ExonServiceContainer svc,
        bool includeHeroCard,
        Action onHeroClicked,
        Action<IReadOnlyList<TrackDescriptor>, int> onTrackClicked,
        Action<TrackDescriptor> onTrackFavClicked,
        Action<TrackDescriptor> onTrackLongClicked,
        Action<PlaylistSummary> onPlaylistClicked,
        Action<PlaylistSummary> onPlaylistLongClicked)
    {
        _ctx = ctx;
        _svc = svc;
        _includeHeroCard = includeHeroCard;
        _onHeroClicked = onHeroClicked;
        _onTrackClicked = onTrackClicked;
        _onTrackFavClicked = onTrackFavClicked;
        _onTrackLongClicked = onTrackLongClicked;
        _onPlaylistClicked = onPlaylistClicked;
        _onPlaylistLongClicked = onPlaylistLongClicked;
    }

    public override int ItemCount => _rows.Count;

    public override int GetItemViewType(int position) => _rows[position].Kind;

    public TrackDescriptor? TrackAt(int position) =>
        position >= 0 && position < _rows.Count ? _rows[position].Track : null;

    public void ToggleFavorite(TrackDescriptor track) => _onTrackFavClicked(track);

    public async Task BindAsync(MediaSection section, IReadOnlyList<TrackDescriptor> tracks,
        IReadOnlyList<PlaylistSummary>? playlists, string? activeId, bool playing,
        IReadOnlyDictionary<string, (long LastPositionMs, long DurationMs, bool IsFullyWatched)>? progress,
        string emptyMessage, Action? emptyAction, CancellationToken cancellationToken)
    {
        int revision = ++_revision;
        IReadOnlyList<Row> before = _rows;
        List<Row> rows = new(tracks.Count + 1);
        using DiffUtil.DiffResult diff = await Task.Run(() =>
        {
            if (playlists is not null)
            {
                rows.AddRange(playlists.Select(p => new Row(PLAYLIST, p.Id, Playlist: p)));
            }
            else
            {
                if (_includeHeroCard && tracks.Count > 0)
                {
                    rows.Add(new Row(HERO, section.ToString()));
                }
                foreach (TrackDescriptor track in tracks)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string suffix = string.Empty;
                    if (progress is not null && progress.TryGetValue(track.Id, out (long LastPositionMs, long DurationMs, bool IsFullyWatched) state))
                    {
                        suffix = state.IsFullyWatched ? " · Просмотрено"
                            : state.LastPositionMs > 0 ? $" · {FormatDuration(TimeSpan.FromMilliseconds(state.LastPositionMs))}" : string.Empty;
                    }
                    bool current = activeId == track.Id;
                    rows.Add(new Row(TRACK, track.Id, track, null, current, current && playing,
                        _svc.Navidrome.IsTrackDownloading(track.Id), suffix));
                }
            }
            if (rows.Count == 0)
            {
                rows.Add(new Row(EMPTY, emptyMessage));
            }
            using Changes changes = new(before, rows);
            return DiffUtil.CalculateDiff(changes, false)!;
        }, cancellationToken);
        if (revision != _revision || cancellationToken.IsCancellationRequested)
        {
            return;
        }
        Tracks = tracks;
        _rows = rows;
        _emptyAction = emptyAction;
        _section = section;
        _accent = ObsidianColors.ForSection(section);
        diff.DispatchUpdatesTo(this);
    }

    public override RecyclerView.ViewHolder OnCreateViewHolder(ViewGroup parent, int viewType)
    {
        float d = _ctx.Resources?.DisplayMetrics?.Density ?? 2.75f;
        int D(float v) => (int)MathF.Round(v * d);

        if (viewType == EMPTY)
        {
            TextView empty = new(_ctx)
            {
                Gravity = GravityFlags.Center,
                TextSize = 15f,
                Background = ObsidianUiFactory.WithRipple(null),
                CompoundDrawablePadding = D(16)
            };
            empty.SetPadding(D(20), D(42), D(20), D(42));
            empty.SetTextColor(ObsidianColors.TextMuted);
            empty.SetCompoundDrawablesWithIntrinsicBounds(0, Resource.Drawable.ic_music_note, 0, 0);
            empty.Click += (_, _) => _emptyAction?.Invoke();
            return new EmptyHolder(empty);
        }

        if (viewType == HERO)
        {
            var card = new LinearLayout(_ctx) { Orientation = Orientation.Horizontal, Clickable = true };
            card.SetGravity(GravityFlags.CenterVertical);
            card.SetPadding(D(14), D(13), D(14), D(13));
            card.LayoutParameters = new RecyclerView.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            {
                LeftMargin = D(14),
                RightMargin = D(14),
                TopMargin = D(2),
                BottomMargin = D(8)
            };

            var col = new LinearLayout(_ctx) { Orientation = Orientation.Vertical };
            var title = new TextView(_ctx) { TextSize = 14f, Typeface = Typeface.DefaultBold };
            title.SetTextColor(ObsidianColors.TextPrimary);
            var sub = new TextView(_ctx) { TextSize = 11.5f };
            sub.SetTextColor(ObsidianColors.TextMuted);
            col.AddView(title);
            col.AddView(sub);

            var btn = new FrameLayout(_ctx);
            var ic = new ImageView(_ctx);
            ic.SetScaleType(ImageView.ScaleType.FitCenter);
            btn.AddView(ic, new FrameLayout.LayoutParams(D(18), D(18), GravityFlags.Center));

            card.AddView(col, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = D(10) });
            card.AddView(btn, new LinearLayout.LayoutParams(D(38), D(38)));
            ObsidianUiFactory.AttachSpringPress(card);
            card.Click += (_, _) => _onHeroClicked();

            return new HeroHolder(card, title, sub, btn, ic);
        }

        var row = new LinearLayout(_ctx) { Orientation = Orientation.Horizontal };
        row.SetGravity(GravityFlags.CenterVertical);
        row.SetPadding(D(10), D(8), D(8), D(8));
        row.LayoutParameters = new RecyclerView.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            LeftMargin = D(10),
            RightMargin = D(10),
            BottomMargin = D(2)
        };

        var coverHost = new FrameLayout(_ctx) { ClipToOutline = true };
        var cover = new ImageView(_ctx);
        cover.SetScaleType(ImageView.ScaleType.CenterCrop);
        var fallbackIc = new ImageView(_ctx);
        fallbackIc.SetScaleType(ImageView.ScaleType.FitCenter);
        coverHost.AddView(fallbackIc, new FrameLayout.LayoutParams(D(18), D(18), GravityFlags.Center));
        coverHost.AddView(cover, new FrameLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));

        var textCol = new LinearLayout(_ctx) { Orientation = Orientation.Vertical };
        var titleRow = new LinearLayout(_ctx) { Orientation = Orientation.Horizontal };
        titleRow.SetGravity(GravityFlags.CenterVertical);

        var eq = new EqualizerBarsView(_ctx) { Visibility = ViewStates.Gone };
        var titleTv = new TextView(_ctx) { TextSize = 14f, Typeface = Typeface.DefaultBold };
        titleTv.SetSingleLine(true);

        titleRow.AddView(eq, new LinearLayout.LayoutParams(D(13), D(12)) { RightMargin = D(6) });
        titleRow.AddView(titleTv, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));

        var subTv = new TextView(_ctx) { TextSize = 11.2f };
        subTv.SetSingleLine(true);
        subTv.SetTextColor(ObsidianColors.TextMuted);

        textCol.AddView(titleRow);
        textCol.AddView(subTv);

        var badge = new TextView(_ctx) { TextSize = 10f, Typeface = Typeface.DefaultBold, Gravity = GravityFlags.Center };
        badge.SetPadding(D(7), D(4), D(7), D(4));

        FrameLayout favHost = new(_ctx) { Clickable = true, Background = ObsidianUiFactory.WithRipple(null) };
        ObsidianUiFactory.AttachSpringPress(favHost, pulse: true);
        badge.SetMinimumWidth(D(48));
        badge.SetMinimumHeight(D(48));
        titleTv.Ellipsize = subTv.Ellipsize = global::Android.Text.TextUtils.TruncateAt.End;
        var favIv = new ImageView(_ctx);
        favIv.SetScaleType(ImageView.ScaleType.FitCenter);
        favHost.AddView(favIv, new FrameLayout.LayoutParams(D(17), D(17), GravityFlags.Center));

        row.AddView(coverHost, new LinearLayout.LayoutParams(D(46), D(46)) { RightMargin = D(11) });
        row.AddView(textCol, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = D(6) });
        row.AddView(badge, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { RightMargin = D(4) });
        row.AddView(favHost, new LinearLayout.LayoutParams(D(48), D(48)));

        RowHolder holder = new(row, coverHost, cover, fallbackIc, eq, titleTv, subTv, badge, favHost, favIv);
        row.Click += (_, _) =>
        {
            int position = holder.BindingAdapterPosition;
            if (position < 0 || position >= ItemCount)
            {
                return;
            }
            if (_rows[position].Playlist is { } playlist)
            {
                _onPlaylistClicked(playlist);
            }
            else if (_rows[position].Track is not null)
            {
                _onTrackClicked(Tracks, position - (_includeHeroCard ? 1 : 0));
            }
        };
        row.LongClick += (_, args) =>
        {
            int position = holder.BindingAdapterPosition;
            if (TrackAt(position) is { } track)
            {
                _onTrackLongClicked(track);
            }
            else if (position >= 0 && position < ItemCount && _rows[position].Playlist is { } playlist)
            {
                _onPlaylistLongClicked(playlist);
            }
            args.Handled = true;
        };
        badge.Click += (_, _) =>
        {
            if (TrackAt(holder.BindingAdapterPosition) is { } track)
            {
                _onTrackLongClicked(track);
            }
            else
            {
                row.PerformClick();
            }
        };
        favHost.Click += (_, _) =>
        {
            if (TrackAt(holder.BindingAdapterPosition) is { } track)
            {
                _onTrackFavClicked(track);
            }
        };
        return holder;
    }

    public override void OnBindViewHolder(RecyclerView.ViewHolder holder, int position)
    {
        float d = _ctx.Resources?.DisplayMetrics?.Density ?? 2.75f;
        int D(float v) => (int)MathF.Round(v * d);

        Row item = _rows[position];
        if (holder is EmptyHolder empty)
        {
            empty.Message.Text = item.Id;
            return;
        }
        if (holder is HeroHolder hh)
        {
            GradientDrawable bg = new(
                GradientDrawable.Orientation.TlBr,
                new[]
                {
                    ObsidianColors.WithAlpha(_accent, 58).ToArgb(),
                    ObsidianColors.Header.ToArgb()
                });
            bg.SetCornerRadius(D(16));
            bg.SetStroke(Math.Max(1, D(1)), ObsidianColors.WithAlpha(_accent, 88));
            hh.Card.Background = ObsidianUiFactory.WithRipple(bg);

            hh.Title.Text = _section switch
            {
                MediaSection.Navidrome => "Умная волна · 128D",
                MediaSection.YouTube => "Встроенный браузер YouTube",
                _ => "Умная волна"
            };
            hh.Sub.Text = _section switch
            {
                MediaSection.Navidrome => "SIMD-подбор по звуку, BPM и твоим лайкам",
                MediaSection.YouTube => "Открой ролик и скачай 1080p или только звук",
                _ => string.Empty
            };

            hh.Btn.Background = ObsidianColors.Circle(_accent);
            hh.Icon.SetImageResource(_section == MediaSection.YouTube ? Resource.Drawable.ic_globe : Resource.Drawable.ic_sparkles);
            hh.Icon.SetColorFilter(ObsidianColors.BgCanvas, PorterDuff.Mode.SrcIn);
            return;
        }

        var h = (RowHolder)holder;

        h.BackgroundShape.SetColor(item.IsCurrent ? ObsidianColors.WithAlpha(_accent, 28) : ObsidianColors.BgCanvas);
        h.CoverShape.SetColor(item.Playlist is null ? ObsidianColors.BgElevated : ObsidianColors.WithAlpha(_accent, 42));
        h.BadgeShape.SetColor(ObsidianColors.WithAlpha(Color.White, 18));
        if (item.Playlist is { } pl)
        {
            h.Cover.SetImageBitmap(null);
            h.FallbackIcon.Visibility = ViewStates.Visible;
            h.FallbackIcon.SetImageResource(Resource.Drawable.ic_playlist);
            h.FallbackIcon.SetColorFilter(_accent, PorterDuff.Mode.SrcIn);

            h.Eq.Visibility = ViewStates.Gone;
            h.FavHost.Visibility = ViewStates.Gone;
            h.Title.Text = pl.Name;
            h.Title.SetTextColor(ObsidianColors.TextPrimary);
            h.Subtitle.Text = $"{pl.TrackCount} треков · {FormatDuration(pl.TotalDuration)}";

            h.Badge.Text = "Открыть →";
            h.Badge.SetTextColor(ObsidianColors.TextMuted);
            return;
        }

        TrackDescriptor tr = item.Track!;
        bool isCurrent = item.IsCurrent;
        bool isDownloading = item.Downloading;
        h.FallbackIcon.Visibility = ViewStates.Visible;
        h.FallbackIcon.SetImageResource(Resource.Drawable.ic_music_note);
        h.FallbackIcon.SetColorFilter(ObsidianColors.TextDim, PorterDuff.Mode.SrcIn);
        _svc.CoverArt.BindToImageView(h.Cover, tr, D(56), fallback: h.FallbackIcon);

        h.Eq.Visibility = isCurrent ? ViewStates.Visible : ViewStates.Gone;
        if (isCurrent)
            h.Eq.Configure(_accent, item.IsPlaying);

        h.Title.Text = tr.Title;
        h.Title.SetTextColor(isCurrent ? _accent : ObsidianColors.TextPrimary);

        string ytTimelineSuffix = item.Progress;
        h.Subtitle.Text = $"{tr.Artist} · {tr.QualityBadge} · {tr.PlayCount} просл. · {FormatDuration(tr.Duration)}{ytTimelineSuffix}";

        if (isDownloading)
        {
            h.Badge.Text = "Загрузка";
            h.Badge.SetTextColor(_accent);
            h.BadgeShape.SetColor(ObsidianColors.WithAlpha(_accent, 42));
        }
        else if (tr.IsDownloadedLocally)
        {
            h.Badge.Text = "Офлайн";
            h.Badge.SetTextColor(ObsidianColors.OfflineGreenText);
            h.BadgeShape.SetColor(ObsidianColors.OfflineGreenBg);
        }
        else
        {
            h.Badge.Text = "Облако";
            h.Badge.SetTextColor(ObsidianColors.TextMuted);
        }

        h.FavHost.Visibility = ViewStates.Visible;
        h.FavIcon.SetImageResource(tr.IsFavorite ? Resource.Drawable.ic_heart_filled : Resource.Drawable.ic_heart_outline);
        h.FavIcon.SetColorFilter(tr.IsFavorite ? ObsidianColors.HeartRose : ObsidianColors.TextDim, PorterDuff.Mode.SrcIn);

        h.FavHost.ContentDescription = tr.IsFavorite ? "Убрать из избранного" : "В избранное";
    }

    private sealed class EmptyHolder(TextView message) : RecyclerView.ViewHolder(message)
    {
        public TextView Message { get; } = message;
    }

    private sealed class HeroHolder : RecyclerView.ViewHolder
    {
        public LinearLayout Card { get; }
        public TextView Title { get; }
        public TextView Sub { get; }
        public FrameLayout Btn { get; }
        public ImageView Icon { get; }

        public HeroHolder(LinearLayout card, TextView title, TextView sub, FrameLayout btn, ImageView icon)
            : base(card)
        {
            Card = card;
            Title = title;
            Sub = sub;
            Btn = btn;
            Icon = icon;
        }
    }

    private sealed class RowHolder : RecyclerView.ViewHolder
    {
        public LinearLayout Root { get; }
        public FrameLayout CoverHost { get; }
        public ImageView Cover { get; }
        public ImageView FallbackIcon { get; }
        public EqualizerBarsView Eq { get; }
        public TextView Title { get; }
        public TextView Subtitle { get; }
        public TextView Badge { get; }
        public FrameLayout FavHost { get; }
        public ImageView FavIcon { get; }
        public GradientDrawable BackgroundShape { get; }
        public GradientDrawable CoverShape { get; }
        public GradientDrawable BadgeShape { get; }

        public RowHolder(
            LinearLayout root,
            FrameLayout coverHost,
            ImageView cover,
            ImageView fallbackIcon,
            EqualizerBarsView eq,
            TextView title,
            TextView sub,
            TextView badge,
            FrameLayout favHost,
            ImageView favIcon)
            : base(root)
        {
            int radius = ObsidianUiFactory.Dp(root.Context, 12);
            BackgroundShape = ObsidianColors.RoundedRect(ObsidianColors.BgCanvas, radius);
            CoverShape = ObsidianColors.RoundedRect(ObsidianColors.BgElevated, radius);
            BadgeShape = ObsidianColors.RoundedRect(Color.Transparent, radius);
            root.Background = ObsidianUiFactory.WithRipple(BackgroundShape);
            coverHost.Background = CoverShape;
            int inset = ObsidianUiFactory.Dp(root.Context, 10);
            badge.Background = ObsidianUiFactory.WithRipple(new InsetDrawable(BadgeShape, 0, inset, 0, inset));
            Root = root;
            CoverHost = coverHost;
            Cover = cover;
            FallbackIcon = fallbackIcon;
            Eq = eq;
            Title = title;
            Subtitle = sub;
            Badge = badge;
            FavHost = favHost;
            FavIcon = favIcon;
        }
    }
}
