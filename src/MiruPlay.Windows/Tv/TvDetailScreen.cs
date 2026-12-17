using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Media;
using MiruPlay.Windows.Models;
using MiruPlay.Windows.Services;

namespace MiruPlay.Windows.Tv;

/// <summary>Full-bleed backdrop detail page: poster, metadata, actions and episode row.</summary>
public sealed class TvDetailScreen : TvScreenBase
{
    private readonly TvAppContext _context;
    private readonly TvShellWindow _shell;
    private Grid _root = new();
    private StackPanel _infoPanel = new();
    private StackPanel _episodePanel = new();
    private ScrollViewer _episodeScroller = new();
    private LibrarySeries _series;
    private TvZone? _actionZone;
    private TvZone? _episodeZone;
    private TvZone? _overlayZone;
    private FrameworkElement? _versionOverlay;
    private Button? _primaryButton;
    private Button? _rewatchButton;
    private Button? _favoriteChip;
    private bool _favorite;
    private bool _versionOverlayVisible;
    private string? _versionOverlayRestoreFocus;

    /// <summary>Test seam; production playback goes through the TV shell.</summary>
    internal Action<LibrarySeries, LibraryEpisode, bool>? PlaybackLauncher { get; set; }

    public TvDetailScreen(TvAppContext context, TvShellWindow shell, LibrarySeries series)
    {
        _context = context;
        _shell = shell;
        _series = context.FindSeries(series.Id) ?? series;
        TvTheme.Apply(this);
        Background = (Brush)FindResource("TvBackgroundBrush");
        Build();
    }

    public override TvScreenId Id => TvScreenId.Detail;

    public override string HintText => AppStrings.Get("tv.hint.detail");

    public override bool FocusInitial()
    {
        if (_actionZone is { Items.Count: > 0 })
        {
            FocusZone(_actionZone, 0);
            return true;
        }
        return base.FocusInitial();
    }

    public void DisposeScreen()
    {
        _context.LibraryChanged -= Context_LibraryChanged;
    }

    /// <summary>Refresh progress after leaving the player while the detail page stays on the stack.</summary>
    public void RefreshFromContext()
    {
        var refreshed = _context.FindSeries(_series.Id);
        if (refreshed is null) return;
        _series = refreshed;
        var memory = OnDeactivating();
        Build();
        if (memory is not null) RestoreFocus(memory);
        else FocusInitial();
    }

    private void Context_LibraryChanged(object? sender, EventArgs e)
    {
        if (!IsVisible) return;
        RefreshFromContext();
    }

    private void Build()
    {
        _context.LibraryChanged -= Context_LibraryChanged;
        _context.LibraryChanged += Context_LibraryChanged;
        _versionOverlayVisible = false;
        _versionOverlay = null;
        _overlayZone = null;
        _versionOverlayRestoreFocus = null;
        _root = new Grid();
        if (_series.PosterPath is { Length: > 0 })
        {
            var backdrop = new Image
            {
                Source = TvImages.Load(_series.PosterPath),
                Stretch = Stretch.UniformToFill,
                Opacity = 0.42,
            };
            RenderOptions.SetBitmapScalingMode(backdrop, BitmapScalingMode.HighQuality);
            _root.Children.Add(backdrop);
        }
        _root.Children.Add(new Border
        {
            Background = new LinearGradientBrush(
                new GradientStopCollection
                {
                    new(Color.FromArgb(0xF2, 0x0B, 0x0B, 0x0D), 0),
                    new(Color.FromArgb(0xD9, 0x0B, 0x0B, 0x0D), 0.55),
                    new(Color.FromArgb(0xFF, 0x0B, 0x0B, 0x0D), 1),
                },
                new Point(0, 0.3),
                new Point(1, 0.85)),
        });

        var layout = new Grid { Margin = new Thickness(64, 36, 64, 20) };
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.Children.Add(BuildInfoArea());
        var episodes = BuildEpisodesArea();
        Grid.SetRow(episodes, 1);
        layout.Children.Add(episodes);
        _root.Children.Add(layout);
        Content = _root;

        ClearZones();
        BuildZones();
    }

