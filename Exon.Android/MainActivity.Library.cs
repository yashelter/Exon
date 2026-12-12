using Android.Views;
using Android.Widget;
using AndroidX.RecyclerView.Widget;
using Exon.Android.Diagnostics;
using Exon.Android.UI.Obsidian;
using Exon.Core.Domain;
using ProgressMap = System.Collections.Generic.Dictionary<string, (long LastPositionMs, long DurationMs, bool IsFullyWatched)>;

namespace Exon.Android;

public sealed partial class MainActivity
{
    private const int SEARCH_DELAY_MS = 200;
    private const int PAGE_TRANSITION_MS = 160;
    private const int PAGE_SWIPE_EDGE_DP = 28;
    private CancellationTokenSource? _listRequest;
    private HorizontalScrollView _filterStrip = null!;
    private readonly List<TextView> _filters = new();
    private int _filterIndex;
    private SortMode _sort;
    private string? _previousPlaylistId;

    private enum SortMode { Title, Artist, Album, Recent, Plays }

    private sealed record LibraryPage(IReadOnlyList<TrackDescriptor> Tracks, IReadOnlyList<TrackDescriptor> Favorites,
        IReadOnlyList<PlaylistSummary>? Playlists, IReadOnlyList<TrackDescriptor> PlaylistTracks,
        ProgressMap? Progress, int[] Counts);

    private bool IsSwipeableRow(MotionEvent ev)
    {
        RecyclerView recycler = _currentSubTab switch
        {
            SubTab.Favorites => _page1Recycler,
            SubTab.Playlists => _page2Recycler,
            _ => _page0Recycler
        };
        int[] location = new int[2];
        recycler.GetLocationOnScreen(location);
        float x = ev.RawX - location[0];
        int edge = Dp(PAGE_SWIPE_EDGE_DP);
        if (x < edge || x > recycler.Width - edge)
        {
            return false;
        }
        View? row = recycler.FindChildViewUnder(x, ev.RawY - location[1]);
        return row is not null && recycler.GetAdapter() is TrackListAdapter adapter
            && adapter.TrackAt(recycler.GetChildAdapterPosition(row)) is not null;
    }

