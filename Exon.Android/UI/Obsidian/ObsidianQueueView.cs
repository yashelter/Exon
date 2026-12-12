using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Android.Content;
using Android.Graphics;
using Android.Views;
using Android.Widget;
using AndroidX.RecyclerView.Widget;
using Exon.Core.Domain;
using Exon.Core.SmartQueue;

namespace Exon.Android.UI.Obsidian;

/// <summary>
/// Rich Obsidian Studio Queue sub-panel inside the Full Player:
/// - Displays exact ordered playback queue with current playing indicator
/// - One-tap Remove (✕) and Add Track (+) buttons
/// - Displays live Smart Queue score coefficients (Total, Session, Anchor, BPM/Energy, Affinity, Penalties)
///   and recent session influence history (completed plays, manual picks, early skips).
/// </summary>
public sealed class ObsidianQueueView : LinearLayout
{
    private readonly float _density;
    private readonly ExonServiceContainer _svc;

    private readonly TextView _titleLabel;
    private readonly TextView _btnAddTrack;
    private readonly TextView _btnToggleCoeffs;
    private readonly LinearLayout _influenceCard;
    private readonly TextView _influenceHeader;
    private readonly LinearLayout _influenceChipsContainer;
    private readonly RecyclerView _recycler;
    private readonly QueueAdapter _adapter;

    private bool _showCoefficients = true;

    public event Action<int, int>? MoveRequested;
    public event Action? CloseRequested;
    public event Action? AddTrackRequested;
    public event Action<int>? QueueItemClicked;
    public event Action<int>? QueueItemRemoveClicked;