    private Grid BuildInfoArea()
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var posterBorder = new Border
        {
            Width = 270,
            Height = 405,
            CornerRadius = new CornerRadius(12),
            Background = (Brush)FindResource("TvSurfaceAltBrush"),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 4, 48, 0),
        };
        var poster = new Image { Source = TvImages.Load(_series.PosterPath), Stretch = Stretch.UniformToFill };
        RenderOptions.SetBitmapScalingMode(poster, BitmapScalingMode.HighQuality);
        posterBorder.Child = poster;
        grid.Children.Add(posterBorder);

        _infoPanel = new StackPanel { VerticalAlignment = VerticalAlignment.Top, MaxWidth = 1120 };
        _infoPanel.Children.Add(new TextBlock
        {
            Text = _series.Title,
            FontSize = 44,
            FontWeight = FontWeights.Bold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        if (!string.IsNullOrWhiteSpace(_series.OriginalTitle) && _series.OriginalTitle != _series.Title)
        {
            _infoPanel.Children.Add(new TextBlock
            {
                Text = _series.OriginalTitle,
                FontSize = 21,
                Margin = new Thickness(0, 4, 0, 0),
                Foreground = (Brush)FindResource("TvTextMutedBrush"),
            });
        }
        _infoPanel.Children.Add(new TextBlock
        {
            Text = TvPresentation.MetadataLine(_series),
            FontSize = 18,
            Margin = new Thickness(0, 14, 0, 0),
            Foreground = (Brush)FindResource("TvTextSecondaryBrush"),
        });
        _infoPanel.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(_series.Summary) ? AppStrings.Get("tv.detail.noSummary") : _series.Summary,
            FontSize = 18,
            LineHeight = 27,
            Margin = new Thickness(0, 18, 0, 0),
            MaxHeight = 118,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)FindResource("TvTextSecondaryBrush"),
        });

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 26, 0, 0) };
        var resumeEpisode = TvAppContext.ResumeEpisode(_series);
        _primaryButton = new Button
        {
            Content = AppStrings.Get(IsInProgress(resumeEpisode) ? "tv.detail.resume" : "tv.detail.play"),
            Style = TvTheme.Style(this, "TvPrimaryButton"),
            FocusVisualStyle = null,
            Margin = new Thickness(0, 0, 14, 0),
        };
        _primaryButton.Click += (_, _) =>
        {
            if (resumeEpisode is null) return;
            StartPlayback(resumeEpisode, resume: IsInProgress(resumeEpisode));
        };
        _rewatchButton = new Button
        {
            Content = AppStrings.Get("tv.detail.fromStart"),
            Style = TvTheme.Style(this, "TvSecondaryButton"),
            FocusVisualStyle = null,
            Margin = new Thickness(0, 0, 14, 0),
        };
        _rewatchButton.Click += (_, _) =>
        {
            var episode = TvAppContext.FirstEpisode(_series);
            if (episode is not null) StartPlayback(episode, resume: false);
        };
        _favoriteChip = new Button
        {
            Content = AppStrings.Get("tv.detail.favorite"),
            Style = TvTheme.Style(this, "TvChipButton"),
            FocusVisualStyle = null,
            Margin = new Thickness(0, 4, 0, 4),
        };
        _favoriteChip.Click += (_, _) =>
        {
            _favorite = !_favorite;
            _favoriteChip.Content = AppStrings.Get(_favorite ? "tv.detail.favorited" : "tv.detail.favorite");
            _shell.ShowToast(AppStrings.Get(_favorite ? "tv.detail.favoriteOn" : "tv.detail.favoriteOff"));
        };
        actions.Children.Add(_primaryButton);
        actions.Children.Add(_rewatchButton);
        actions.Children.Add(_favoriteChip);
        _infoPanel.Children.Add(actions);
        Grid.SetColumn(_infoPanel, 1);
        grid.Children.Add(_infoPanel);
        return grid;
    }

    private StackPanel BuildEpisodesArea()
    {
        var panel = new StackPanel { Margin = new Thickness(0, 24, 0, 0) };
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var title = new TextBlock
        {
            Text = AppStrings.Get("tv.detail.episodes"),
            FontSize = 24,
            FontWeight = FontWeights.SemiBold,
        };
        header.Children.Add(title);
        var count = new TextBlock
        {
            Text = AppStrings.Get("tv.detail.episodeCount", _series.Episodes.Count),
            FontSize = 16,
            Foreground = (Brush)FindResource("TvTextMutedBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(count, 1);
        header.Children.Add(count);
        panel.Children.Add(header);

        _episodeScroller = new ScrollViewer
        {
            Style = TvTheme.Style(this, "TvScrollViewerStyle"),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Margin = new Thickness(0, 14, 0, 4),
        };
        _episodePanel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6, 6, 6, 6) };
        foreach (var season in _series.Seasons)
        {
            foreach (var group in season.Groups)
            {
                var episode = group.DefaultEpisode;
                var representative = TvEpisodeVersions.Representative(group);
                var card = new TvEpisodeCard
                {
                    Style = TvTheme.Style(this, "TvEpisodeCardStyle"),
                    NumberText = group.DisplayNumber,
                    TitleText = episode.DisplayTitle,
                    SubtitleText = BuildEpisodeSubtitle(group),
                    ProgressPercent = representative.ProgressPercent,
                    ShowProgress = representative.IsInProgress,
                    IsWatched = TvEpisodeVersions.IsWatched(group),
                    IsCurrent = representative.IsInProgress,
                    Margin = new Thickness(0, 0, 16, 0),
                };
                var captured = group;
                card.Click += (_, _) => PlayGroup(captured);
                _episodePanel.Children.Add(card);
            }
        }
        _episodeScroller.Content = _episodePanel;
        panel.Children.Add(_episodeScroller);
        return panel;
    }

    private static string BuildEpisodeSubtitle(LibraryEpisodeGroup group)
    {
        if (group.HasVersions) return AppStrings.Get("tv.detail.versions", group.Versions.Count);
        return group.DefaultEpisode.IsCompleted
            ? AppStrings.Get("tv.detail.watched")
            : group.DefaultEpisode.IsInProgress
                ? TvPresentation.EpisodeProgressText(group.DefaultEpisode)
                : string.Empty;
    }

    private void PlayGroup(LibraryEpisodeGroup group)
    {
        if (!group.HasVersions)
        {
            var episode = group.DefaultEpisode;
            StartPlayback(episode, resume: episode.IsInProgress);
            return;
        }
        ShowVersionChooser(group);
    }

    private void StartPlayback(LibraryEpisode episode, bool resume)
    {
        if (PlaybackLauncher is not null) PlaybackLauncher(_series, episode, resume);
        else _shell.StartPlayback(_series, episode, resume);
    }

    private void BuildZones()
    {
        var actions = new List<FrameworkElement>();
        if (_primaryButton is not null) actions.Add(_primaryButton);
        if (_rewatchButton is not null) actions.Add(_rewatchButton);
        if (_favoriteChip is not null) actions.Add(_favoriteChip);
        _actionZone = new TvZone("actions", TvZoneKind.Horizontal, actions);
        var cards = _episodePanel.Children.Cast<FrameworkElement>().ToList();
        _episodeZone = new TvZone(
            "episodes",
            TvZoneKind.Horizontal,
            cards,
            onFocusChanged: index => BringEpisodeIntoView(index));
        RegisterZones(_actionZone, _episodeZone);
    }

    private void BringEpisodeIntoView(int index)
    {
        if (index < 0 || index >= _episodePanel.Children.Count) return;
        var card = (FrameworkElement)_episodePanel.Children[index];
        card.BringIntoView();
        if (!_episodeScroller.IsAncestorOf(card)) return;
        try
        {
            var transform = card.TransformToAncestor(_episodeScroller);
            var bounds = transform.TransformBounds(new Rect(0, 0, card.ActualWidth, card.ActualHeight));
            if (bounds.Right > _episodeScroller.ViewportWidth)
                _episodeScroller.ScrollToHorizontalOffset(_episodeScroller.HorizontalOffset + bounds.Right - _episodeScroller.ViewportWidth + 40);
            else if (bounds.Left < 0)
                _episodeScroller.ScrollToHorizontalOffset(_episodeScroller.HorizontalOffset + bounds.Left - 40);
        }
        catch (InvalidOperationException)
        {
            // Visual tree is rebuilding; BringIntoView above is the safe fallback.
        }
    }

    private static bool IsInProgress(LibraryEpisode? episode) => episode is { IsInProgress: true };

    private void ShowVersionChooser(LibraryEpisodeGroup group)
    {
        if (_versionOverlayVisible || group.Versions.Count <= 1) return;
        _versionOverlayRestoreFocus = OnDeactivating();
        _versionOverlayVisible = true;
        var panel = new StackPanel { Margin = new Thickness(8) };
        panel.Children.Add(new TextBlock
        {
            Text = AppStrings.Get("tv.detail.versionPickTitle", group.DisplayNumber),
            FontSize = 28,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 6),
        });
        var episodeTitle = group.DefaultEpisode.DisplayTitle;
        if (!string.IsNullOrWhiteSpace(episodeTitle))
        {
            panel.Children.Add(new TextBlock
            {
                Text = episodeTitle,
                FontSize = 17,
                Foreground = (Brush)FindResource("TvTextSecondaryBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 0, 0, 18),
            });
        }
        var buttons = new List<FrameworkElement>();
        foreach (var version in group.Versions)
        {
            var meta = TvEpisodeVersions.ChoiceMeta(version);
            var content = new StackPanel();
            content.Children.Add(new TextBlock
            {
                Text = version.FileName,
                FontSize = 20,
                FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)FindResource("TvTextBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            var location = TvEpisodeVersions.ChoiceLocation(version);
            if (location.Length > 0)
            {
                content.Children.Add(new TextBlock
                {
                    Text = location,
                    FontSize = 14,
                    Margin = new Thickness(0, 5, 0, 0),
                    Foreground = (Brush)FindResource("TvTextSecondaryBrush"),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
            }
            if (meta.Length > 0)
            {
                content.Children.Add(new TextBlock
                {
                    Text = meta,
                    FontSize = 14,
                    Margin = new Thickness(0, 3, 0, 0),
                    Foreground = (Brush)FindResource("TvTextMutedBrush"),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
            }
            var button = new Button
            {
                Content = content,
                Style = TvTheme.Style(this, "TvVersionOptionButton"),
                FocusVisualStyle = null,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(0, 0, 0, 10),
            };
            AutomationProperties.SetName(button, TvEpisodeVersions.ChoiceAccessibleName(group, version));
            var captured = version;
            button.Click += (_, _) =>
            {
                HideVersionChooser(restoreFocus: false);
                StartPlayback(captured, resume: captured.IsInProgress);
            };
            panel.Children.Add(button);
            buttons.Add(button);
        }
        var maxHeight = _root.ActualHeight > 0 ? Math.Max(360, _root.ActualHeight - 150) : 640;
        var width = _root.ActualWidth > 0 ? Math.Min(900, Math.Max(600, _root.ActualWidth - 160)) : 860;
        var card = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xF7, 0x12, 0x12, 0x17)),
            BorderBrush = (Brush)FindResource("TvBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(30, 26, 30, 18),
            Width = width,
            MaxHeight = maxHeight,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = new ScrollViewer
            {
                Content = panel,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Focusable = false,
            },
        };
        var scrim = new Grid { Background = new SolidColorBrush(Color.FromArgb(0xB0, 0, 0, 0)) };
        scrim.Children.Add(card);
        _versionOverlay = scrim;
        _root.Children.Add(scrim);
        _overlayZone = new TvZone("versions", TvZoneKind.Vertical, buttons);
        RegisterZone(_overlayZone);
        FocusZone(_overlayZone, TvEpisodeVersions.InitialChoiceIndex(group));
    }

    private void HideVersionChooser(bool restoreFocus = true)
    {
        if (!_versionOverlayVisible) return;
        _versionOverlayVisible = false;
        if (_versionOverlay is not null) _root.Children.Remove(_versionOverlay);
        _versionOverlay = null;
        if (_overlayZone is not null) UnregisterZone(_overlayZone);
        _overlayZone = null;
        if (!restoreFocus)
        {
            ClearActiveFocus();
            return;
        }
        var restoreKey = _versionOverlayRestoreFocus;
        _versionOverlayRestoreFocus = null;
        if (restoreKey is not null && RestoreFocus(restoreKey)) return;
        if (_actionZone is { Items.Count: > 0 }) FocusZone(_actionZone, 0);
    }

    public override bool HandleAction(TvInputAction action)
    {
        if (_versionOverlayVisible)
        {
            if (action == TvInputAction.Back) return false;
            base.HandleAction(action);
            return true;
        }
        return base.HandleAction(action);
    }

    public override bool HandleBack()
    {
        if (!_versionOverlayVisible) return false;
        HideVersionChooser();
        return true;
    }

    protected override bool OnMoveOutOfZone(TvInputAction direction)
    {
        if (direction == TvInputAction.Down && ActiveZone == _actionZone)
        {
            if (_episodeZone is { Items.Count: > 0 }) FocusZone(_episodeZone, 0);
            return true;
        }
        if (direction == TvInputAction.Up && ActiveZone == _episodeZone)
        {
            FocusZone(_actionZone!, 0);
            return true;
        }
        return false;
    }
}