    private void BuildFilters()
    {
        _filterStrip = new HorizontalScrollView(this) { HorizontalScrollBarEnabled = false };
        LinearLayout row = new(this) { Orientation = Orientation.Horizontal };
        row.SetPadding(Dp(12), 0, Dp(12), 0);
        (FrameLayout sort, _, int touch) = ObsidianUiFactory.CreateCircleIconButton(this, Resource.Drawable.ic_sort,
            34, 18, contentDescription: "Сортировка");
        sort.Click += (_, _) => ObsidianUiFactory.ShowChoices(this, "Сортировать по",
            ["Названию", "Исполнителю", "Альбому", "Дате добавления", "Прослушиваниям"], choice =>
            {
                _sort = (SortMode)choice;
                RefreshListContent();
            });
        row.AddView(sort, new LinearLayout.LayoutParams(touch, touch));
        foreach (string name in new[] { "Все", "Скачано", "Облако", "Недосмотренные" })
        {
            TextView chip = MakeFilterChip(name, name);
            int index = _filters.Count;
            chip.Click += (_, _) =>
            {
                _filterIndex = index;
                RefreshListContent();
            };
            _filters.Add(chip);
            row.AddView(chip, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, touch) { RightMargin = Dp(6) });
        }
        _filterStrip.AddView(row);
        _page0Container.AddView(_filterStrip);
    }

    private LibraryPage QueryLibrary(MediaSection section, string query, string? playlistId, int filter,
        SortMode sort, CancellationToken cancellationToken)
    {
        IReadOnlyList<TrackDescriptor> all = _svc.Database.GetTracks(section, searchQuery: query, newestFirst: sort == SortMode.Recent, cancellationToken: cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        ProgressMap? progress = section == MediaSection.YouTube ? _svc.Database.GetAllYouTubeProgressMap() : null;
        IReadOnlyList<PlaylistSummary>? playlists = playlistId is null ? _svc.Database.GetPlaylists(section, cancellationToken) : null;
        IReadOnlyList<TrackDescriptor> playlistTracks = playlistId is not null
            ? _svc.Database.GetPlaylistDetail(playlistId)?.Tracks ?? [] : [];
        IEnumerable<TrackDescriptor> sorted = sort switch
        {
            SortMode.Artist => all.OrderBy(t => t.Artist, StringComparer.CurrentCultureIgnoreCase),
            SortMode.Album => all.OrderBy(t => t.Album, StringComparer.CurrentCultureIgnoreCase),
            SortMode.Plays => all.OrderByDescending(t => t.PlayCount),
            _ => all
        };
        int[] counts = new int[4];
        List<TrackDescriptor> tracks = new(all.Count);
        List<TrackDescriptor> favorites = new();
        foreach (TrackDescriptor track in sorted)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (track.IsFavorite)
            {
                favorites.Add(track);
            }
            bool first = section == MediaSection.YouTube ? track.HasLocalVideo : track.IsDownloadedLocally;
            bool pending = progress is not null && progress.TryGetValue(track.Id, out (long LastPositionMs, long DurationMs, bool IsFullyWatched) state)
                && !state.IsFullyWatched;
            counts[0]++;
            counts[first ? 1 : 2]++;
            if (pending)
            {
                counts[3]++;
            }
            if (filter == 0 || filter == (first ? 1 : 2) || filter == 3 && pending)
            {
                tracks.Add(track);
            }
        }
        if (!string.IsNullOrWhiteSpace(query))
        {
            playlists = playlists?.Where(p => p.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
            HashSet<string> matching = all.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
            playlistTracks = playlistTracks.Where(t => matching.Contains(t.Id)).ToList();
        }
        return new LibraryPage(tracks, favorites, playlists, playlistTracks, progress, counts);
    }

    private void RefreshListContent(bool debounce = false)
    {
        _listRequest?.Cancel();
        _listRequest?.Dispose();
        _listRequest = new CancellationTokenSource();
        _ = RefreshListContentAsync(debounce, _listRequest.Token);
    }

    private async Task RefreshListContentAsync(bool debounce, CancellationToken cancellationToken)
    {
        try
        {
            if (debounce)
            {
                await Task.Delay(SEARCH_DELAY_MS, cancellationToken);
            }
            MediaSection section = _svc.Playback.ActiveSection;
            PlaylistSummary? playlist = _openedPlaylist;
            string query = _searchFilter.Trim();
            SortMode sort = _sort;
            int filter = _filterIndex;
            LibraryPage page = await Task.Run(() => QueryLibrary(section, query, playlist?.Id, filter, sort, cancellationToken),
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (section != _svc.Playback.ActiveSection || IsDestroyed)
            {
                return;
            }

            bool youtube = section == MediaSection.YouTube;
            string[] labels = youtube ? ["Все", "Видео", "Только звук", "Недосмотренные"] : ["Все", "Скачано", "Облако"];
            for (int i = 0; i < _filters.Count; i++)
            {
                TextView chip = _filters[i];
                chip.Visibility = i < labels.Length ? ViewStates.Visible : ViewStates.Gone;
                if (i < labels.Length)
                {
                    chip.Text = $"{labels[i]} · {page.Counts[i]}";
                    chip.ContentDescription = chip.Text;
                    StyleFilterChip(chip, i == filter, ObsidianColors.ForSection(section));
                }
            }

            _btnPlaylistBack.Visibility = playlist is null ? ViewStates.Gone : ViewStates.Visible;
            _playlistToolbarTitle.Text = playlist?.Name ?? "Плейлисты";
            _playlistToolbarSub.Text = playlist is null ? GetSectionDisplayName(section)
                : $"{page.PlaylistTracks.Count} треков · {FormatDuration(playlist.TotalDuration)}";
            _btnPlaylistAction.Text = playlist is null ? "Создать" : youtube ? "Играть" : "Офлайн";
            StyleFilterChip(_btnPlaylistAction, true, ObsidianColors.ForSection(section));

            string? activeId = _svc.Playback.CurrentTrack?.Id;
            bool playing = _svc.Playback.GetLiveProgress().IsPlaying;
            string noResults = "Ничего не найдено\nСбросить поиск";
            Action clear = () => ToggleSearchDrawer(false);
            string empty = youtube ? "Нет загрузок\nОткрыть браузер YouTube"
                : _svc.Navidrome.IsConfigured ? "Нет треков\nСинхронизировать библиотеку" : "Подключить Navidrome";
            Action action = youtube ? OnPrimarySectionActionClicked : TriggerNavidromeSyncFromSettings;
            if (filter != 0)
            {
                empty = "Нет подходящих треков\nПоказать все";
                action = () =>
                {
                    _filterIndex = 0;
                    RefreshListContent();
                };
            }
            bool searching = query.Length > 0;
            await Task.WhenAll(
                _page0Adapter.BindAsync(section, page.Tracks, null, activeId, playing, page.Progress,
                    searching ? noResults : empty, searching ? clear : action, cancellationToken),
                _page1Adapter.BindAsync(section, page.Favorites, null, activeId, playing, page.Progress,
                    searching ? noResults : "В избранном пока пусто\nПерейти к трекам",
                    searching ? clear : () => _tabPager.AnimateToPage(0), cancellationToken),
                _page2Adapter.BindAsync(section, page.PlaylistTracks, page.Playlists, activeId, playing, page.Progress,
                    searching ? noResults : playlist is null ? "Создать первый плейлист" : "Плейлист пуст\nПерейти к трекам",
                    searching ? clear : playlist is null ? () => ShowCreatePlaylistDialog(section) : () => _tabPager.AnimateToPage(0),
                    cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();
            if (playlist?.Id != _previousPlaylistId)
            {
                _previousPlaylistId = playlist?.Id;
                _page2Recycler.ScrollToPosition(0);
                AnimatePage(_page2Recycler, playlist is null ? -1 : 1);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            ExonLog.Error("Library", "Could not load library rows.", ex);
            ShowToast("Не удалось загрузить список треков");
        }
    }

    private void AnimatePage(View page, int direction = 0)
    {
        page.Alpha = 0f;
        page.TranslationX = direction * Dp(16);
        page.TranslationY = direction == 0 ? Dp(10) : 0f;
        page.Animate()!.Alpha(1f).TranslationX(0).TranslationY(0).SetDuration(PAGE_TRANSITION_MS).Start();
    }
}