    public ObsidianQueueView(Context context, ExonServiceContainer svc) : base(context)
    {
        _svc = svc;
        _density = context.Resources?.DisplayMetrics?.Density ?? 2.75f;
        Orientation = Orientation.Vertical;
        SetBackgroundColor(ObsidianColors.QueueSurface);
        Clickable = true;

        // 1. Header Row
        var header = new LinearLayout(context) { Orientation = Orientation.Horizontal };
        header.SetGravity(GravityFlags.CenterVertical);
        header.SetPadding(Dp(18), Dp(10), Dp(18), Dp(10));

        var (btnBack, _, backTouchPx) = ObsidianUiFactory.CreateCircleIconButton(
            context,
            Resource.Drawable.ic_chevron_down,
            visualSizeDp: 34,
            iconSizeDp: 18,
            fill: ObsidianColors.TintSubtle,
            stroke: ObsidianColors.BorderSubtle,
            strokeWidthPx: Math.Max(1, Dp(1)),
            contentDescription: "Закрыть очередь");
        btnBack.Click += (_, _) => CloseRequested?.Invoke();

        _titleLabel = new TextView(context)
        {
            Text = "Очередь",
            TextSize = 16.5f,
            Typeface = Typeface.DefaultBold
        };
        _titleLabel.SetTextColor(ObsidianColors.TextPrimary);

        _btnToggleCoeffs = MakeHeaderPill(context, "Коэфф.", "Показать или скрыть коэффициенты умной очереди");
        _btnToggleCoeffs.Click += (_, _) =>
        {
            _showCoefficients = !_showCoefficients;
            RefreshQueue();
        };

        _btnAddTrack = MakeHeaderPill(context, "+ Добавить", "Добавить трек в очередь");
        _btnAddTrack.Click += (_, _) => AddTrackRequested?.Invoke();

        header.AddView(btnBack, new LayoutParams(backTouchPx, backTouchPx) { RightMargin = Dp(4) });
        header.AddView(_titleLabel, new LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f));
        (FrameLayout clear, _, int size) = ObsidianUiFactory.CreateCircleIconButton(context, Resource.Drawable.ic_trash,
            34, 18, ObsidianColors.BgSurface, ObsidianColors.BorderSubtle, Dp(1), contentDescription: "Очистить очередь");
        clear.Click += (_, _) => ObsidianUiFactory.ShowChoices(context, "Очистить очередь?", ["Очистить", "Отмена"], index =>
        {
            if (index == 0)
            {
                _svc.Playback.ClearQueue();
                CloseRequested?.Invoke();
            }
        });
        header.AddView(clear, new LayoutParams(size, size));
        header.AddView(_btnToggleCoeffs, new LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(48)) { RightMargin = Dp(6) });
        header.AddView(_btnAddTrack, new LayoutParams(ViewGroup.LayoutParams.WrapContent, Dp(48)));
        AddView(header, new LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));

        // 2. Smart Queue Influence & Session Telemetry Card
        _influenceCard = new LinearLayout(context) { Orientation = Orientation.Vertical };
        _influenceCard.SetPadding(Dp(12), Dp(10), Dp(12), Dp(10));
        _influenceCard.Background = ObsidianColors.RoundedRect(
            ObsidianColors.BgSurface,
            Dp(14),
            ObsidianColors.BorderSubtle,
            Math.Max(1, Dp(1)));

        _influenceHeader = new TextView(context) { TextSize = 11f, Typeface = Typeface.DefaultBold };
        _influenceHeader.SetTextColor(ObsidianColors.AccentNavidrome);

        var hScroll = new HorizontalScrollView(context) { HorizontalScrollBarEnabled = false };
        _influenceChipsContainer = new LinearLayout(context) { Orientation = Orientation.Horizontal };
        hScroll.AddView(_influenceChipsContainer);

        _influenceCard.AddView(_influenceHeader, new LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent) { BottomMargin = Dp(6) });
        _influenceCard.AddView(hScroll, new LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        AddView(_influenceCard, new LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
        {
            LeftMargin = Dp(16),
            RightMargin = Dp(16),
            BottomMargin = Dp(10)
        });

        // 3. Ordered Queue RecyclerView
        _recycler = new RecyclerView(context);
        _recycler.SetClipToPadding(false);
        _recycler.SetLayoutManager(new LinearLayoutManager(context));
        _adapter = new QueueAdapter(
            context,
            svc,
            onClicked: pos => QueueItemClicked?.Invoke(pos),
            onRemove: pos => QueueItemRemoveClicked?.Invoke(pos));
        _recycler.SetAdapter(_adapter);
        new ItemTouchHelper(new QueueDrag(this)).AttachToRecyclerView(_recycler);
        AddView(_recycler, new LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1f));
    }

    private sealed class QueueDrag(ObsidianQueueView owner) : ItemTouchHelper.SimpleCallback(ItemTouchHelper.Up | ItemTouchHelper.Down, 0)
    {
        public override bool OnMove(RecyclerView recyclerView, RecyclerView.ViewHolder viewHolder, RecyclerView.ViewHolder target)
        {
            int from = viewHolder.BindingAdapterPosition;
            int to = target.BindingAdapterPosition;
            if (from < 0 || to < 0 || from == to)
            {
                return false;
            }
            owner.MoveRequested?.Invoke(from, to);
            owner.RefreshQueue();
            return true;
        }

        public override void OnSwiped(RecyclerView.ViewHolder viewHolder, int direction) { }
    }

    public void ApplySafeAreaPadding(int topPx, int bottomPx)
    {
        SetPadding(0, topPx + Dp(6), 0, 0);
        _recycler.SetPadding(0, 0, 0, bottomPx + Dp(16));
    }

    public void ScrollToCurrentTrack()
    {
        int curIdx = _svc.Playback.GetCurrentQueueIndex();
        if (curIdx >= 0 && curIdx < _svc.Playback.ActiveQueue.Count)
        {
            _recycler.Post(() =>
            {
                if (_recycler.GetLayoutManager() is LinearLayoutManager lm)
                {
                    lm.ScrollToPositionWithOffset(curIdx, Dp(64));
                }
                else
                {
                    _recycler.ScrollToPosition(curIdx);
                }
            });
        }
    }

    public void RefreshQueue()
    {
        var sec = _svc.Playback.ActiveSection;
        Color accent = ObsidianColors.ForSection(sec);
        var queue = _svc.Playback.ActiveQueue;
        int curIdx = _svc.Playback.GetCurrentQueueIndex();
        bool isPlaying = _svc.Playback.GetLiveProgress().IsPlaying;
        bool smart = _svc.Playback.IsSmartOrderEnabled;

        _titleLabel.Text = $"Очередь ({queue.Count})";

        ObsidianUiFactory.StylePill(_btnAddTrack, accent, ObsidianColors.BgCanvas, cornerRadiusDp: 15f);

        _btnToggleCoeffs.Visibility = sec == MediaSection.Navidrome ? ViewStates.Visible : ViewStates.Gone;
        ObsidianUiFactory.StylePill(
            _btnToggleCoeffs,
            _showCoefficients ? ObsidianColors.WithAlpha(accent, 48) : ObsidianColors.TintSoft,
            _showCoefficients ? accent : ObsidianColors.TextMuted,
            cornerRadiusDp: 15f,
            stroke: _showCoefficients ? ObsidianColors.WithAlpha(accent, 120) : ObsidianColors.BorderSubtle,
            strokeWidthPx: Math.Max(1, Dp(1)));

        // Influence history card
        var history = _svc.SmartQueue.InfluenceHistory;
        if (sec == MediaSection.Navidrome && (smart || history.Count > 0))
        {
            _influenceCard.Visibility = ViewStates.Visible;
            string anchor = string.IsNullOrWhiteSpace(_svc.SmartQueue.ActiveAnchorTitle)
                ? "—"
                : _svc.SmartQueue.ActiveAnchorTitle;
            int skips = _svc.SmartQueue.ActiveSkipRepulsionCount;
            _influenceHeader.SetTextColor(accent);
            _influenceHeader.Text = smart
                ? $"✨ Умная 128D · Якорь: {anchor} · Отталкиваний: {skips}"
                : $"Обычный порядок · Событий влияния: {history.Count}";

            _influenceChipsContainer.RemoveAllViews();
            if (history.Count == 0)
            {
                _influenceChipsContainer.AddView(MakeInfluenceChip(Context!, "История влияния пока пуста — выбери или пропусти трек", ObsidianColors.TextMuted));
            }
            else
            {
                foreach (var ev in history.Take(8))
                {
                    Color c = ev.Kind.StartsWith("★") ? accent
                        : ev.Kind.StartsWith("✕") ? ObsidianColors.HeartRose
                        : ev.Kind.StartsWith("✓") ? ObsidianColors.OfflineGreenText
                        : ObsidianColors.TextPrimary;
                    string label = $"{ev.Kind}: {Truncate(ev.TrackTitle, 18)} ({ev.Detail})";
                    var chip = MakeInfluenceChip(Context!, label, c);
                    _influenceChipsContainer.AddView(chip, new LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { RightMargin = Dp(6) });
                }
            }
        }
        else
        {
            _influenceCard.Visibility = ViewStates.Gone;
        }

        _adapter.Bind(queue, curIdx, isPlaying, accent, _showCoefficients && sec == MediaSection.Navidrome, _svc.SmartQueue.LastScores);
    }

    private static TextView MakeHeaderPill(Context ctx, string text, string contentDescription) =>
        ObsidianUiFactory.CreatePillButton(ctx, text, textSizeSp: 11f, horizontalPaddingDp: 10,
            contentDescription: contentDescription, visualHeightDp: 30);

    private TextView MakeInfluenceChip(Context ctx, string text, Color fg)
    {
        var tv = new TextView(ctx)
        {
            Text = text,
            TextSize = 10.2f,
            Typeface = Typeface.DefaultBold
        };
        tv.SetSingleLine(true);
        tv.SetTextColor(fg);
        tv.SetPadding(Dp(8), Dp(4), Dp(8), Dp(4));
        tv.Background = ObsidianColors.RoundedRect(ObsidianColors.TintSubtle, Dp(8));
        return tv;
    }

    private static string Truncate(string s, int max)
        => s.Length <= max ? s : s[..(max - 1)] + "…";

    private int Dp(float v) => ObsidianUiFactory.Dp(_density, v);

    private sealed class QueueAdapter : RecyclerView.Adapter
    {
        private readonly Context _ctx;
        private readonly ExonServiceContainer _svc;
        private readonly Action<int> _onClicked;
        private readonly Action<int> _onRemove;

        private IReadOnlyList<TrackDescriptor> _items = Array.Empty<TrackDescriptor>();
        private int _currentIndex = -1;
        private bool _isPlaying;
        private Color _accent = ObsidianColors.AccentNavidrome;
        private bool _showCoeffs;
        private IReadOnlyDictionary<string, SmartQueueTrackScore>? _scores;

        public QueueAdapter(Context ctx, ExonServiceContainer svc, Action<int> onClicked, Action<int> onRemove)
        {
            _ctx = ctx;
            _svc = svc;
            _onClicked = onClicked;
            _onRemove = onRemove;
        }

        public override int ItemCount => _items.Count;

        public void Bind(
            IReadOnlyList<TrackDescriptor> items,
            int currentIndex,
            bool isPlaying,
            Color accent,
            bool showCoeffs,
            IReadOnlyDictionary<string, SmartQueueTrackScore> scores)
        {
            var oldItems = _items;
            int oldCurIdx = _currentIndex;
            bool oldPlaying = _isPlaying;
            bool oldShowCoeffs = _showCoeffs;
            Color oldAccent = _accent;

            var newItems = items is IReadOnlyList<TrackDescriptor> list ? new List<TrackDescriptor>(list) : new List<TrackDescriptor>();
            var diff = DiffUtil.CalculateDiff(new DiffCallback(
                oldItems, newItems, oldCurIdx, currentIndex, oldPlaying, isPlaying, oldShowCoeffs, showCoeffs, oldAccent, accent));

            _items = newItems;
            _currentIndex = currentIndex;
            _isPlaying = isPlaying;
            _accent = accent;
            _showCoeffs = showCoeffs;
            _scores = scores;
            diff.DispatchUpdatesTo(this);
        }

        public override RecyclerView.ViewHolder OnCreateViewHolder(ViewGroup parent, int viewType)
        {
            float d = _ctx.Resources?.DisplayMetrics?.Density ?? 2.75f;
            int D(float v) => (int)MathF.Round(v * d);

            var root = new LinearLayout(_ctx) { Orientation = Orientation.Vertical, Clickable = true };
            root.SetPadding(D(10), D(8), D(8), D(8));
            root.LayoutParameters = new RecyclerView.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent)
            {
                LeftMargin = D(14),
                RightMargin = D(14),
                BottomMargin = D(4)
            };

            var top = new LinearLayout(_ctx) { Orientation = Orientation.Horizontal };
            top.SetGravity(GravityFlags.CenterVertical);

            var idxTv = new TextView(_ctx) { TextSize = 11f, Typeface = Typeface.Monospace, Gravity = GravityFlags.Center };
            idxTv.SetTextColor(ObsidianColors.TextDim);

            var eq = new EqualizerBarsView(_ctx) { Visibility = ViewStates.Gone };

            var cover = new ImageView(_ctx)
            {
                Background = ObsidianColors.RoundedRect(ObsidianColors.BgElevated, D(8)),
                ClipToOutline = true
            };
            cover.SetScaleType(ImageView.ScaleType.CenterCrop);

            var textCol = new LinearLayout(_ctx) { Orientation = Orientation.Vertical };
            var title = new TextView(_ctx) { TextSize = 13.5f, Typeface = Typeface.DefaultBold };
            title.SetSingleLine(true);
            title.Ellipsize = global::Android.Text.TextUtils.TruncateAt.End;
            var artist = new TextView(_ctx) { TextSize = 11f };
            artist.SetSingleLine(true);
            artist.Ellipsize = global::Android.Text.TextUtils.TruncateAt.End;
            artist.SetTextColor(ObsidianColors.TextMuted);
            textCol.AddView(title);
            textCol.AddView(artist);

            ImageView btnRemove = new(_ctx)
            {
                Clickable = true,
                Focusable = true,
                ContentDescription = "Удалить трек из очереди",
                Background = ObsidianUiFactory.WithRipple(null)
            };
            btnRemove.SetPadding(D(14), D(14), D(14), D(14));
            btnRemove.SetImageResource(Resource.Drawable.ic_close);

            top.AddView(idxTv, new LinearLayout.LayoutParams(D(24), ViewGroup.LayoutParams.WrapContent) { RightMargin = D(4) });
            top.AddView(eq, new LinearLayout.LayoutParams(D(13), D(12)) { RightMargin = D(6) });
            top.AddView(cover, new LinearLayout.LayoutParams(D(40), D(40)) { RightMargin = D(10) });
            top.AddView(textCol, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1f) { RightMargin = D(6) });
            top.AddView(btnRemove, new LinearLayout.LayoutParams(D(48), D(48)));

            var coeffTv = new TextView(_ctx)
            {
                TextSize = 9.8f,
                Typeface = Typeface.Monospace,
                Visibility = ViewStates.Gone
            };
            coeffTv.SetTextColor(ObsidianColors.TextMuted);
            coeffTv.SetPadding(D(28), D(5), D(4), 0);

            root.AddView(top);
            root.AddView(coeffTv);

            return new Holder(root, idxTv, eq, cover, title, artist, coeffTv, btnRemove);
        }

        public override void OnBindViewHolder(RecyclerView.ViewHolder holder, int position)
        {
            var h = (Holder)holder;
            float d = _ctx.Resources?.DisplayMetrics?.Density ?? 2.75f;
            int D(float v) => (int)MathF.Round(v * d);

            var tr = _items[position];
            bool isCurrent = position == _currentIndex;
            bool isPast = _currentIndex >= 0 && position < _currentIndex;

            h.Root.Background = isCurrent
                ? ObsidianColors.RoundedRect(ObsidianColors.WithAlpha(_accent, 34), D(12), ObsidianColors.WithAlpha(_accent, 110), Math.Max(1, D(1)))
                : ObsidianColors.RoundedRect(ObsidianColors.BgSurface, D(12));
            h.Root.Alpha = isPast ? 0.55f : 1.0f;

            h.Index.Visibility = isCurrent ? ViewStates.Gone : ViewStates.Visible;
            h.Index.Text = (position + 1).ToString(CultureInfo.InvariantCulture);
            h.Eq.Visibility = isCurrent ? ViewStates.Visible : ViewStates.Gone;
            if (isCurrent) h.Eq.Configure(_accent, _isPlaying);

            _svc.CoverArt.BindToImageView(h.Cover, tr, D(48));
            h.Title.Text = tr.Title;
            h.Title.SetTextColor(isCurrent ? _accent : ObsidianColors.TextPrimary);
            h.Artist.Text = $"{tr.Artist} · {tr.QualityBadge}";

            if (_showCoeffs && !isCurrent && _scores is not null && _scores.TryGetValue(tr.Id, out var sc))
            {
                h.Coeff.Visibility = ViewStates.Visible;
                string pen = sc.SkipPenalty > 0.01f ? $" · Скип −{sc.SkipPenalty:0.00}" : string.Empty;
                string artPen = sc.ArtistPenalty > 0.01f ? $" · Арт −{sc.ArtistPenalty:0.00}" : string.Empty;
                h.Coeff.Text = sc.HasAcousticProfile
                    ? $"Итог {sc.TotalScore:0.00} · Сес {sc.SessionSimilarity:0.00} · Якорь {sc.AnchorSimilarity:0.00} · BPM {sc.TempoEnergyScore:0.00} · Симп {sc.AffinityScore:+0.00;-0.00}{pen}{artPen}"
                    : $"Итог {sc.TotalScore:0.00} · без 128D профиля · Симп {sc.AffinityScore:+0.00;-0.00}{artPen}";
            }
            else if (isCurrent)
            {
                h.Coeff.Visibility = ViewStates.Visible;
                h.Coeff.Text = _svc.Playback.IsSmartOrderEnabled && tr.Section == MediaSection.Navidrome
                    ? "Сейчас играет · Выбор трека изменит умную очередь"
                    : "Сейчас играет";
                h.Coeff.SetTextColor(_accent);
            }
            else
            {
                h.Coeff.Visibility = ViewStates.Gone;
            }

            if (!isCurrent)
                h.Coeff.SetTextColor(ObsidianColors.TextMuted);

            h.Root.Click -= h.ClickHandler;
            h.ClickHandler = (_, _) =>
            {
                int pos = h.BindingAdapterPosition;
                if (pos >= 0 && pos < _items.Count)
                    _onClicked(pos);
            };
            h.Root.Click += h.ClickHandler;

            h.RemoveBtn.Click -= h.RemoveHandler;
            h.RemoveHandler = (_, _) =>
            {
                int pos = h.BindingAdapterPosition;
                if (pos >= 0 && pos < _items.Count)
                    _onRemove(pos);
            };
            h.RemoveBtn.Click += h.RemoveHandler;
        }

        private sealed class DiffCallback : DiffUtil.Callback
        {
            private readonly IReadOnlyList<TrackDescriptor> _oldItems;
            private readonly IReadOnlyList<TrackDescriptor> _newItems;
            private readonly int _oldCurIdx;
            private readonly int _newCurIdx;
            private readonly bool _oldPlaying;
            private readonly bool _newPlaying;
            private readonly bool _oldShowCoeffs;
            private readonly bool _newShowCoeffs;
            private readonly Color _oldAccent;
            private readonly Color _newAccent;

            public DiffCallback(
                IReadOnlyList<TrackDescriptor> oldItems,
                IReadOnlyList<TrackDescriptor> newItems,
                int oldCurIdx,
                int newCurIdx,
                bool oldPlaying,
                bool newPlaying,
                bool oldShowCoeffs,
                bool newShowCoeffs,
                Color oldAccent,
                Color newAccent)
            {
                _oldItems = oldItems;
                _newItems = newItems;
                _oldCurIdx = oldCurIdx;
                _newCurIdx = newCurIdx;
                _oldPlaying = oldPlaying;
                _newPlaying = newPlaying;
                _oldShowCoeffs = oldShowCoeffs;
                _newShowCoeffs = newShowCoeffs;
                _oldAccent = oldAccent;
                _newAccent = newAccent;
            }

            public override int OldListSize => _oldItems.Count;
            public override int NewListSize => _newItems.Count;

            public override bool AreItemsTheSame(int oldItemPosition, int newItemPosition)
                => _oldItems[oldItemPosition].Id == _newItems[newItemPosition].Id;

            public override bool AreContentsTheSame(int oldItemPosition, int newItemPosition)
            {
                if (oldItemPosition != newItemPosition)
                    return false;
                bool wasCur = oldItemPosition == _oldCurIdx;
                bool isCur = newItemPosition == _newCurIdx;
                if (wasCur != isCur)
                    return false;
                if (isCur && (_oldPlaying != _newPlaying || _oldAccent != _newAccent))
                    return false;
                if (_oldShowCoeffs != _newShowCoeffs)
                    return false;
                return _oldItems[oldItemPosition].Equals(_newItems[newItemPosition]);
            }
        }

        private sealed class Holder : RecyclerView.ViewHolder
        {
            public LinearLayout Root { get; }
            public TextView Index { get; }
            public EqualizerBarsView Eq { get; }
            public ImageView Cover { get; }
            public TextView Title { get; }
            public TextView Artist { get; }
            public TextView Coeff { get; }
            public ImageView RemoveBtn { get; }
            public EventHandler? ClickHandler { get; set; }
            public EventHandler? RemoveHandler { get; set; }

            public Holder(LinearLayout root, TextView idx, EqualizerBarsView eq, ImageView cov, TextView title, TextView artist, TextView coeff, ImageView rm)
                : base(root)
            {
                Root = root;
                Index = idx;
                Eq = eq;
                Cover = cov;
                Title = title;
                Artist = artist;
                Coeff = coeff;
                RemoveBtn = rm;
            }
        }
    }
}
