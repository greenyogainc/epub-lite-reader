using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;

namespace EpubLiteReader;

public partial class MainWindow : Window
{
    private EpubDoc? _doc;
    private ViewMode _mode = ViewMode.Single;
    private int _spineIndex;

    /// <summary>Scroll position as a fraction inside the current spine item.</summary>
    private double _scrollFraction;

    private DisplaySettings _display = new();
    private BookState? _bookState;
    private AppSettings _appSettings = new();

    private ReadingHost? _left;
    private ReadingHost? _right;
    private bool _hostsReady;

    private bool _fullscreen;
    private WindowState _preFsState;
    private WindowStyle _preFsStyle;

    private enum ChapterLoadState { NotLoaded, Loading, Loaded, Empty }

    private bool _chapterPaneVisible;
    private bool _preFsChapterVisible;
    private GridLength _chapterPaneWidth = new(270);
    private ChapterLoadState _chapterState = ChapterLoadState.NotLoaded;
    private List<ChapterItem>? _chapterRoots;
    private List<ChapterItem> _navigableChapters = new();
    private ChapterItem? _selectedChapter;
    private bool _suppressChapterNav;
    private bool _suppressModeEvents;

    private readonly DispatcherTimer _saveTimer;
    private List<(int SpineIndex, int Offset, string Snippet)> _searchHits = new();
    private int _searchHitIndex = -1;
    private string? _searchHitsQuery;

    private CancellationTokenSource? _openCts;
    private bool _closed;

    // Read-only views for the window test suite, which awaits real work instead of polling.
    internal EpubDoc? CurrentDoc => _doc;
    internal ReadingHost? LeftHost => _left;
    internal ReadingHost? RightHost => _right;
    internal bool HostsReady => _hostsReady;
    internal BookState? CurrentBookState => _bookState;
    internal DisplaySettings CurrentDisplay => _display;
    internal ViewMode CurrentMode => _mode;
    internal int CurrentSpine => _spineIndex;
    internal double CurrentFraction => _scrollFraction;
    internal bool IsFullscreen => _fullscreen;
    internal bool IsChapterPaneVisible => _chapterPaneVisible;

    public MainWindow()
    {
        InitializeComponent();
        Strings.ApplyFlowDirection(this);

        _appSettings = BookStateStore.LoadAppSettings();
        _display = _appSettings.Defaults.Clone();
        // Honor any previously saved size, clamped into [minimum, virtual screen]
        // rather than discarded — a layout saved below the new minimum snaps up
        // to the floor instead of silently reverting to the default size.
        // Max-then-Min (not Math.Clamp) so a pathologically tiny virtual screen
        // can never make min > max and throw at startup.
        if (_appSettings.WindowWidth is double w && w > 0)
            Width = Math.Max(MinWidth, Math.Min(w, SystemParameters.VirtualScreenWidth));
        if (_appSettings.WindowHeight is double h && h > 0)
            Height = Math.Max(MinHeight, Math.Min(h, SystemParameters.VirtualScreenHeight));

        PageCountText.Text = string.Format(Strings.Get("ChapterCountFormat"), 0);

        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); PersistBookState(); };

        Loaded += MainWindow_Loaded;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            _left = new ReadingHost(WebLeft, "left");
            _right = new ReadingHost(WebRight, "right");
            await _left.EnsureReadyAsync();
            await _right.EnsureReadyAsync();
            _left.MessageReceived += OnHostMessage;
            _right.MessageReceived += OnHostMessage;
            _hostsReady = true;

            // Reclaim extract roots left by a crash, a kill, or a delete that lost a
            // race with the WebView's file handles. Best effort, off the UI thread.
            _ = Task.Run(() => EpubDoc.SweepOrphanedExtracts(EpubDoc.ExtractBaseDir, EpubDoc.LegacyExtractMaxAge));

            var startupFile = ((App)Application.Current).StartupFile;
            if (startupFile is not null)
                await OpenFileAsync(startupFile);
            WriteAutomationState();
        }
        catch (Exception ex)
        {
            App.LogError(ex);
            Strings.ShowError(this, ex.Message);
        }
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _openCts?.Cancel();
        _saveTimer.Stop();
        PersistBookState();
        _appSettings.Defaults = _display.Clone();
        _appSettings.WindowWidth = Width;
        _appSettings.WindowHeight = Height;
        BookStateStore.SaveAppSettings(_appSettings);
        _doc?.Dispose();
        _closed = true;
    }

    // ---------- File ----------

    private void Open_Click(object sender, RoutedEventArgs e) => _ = ShowOpenDialogAsync();

    private void OpenSample_Click(object sender, RoutedEventArgs e) =>
        _ = OpenFileAsync(Path.Combine(AppContext.BaseDirectory, "Assets", "sample.epub"));

    private async Task ShowOpenDialogAsync()
    {
        var dlg = new OpenFileDialog
        {
            Filter = Strings.Get("OpenFileDialogFilter"),
            Title = Strings.Get("OpenFileDialogTitle")
        };
        if (dlg.ShowDialog() == true)
            await OpenFileAsync(dlg.FileName);
    }

    internal async Task OpenFileAsync(string path)
    {
        if (!_hostsReady) return;

        // A newer open supersedes any open still in flight.
        _openCts?.Cancel();
        var cts = new CancellationTokenSource();
        _openCts = cts;

        var prevChapterState = _chapterState;
        PersistBookState();

        _chapterState = ChapterLoadState.Loading;
        ShowChapterState(_chapterState);

        EpubDoc? doc = null;
        EpubDoc? old = null;
        // Explicit commit tracking: on the very first open of a session _doc is
        // still null, so if the replacement also fails before the commit point
        // (doc is null too), ReferenceEquals(doc, _doc) would read as "committed"
        // (null == null) even though nothing was - a bool set only at the actual
        // commit point cannot be fooled by that coincidence.
        var committed = false;
        try
        {
            var untitled = Strings.Get("UntitledChapter");
            var sectionFormat = Strings.Get("ContinuousSectionTitleFormat");
            List<ChapterItem> chapters;
            (doc, chapters) = await EpubDoc.OpenWithChaptersAsync(path, untitled, sectionFormat, cts.Token);
            cts.Token.ThrowIfCancellationRequested();

            // Commit point: the replacement opened successfully, so the previous
            // document can now be released and every piece of UI switched over.
            old = _doc;
            _doc = doc;
            committed = true;
            if (doc.SkippedEntries.Count > 0)
                App.LogError(new InvalidOperationException(
                    $"Skipped {doc.SkippedEntries.Count} unsafe, colliding, or oversized entries while extracting \"{path}\"."));

            _chapterRoots = chapters;
            _navigableChapters = FlattenNavigable(chapters);
            _chapterState = chapters.Count == 0 ? ChapterLoadState.Empty : ChapterLoadState.Loaded;
            ChapterTree.ItemsSource = chapters;
            ShowChapterState(_chapterState);
            _selectedChapter = null;

            _searchHits.Clear();
            _searchHitsQuery = null;
            _searchHitIndex = -1;
            SearchStatus.Text = "";

            _bookState = BookStateStore.LoadBook(doc.BookId) ?? new BookState
            {
                BookId = doc.BookId,
                FilePath = path,
                Display = _appSettings.Defaults.Clone()
            };
            _bookState.FilePath = path;
            _display = _bookState.Display.Clone();
            _spineIndex = Math.Clamp(_bookState.SpineIndex, 0, Math.Max(0, doc.SpineCount - 1));
            _scrollFraction = Math.Clamp(_bookState.ScrollFraction, 0, 1);
            _mode = _display.ViewMode;

            // Migration: in ≤1.0.3 (SchemaVersion 0) a continuous-mode
            // ScrollFraction was a whole-document fraction paired with a stale
            // spine index. Interpreting it as a within-spine fraction now would
            // jump to the wrong place, so resume at the saved chapter's top
            // instead. Newer states (v1) carry a coherent within-spine value.
            if (_bookState.SchemaVersion < 1 && _mode == ViewMode.Continuous)
                _scrollFraction = 0;

            UpdateModeRadios(_mode);

            Title = string.Format(Strings.Get("MainWindowTitleFormat"), doc.Title, Strings.Get("AppTitle"));
            MetaText.Text = string.IsNullOrWhiteSpace(doc.Author)
                ? doc.Title
                : string.Format(Strings.Get("MetadataFormat"), doc.Title, doc.Author);
            EmptyState.Visibility = Visibility.Collapsed;
            ReaderGrid.Visibility = Visibility.Visible;
            PageCountText.Text = string.Format(Strings.Get("ChapterCountFormat"), doc.SpineCount);
            RefreshBookmarksUi();

            await RequestViewAsync(new ViewRequest(_mode, _spineIndex, null, _scrollFraction, RestoreScroll: true));

            // Dispose the previous document only after the hosts have switched to the
            // new extract root; deleting it at the commit point races in-flight
            // resource loads that still resolve against the old root (transient 404
            // flicker).
            old?.Dispose();
            old = null;
        }
        catch (OperationCanceledException) when (!committed)
        {
            // Superseded by a newer open (cancelled while parsing, or right after, with
            // no await before the commit point); that open owns the UI now. The
            // replacement was never committed, so only it needs disposing.
            doc?.Dispose();
        }
        catch (EpubNoReadableContentException ex)
        {
            // Thrown before the commit point, so nothing was swapped in.
            App.LogError(ex);
            _chapterState = prevChapterState;
            ShowChapterState(_chapterState);
            Strings.ShowError(this, Strings.Get("NoReadableContent"));
        }
        catch (Exception ex)
        {
            App.LogError(ex);
            if (!committed)
            {
                // Not committed: tear down the failed replacement and restore the
                // previous book's chapter-pane state, exactly as if this open never
                // started.
                doc?.Dispose();
                _chapterState = prevChapterState;
                ShowChapterState(_chapterState);
            }
            // else: committed - the failure happened after the commit point, so the
            // new book is already live in the UI. Leave it alone: do not dispose the
            // committed document and do not revert the chapter state. The finally
            // block's old?.Dispose() still releases the book _doc replaced.
            Strings.ShowError(this, string.Format(Strings.Get("OpenFileErrorMessage"), path, ex.Message));
        }
        finally
        {
            // Failure after the commit point still replaced _doc; release the old
            // document here so its extract root cannot leak.
            old?.Dispose();
            if (ReferenceEquals(_openCts, cts))
                _openCts = null;
            cts.Dispose();
            WriteAutomationState();
        }
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = HasEpub(e) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            var epub = files.FirstOrDefault(f => f.EndsWith(".epub", StringComparison.OrdinalIgnoreCase));
            if (epub is not null)
                await OpenFileAsync(epub);
        }
    }

    private static bool HasEpub(DragEventArgs e) =>
        e.Data.GetData(DataFormats.FileDrop) is string[] files &&
        files.Any(f => f.EndsWith(".epub", StringComparison.OrdinalIgnoreCase));

    // ---------- View requests ----------
    //
    // All document navigation funnels through a latest-request-wins pump: requests
    // made while one is executing replace any still-pending request instead of
    // being dropped, so rapid mode/page changes always settle on the last one.

    private sealed record ViewRequest(ViewMode Mode, int Spine, string? Anchor, double Fraction, bool RestoreScroll);

    private ViewRequest? _pendingView;
    private Task? _viewPump;

    private Task RequestViewAsync(ViewRequest request)
    {
        _pendingView = request;
        if (_viewPump is null || _viewPump.IsCompleted)
            _viewPump = RunViewPumpAsync();
        return _viewPump;
    }

    internal Task WhenNavIdleAsync() => _viewPump ?? Task.CompletedTask;

    private async Task RunViewPumpAsync()
    {
        // Each request is isolated: a failed navigation must not abandon a
        // newer request still queued behind it, nor strand navIdle.
        while (_pendingView is { } request)
        {
            _pendingView = null;
            try
            {
                await ExecuteViewAsync(request);
            }
            catch (Exception ex)
            {
                App.LogError(ex);
            }
        }
        // This pump's own task is still marked running inside this method, so
        // idleness is stated explicitly: the queue is drained.
        WriteAutomationState(navIdleOverride: true);
    }

    /// <summary>Facing pairs: [0], [1,2], [3,4], …</summary>
    private static int FacingGroupStart(int spine) => spine == 0 ? 0 : (spine % 2 == 1 ? spine : spine - 1);

    private async Task ExecuteViewAsync(ViewRequest request)
    {
        // Snapshot the target document: a book opened while this navigation is
        // parked on an await must not have its (now-disposed) files rendered.
        // If _doc has been swapped, the newer open has already queued its own
        // request into this same pump, so bail and let that run.
        var doc = _doc;
        if (doc is null || _left is null || _right is null) return;

        _mode = request.Mode;
        _spineIndex = Math.Clamp(request.Spine, 0, Math.Max(0, doc.SpineCount - 1));
        _scrollFraction = request.RestoreScroll ? Math.Clamp(request.Fraction, 0, 1) : 0;
        UpdateModeRadios(_mode);

        _left.SetDisplaySettings(_display);
        _right.SetDisplaySettings(_display);

        if (_mode == ViewMode.Facing)
        {
            RightCol.Width = new GridLength(1, GridUnitType.Star);
            WebRight.Visibility = Visibility.Visible;
            int start = FacingGroupStart(_spineIndex);
            // The restore fraction belongs to the requested spine. When the
            // facing pair starts on a *different* spine (even, non-zero index),
            // applying that fraction to the pair's start chapter would land in
            // the wrong chapter, so only restore when they coincide.
            double leftFraction = (start == _spineIndex) ? _scrollFraction : 0;
            _spineIndex = start;
            if (!ReferenceEquals(doc, _doc)) return;
            await _left.NavigateSpineAsync(doc, start, request.Anchor, leftFraction);
            if (!ReferenceEquals(doc, _doc)) return;
            if (start != 0 && start + 1 < doc.SpineCount)
                await _right.NavigateSpineAsync(doc, start + 1);
            else
                await _right.NavigateBlankAsync();
        }
        else
        {
            RightCol.Width = new GridLength(0);
            WebRight.Visibility = Visibility.Collapsed;
            if (!ReferenceEquals(doc, _doc)) return;
            if (_mode == ViewMode.Continuous)
                await _left.NavigateContinuousAsync(doc, _spineIndex, _scrollFraction);
            else
                await _left.NavigateSpineAsync(doc, _spineIndex, request.Anchor, _scrollFraction);
        }

        if (!ReferenceEquals(doc, _doc)) return;
        PageBox.Text = (_spineIndex + 1).ToString();
        UpdateProgress();
        SyncChapterSelection();
    }

    // ---------- Modes ----------

    private void Mode_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _doc is null || _suppressModeEvents) return;
        var mode = ReferenceEquals(sender, ModeFacing) ? ViewMode.Facing
                 : ReferenceEquals(sender, ModeContinuous) ? ViewMode.Continuous
                 : ViewMode.Single;
        _display.ViewMode = mode;
        ScheduleSave();
        // Keep the reading position when flipping between layouts.
        _ = RequestViewAsync(new ViewRequest(mode, _spineIndex, null, _scrollFraction, RestoreScroll: true));
    }

    private void UpdateModeRadios(ViewMode mode)
    {
        _suppressModeEvents = true;
        try
        {
            switch (mode)
            {
                case ViewMode.Facing: ModeFacing.IsChecked = true; break;
                case ViewMode.Continuous: ModeContinuous.IsChecked = true; break;
                default: ModeSingle.IsChecked = true; break;
            }
        }
        finally
        {
            _suppressModeEvents = false;
        }
    }

    private void SetMode(ViewMode mode)
    {
        // Keyboard shortcut path: flips the radio, which raises Mode_Checked.
        switch (mode)
        {
            case ViewMode.Facing: ModeFacing.IsChecked = true; break;
            case ViewMode.Continuous: ModeContinuous.IsChecked = true; break;
            default: ModeSingle.IsChecked = true; break;
        }
    }

    // ---------- Navigation ----------

    private async void Prev_Click(object sender, RoutedEventArgs e) => await StepAsync(-1);
    private async void Next_Click(object sender, RoutedEventArgs e) => await StepAsync(+1);

    internal async Task StepAsync(int direction)
    {
        if (_doc is null || _left is null) return;

        if (_mode == ViewMode.Continuous)
        {
            var result = await _left.PageTurnAsync(direction);
            if (result is "scrolled") { ScheduleSave(); return; }
            // A frame that failed to load can stall the scroll; jump the spine instead.
            if (direction > 0 && _spineIndex < _doc.SpineCount - 1)
                await GoToSpineAsync(_spineIndex + 1);
            else if (direction < 0 && _spineIndex > 0)
                await GoToSpineAsync(_spineIndex - 1);
            return;
        }

        if (_mode == ViewMode.Single)
        {
            var result = await _left.PageTurnAsync(direction);
            if (result is "scrolled")
            {
                _scrollFraction = await _left.GetScrollFractionAsync();
                ScheduleSave();
                UpdateProgress();
                return;
            }
        }

        if (_mode == ViewMode.Facing)
        {
            int start = FacingGroupStart(_spineIndex);
            int target = direction > 0
                ? (start == 0 ? 1 : start + 2)
                : (start <= 1 ? 0 : start - 2);
            // GoToSpineAsync clamps, so a target past either end would reload the current
            // chapter at its top instead of doing nothing.
            if (target < _doc.SpineCount && target != start)
                await GoToSpineAsync(target);
            return;
        }

        var next = _spineIndex + direction;
        if (next >= 0 && next < _doc.SpineCount)
            await GoToSpineAsync(next);
    }

    internal async Task GoToSpineAsync(int spine, string? anchor = null, double scroll = 0, bool syncChapters = true)
    {
        if (_doc is null || _doc.SpineCount == 0) return;
        spine = Math.Clamp(spine, 0, _doc.SpineCount - 1);
        bool restore = scroll > 0.001 || anchor is not null;
        await RequestViewAsync(new ViewRequest(_mode, spine, anchor, scroll, restore));
        if (syncChapters) SyncChapterSelection();
        ScheduleSave();
        UpdateProgress();
    }

    private async void PageBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && int.TryParse(PageBox.Text, out int p))
        {
            await GoToSpineAsync(p - 1);
            e.Handled = true;
        }
    }

    private void UpdateProgress()
    {
        if (_doc is null || _doc.SpineCount == 0)
        {
            ProgressText.Text = "";
            return;
        }

        double book = (_spineIndex + _scrollFraction) / _doc.SpineCount * 100.0;
        ProgressText.Text = string.Format(Strings.Get("ProgressFormat"), Math.Clamp((int)Math.Round(book), 0, 100));
    }

    // ---------- Chapters ----------

    private void ChapterToggle_Changed(object sender, RoutedEventArgs e) =>
        SetChapterPaneVisible(ChapterToggle.IsChecked == true);

    private void ChapterClose_Click(object sender, RoutedEventArgs e) => SetChapterPaneVisible(false);

    private void SetChapterPaneVisible(bool visible)
    {
        if (_chapterPaneVisible == visible) return;
        _chapterPaneVisible = visible;
        if (ChapterToggle.IsChecked != visible)
            ChapterToggle.IsChecked = visible;

        if (visible)
        {
            ChapterColumn.MinWidth = 180;
            ChapterColumn.Width = _chapterPaneWidth;
            ChapterPane.Visibility = Visibility.Visible;
            ChapterSplitter.Visibility = Visibility.Visible;
            ShowChapterState(_chapterState);
        }
        else
        {
            bool hadFocus = ChapterPane.IsKeyboardFocusWithin;
            if (ChapterColumn.ActualWidth > 0)
                _chapterPaneWidth = new GridLength(ChapterColumn.ActualWidth);
            ChapterColumn.MinWidth = 0;
            ChapterColumn.Width = new GridLength(0);
            ChapterPane.Visibility = Visibility.Collapsed;
            ChapterSplitter.Visibility = Visibility.Collapsed;
            if (hadFocus)
                WebLeft.Focus();
        }

        WriteAutomationState();
    }

    private static List<ChapterItem> FlattenNavigable(List<ChapterItem> roots)
    {
        var list = new List<ChapterItem>();
        var stack = new Stack<ChapterItem>();
        for (int i = roots.Count - 1; i >= 0; i--)
            stack.Push(roots[i]);

        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (node.SpineIndex.HasValue)
                list.Add(node);
            for (int i = node.Children.Count - 1; i >= 0; i--)
                stack.Push(node.Children[i]);
        }

        list.Sort((a, b) =>
        {
            int bySpine = a.SpineIndex!.Value.CompareTo(b.SpineIndex!.Value);
            if (bySpine != 0) return bySpine;
            int byDepth = a.Depth.CompareTo(b.Depth);
            return byDepth != 0 ? byDepth : a.SourceOrder.CompareTo(b.SourceOrder);
        });
        return list;
    }

    private void ShowChapterState(ChapterLoadState state)
    {
        ChapterTree.Visibility = state == ChapterLoadState.Loaded ? Visibility.Visible : Visibility.Collapsed;
        ChapterLoadingText.Visibility = state == ChapterLoadState.Loading ? Visibility.Visible : Visibility.Collapsed;
        ChapterEmptyText.Visibility = state == ChapterLoadState.Empty ? Visibility.Visible : Visibility.Collapsed;
    }

    private int GetChapterSyncSpine()
    {
        if (_mode != ViewMode.Facing || _doc is null)
            return _spineIndex;
        int start = FacingGroupStart(_spineIndex);
        if (start != 0 && start + 1 < _doc.SpineCount)
            return start + 1;
        return start;
    }

    private void SyncChapterSelection()
    {
        if (_doc is null || _navigableChapters.Count == 0) return;
        int sync = GetChapterSyncSpine();

        int lo = 0, hi = _navigableChapters.Count - 1, best = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (_navigableChapters[mid].SpineIndex!.Value <= sync) { best = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        if (best < 0)
        {
            ClearChapterSelection();
            return;
        }

        int bestSpine = _navigableChapters[best].SpineIndex!.Value;
        if (_selectedChapter?.SpineIndex == bestSpine)
        {
            if (!_selectedChapter.IsSelected)
                _selectedChapter.IsSelected = true;
            return;
        }

        var active = _navigableChapters[best];

        _suppressChapterNav = true;
        try
        {
            if (_selectedChapter is not null)
                _selectedChapter.IsSelected = false;
            _selectedChapter = active;
            active.IsSelected = true;
            for (var p = active.Parent; p is not null; p = p.Parent)
                p.IsExpanded = true;
        }
        finally
        {
            _suppressChapterNav = false;
        }
    }

    private void ClearChapterSelection()
    {
        if (_selectedChapter is null) return;
        _suppressChapterNav = true;
        try
        {
            _selectedChapter.IsSelected = false;
            _selectedChapter = null;
        }
        finally
        {
            _suppressChapterNav = false;
        }
    }

    private async void ChapterTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (_suppressChapterNav) return;
        if (e.NewValue is not ChapterItem item) return;

        // The virtualized tree re-raises selection for the already-current
        // chapter when its container realizes (e.g. on opening the pane).
        // Navigating then would yank the reader away from its position.
        if (ReferenceEquals(item, _selectedChapter)) return;

        _suppressChapterNav = true;
        try
        {
            if (_selectedChapter is not null)
                _selectedChapter.IsSelected = false;
            _selectedChapter = item;
        }
        finally
        {
            _suppressChapterNav = false;
        }

        if (item.SpineIndex is int spine)
            await GoToSpineAsync(spine, item.Anchor, syncChapters: false);
    }

    // ---------- Typography ----------

    private void FontIn_Click(object sender, RoutedEventArgs e) => ChangeFont(1.1);
    private void FontOut_Click(object sender, RoutedEventArgs e) => ChangeFont(1 / 1.1);

    private void ChangeFont(double factor)
    {
        _display.FontScale = Math.Clamp(_display.FontScale * factor, 0.7, 2.5);
        PushDisplay();
    }

    private void Theme_Click(object sender, RoutedEventArgs e)
    {
        _display.Theme = _display.Theme switch
        {
            ReadingTheme.Light => ReadingTheme.Sepia,
            ReadingTheme.Sepia => ReadingTheme.Dark,
            _ => ReadingTheme.Light
        };
        PushDisplay();
    }

    private void PushDisplay()
    {
        _left?.SetDisplaySettings(_display);
        _right?.SetDisplaySettings(_display);
        ScheduleSave();
        WriteAutomationState();
    }

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        menu.Items.Add(MakeMenu(Strings.Get("FontPublisher"), () => { _display.FontFamily = ReaderFontFamily.Publisher; PushDisplay(); }));
        menu.Items.Add(MakeMenu(Strings.Get("FontSerif"), () => { _display.FontFamily = ReaderFontFamily.Serif; PushDisplay(); }));
        menu.Items.Add(MakeMenu(Strings.Get("FontSans"), () => { _display.FontFamily = ReaderFontFamily.Sans; PushDisplay(); }));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeMenu(Strings.Get("ThemeLight"), () => { _display.Theme = ReadingTheme.Light; PushDisplay(); }));
        menu.Items.Add(MakeMenu(Strings.Get("ThemeSepia"), () => { _display.Theme = ReadingTheme.Sepia; PushDisplay(); }));
        menu.Items.Add(MakeMenu(Strings.Get("ThemeDark"), () => { _display.Theme = ReadingTheme.Dark; PushDisplay(); }));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeMenu(Strings.Get("LineSpacing") + " +", () => { _display.LineHeight = Math.Clamp(_display.LineHeight + 0.1, 1.1, 2.4); PushDisplay(); }));
        menu.Items.Add(MakeMenu(Strings.Get("LineSpacing") + " −", () => { _display.LineHeight = Math.Clamp(_display.LineHeight - 0.1, 1.1, 2.4); PushDisplay(); }));
        menu.Items.Add(MakeMenu(Strings.Get("Margins") + " +", () => { _display.MarginEm = Math.Clamp(_display.MarginEm + 0.2, 0.4, 3.0); PushDisplay(); }));
        menu.Items.Add(MakeMenu(Strings.Get("Margins") + " −", () => { _display.MarginEm = Math.Clamp(_display.MarginEm - 0.2, 0.4, 3.0); PushDisplay(); }));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeMenu(Strings.Get("ResetText"), () => { _display.ResetTypography(); PushDisplay(); }));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeMenu(Strings.Get("About"), ShowAboutWindow));
        menu.PlacementTarget = sender as UIElement;
        menu.IsOpen = true;
    }

    private void ShowAboutWindow()
    {
        var about = new AboutWindow { Owner = this };
        about.ShowDialog();
    }

    private static MenuItem MakeMenu(string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        return item;
    }

    // ---------- Search ----------

    private void SearchToggle_Changed(object sender, RoutedEventArgs e)
    {
        bool on = SearchToggle.IsChecked == true;
        bool hadFocus = SearchBar.IsKeyboardFocusWithin;
        SearchBar.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        if (on)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
        }
        else if (hadFocus)
        {
            // Return focus to the content instead of letting WPF drop it on an
            // arbitrary toolbar button.
            WebLeft.Focus();
        }
    }

    private void CloseSearch_Click(object sender, RoutedEventArgs e)
    {
        SearchToggle.IsChecked = false;
    }

    private async void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            await RunSearchAsync(forward: !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            SearchToggle.IsChecked = false;
            e.Handled = true;
        }
    }

    private async void FindNext_Click(object sender, RoutedEventArgs e) => await RunSearchAsync(true);
    private async void FindPrev_Click(object sender, RoutedEventArgs e) => await RunSearchAsync(false);

    private bool _searching;

    internal async Task RunSearchAsync(bool forward)
    {
        if (_doc is null || _left is null || _right is null) return;
        var q = SearchBox.Text?.Trim() ?? "";
        if (q.Length == 0) return;

        // Serialize searches: the continuous-mode path can await frame loading
        // for seconds, and overlapping searches would double-advance the hit
        // index and fire concurrent finds on the same view.
        if (_searching) return;
        _searching = true;
        try
        {
        await WhenNavIdleAsync();

        // Prefer in-page find first on the currently displayed chapter panes.
        // The continuous view keeps chapters in child frames, which in-page find
        // cannot reach, so it goes straight to the book index below.
        if (_mode != ViewMode.Continuous)
        {
            if (await _left.FindAsync(q, forward))
            {
                SearchStatus.Text = "";
                WriteAutomationState();
                return;
            }
            if (_mode == ViewMode.Facing && WebRight.Visibility == Visibility.Visible &&
                await _right.FindAsync(q, forward))
            {
                SearchStatus.Text = "";
                WriteAutomationState();
                return;
            }
        }

        if (_searchHits.Count == 0 || !string.Equals(_searchHitsQuery, q, StringComparison.Ordinal))
        {
            _searchHits = _doc.Search(q).ToList();
            _searchHitsQuery = q;
            _searchHitIndex = -1;
        }

        if (_searchHits.Count == 0)
        {
            SearchStatus.Text = Strings.Get("NoSearchResults");
            WriteAutomationState();
            return;
        }

        SearchStatus.Text = string.Format(Strings.Get("SearchResultsFormat"), _searchHits.Count);
        // In single/facing modes the in-page find above already walked every hit in
        // the current chapter (it returned false, or we would have left already), so
        // the index must jump to a hit in a DIFFERENT spine. In continuous mode there
        // is no in-page find, so the index walks hit-by-hit.
        if (_mode == ViewMode.Continuous)
        {
            _searchHitIndex = forward
                ? (_searchHitIndex + 1) % _searchHits.Count
                : (_searchHitIndex <= 0 ? _searchHits.Count - 1 : _searchHitIndex - 1);
        }
        else
        {
            _searchHitIndex = NextHitIndexInOtherSpine(forward);
        }

        var hit = _searchHits[_searchHitIndex];

        if (_mode == ViewMode.Continuous)
        {
            // Highlight inside the chapter frame; the frame is loaded on demand.
            var found = await _left.FindInSpineAsync(hit.SpineIndex, q);
            if (!found)
                await _left.ContinuousGoToAsync(hit.SpineIndex, 0);
            // Clamp against the current document: a hit index from _searchHits
            // captured before a concurrent book open must not exceed the live
            // book's spine count.
            _spineIndex = Math.Clamp(hit.SpineIndex, 0, Math.Max(0, _doc.SpineCount - 1));
            PageBox.Text = (_spineIndex + 1).ToString();
            SyncChapterSelection();
            ScheduleSave();
            UpdateProgress();
        }
        else
        {
            await GoToSpineAsync(hit.SpineIndex);
            // In facing mode the hit may sit in the right-hand pane.
            var host = _mode == ViewMode.Facing && hit.SpineIndex != _spineIndex ? _right : _left;
            await host.FindAsync(q, true);
        }

        WriteAutomationState();
        }
        finally
        {
            _searching = false;
        }
    }

    /// <summary>Picks the next hit in a spine other than the current one, wrapping at the
    /// book's ends. Used after in-page find has exhausted the current chapter, so Find Next
    /// moves forward through the book instead of cycling inside one chapter.</summary>
    private int NextHitIndexInOtherSpine(bool forward) =>
        NextHitIndexInOtherSpine(_searchHits, _spineIndex, forward);

    /// <summary>Pure core of the spine-aware advance, split out for tests: the next hit in
    /// a spine other than <paramref name="currentSpine"/>, wrapping at the book's ends.
    /// Assumes hits are ordered by spine (as EpubDoc.Search yields them).</summary>
    internal static int NextHitIndexInOtherSpine(
        IReadOnlyList<(int SpineIndex, int Offset, string Snippet)> hits, int currentSpine, bool forward)
    {
        int count = hits.Count;
        if (forward)
        {
            for (int i = 0; i < count; i++)
                if (hits[i].SpineIndex > currentSpine) return i;
            return 0; // wrap to the first hit
        }
        for (int i = count - 1; i >= 0; i--)
            if (hits[i].SpineIndex < currentSpine) return i;
        return count - 1; // wrap to the last hit
    }

    // ---------- Bookmarks ----------

    internal async Task ToggleBookmarkAsync()
    {
        if (_doc is null || _bookState is null || _left is null) return;

        if (_mode == ViewMode.Continuous)
        {
            var (spine, fraction) = await _left.GetSpinePosAsync();
            _spineIndex = Math.Clamp(spine, 0, Math.Max(0, _doc.SpineCount - 1));
            _scrollFraction = fraction;
        }
        else
        {
            _scrollFraction = await _left.GetScrollFractionAsync();
        }

        var existing = _bookState.Bookmarks.FindIndex(b =>
            b.SpineIndex == _spineIndex && Math.Abs(b.ScrollFraction - _scrollFraction) < 0.05);
        if (existing >= 0)
        {
            _bookState.Bookmarks.RemoveAt(existing);
        }
        else
        {
            _bookState.Bookmarks.Add(new BookmarkEntry
            {
                SpineIndex = _spineIndex,
                ScrollFraction = _scrollFraction,
                Label = $"{_spineIndex + 1} — {Math.Round(_scrollFraction * 100)}%"
            });
        }

        RefreshBookmarksUi();
        PersistBookState();
        WriteAutomationState();
    }

    private void RefreshBookmarksUi()
    {
        BookmarkList.Items.Clear();
        if (_bookState is null || _bookState.Bookmarks.Count == 0)
        {
            BookmarkList.Items.Add(Strings.Get("NoBookmarks"));
            return;
        }

        foreach (var b in _bookState.Bookmarks.OrderBy(x => x.SpineIndex).ThenBy(x => x.ScrollFraction))
            BookmarkList.Items.Add(b);
    }

    private async void BookmarkList_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (BookmarkList.SelectedItem is BookmarkEntry b)
            await GoToSpineAsync(b.SpineIndex, b.Anchor, b.ScrollFraction);
    }

    // ---------- Persist ----------

    private void ScheduleSave()
    {
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void PersistBookState()
    {
        // After closing, a search or bookmark still finishing reads a position from a pane that
        // is gone; it must not overwrite the one just saved.
        if (_doc is null || _closed) return;
        _bookState ??= new BookState { BookId = _doc.BookId };
        _bookState.BookId = _doc.BookId;
        _bookState.FilePath = _doc.FilePath;
        _bookState.SpineIndex = _spineIndex;
        _bookState.ScrollFraction = _scrollFraction;
        _bookState.Display = _display.Clone();
        BookStateStore.SaveBook(_bookState);
    }

    private void OnHostMessage(ReadingHost host, HostMessage msg)
    {
        switch (msg.Type)
        {
            case "scroll":
                // Only the primary pane's position is the reading position; the
                // facing right pane must not overwrite it, and the continuous
                // view reports its logical position through "spinepos" instead.
                if (ReferenceEquals(host, _left) && _mode != ViewMode.Continuous)
                {
                    _scrollFraction = msg.Fraction;
                    UpdateProgress();
                    ScheduleSave();
                }
                break;

            case "spinepos":
                if (ReferenceEquals(host, _left) && _mode == ViewMode.Continuous && _doc is not null)
                {
                    int spine = Math.Clamp(msg.Spine, 0, Math.Max(0, _doc.SpineCount - 1));
                    if (spine != _spineIndex)
                    {
                        _spineIndex = spine;
                        PageBox.Text = (spine + 1).ToString();
                        SyncChapterSelection();
                    }
                    _scrollFraction = msg.Fraction;
                    UpdateProgress();
                    ScheduleSave();
                }
                break;

            case "ready":
                host.SetDisplaySettings(_display);
                break;

            case "step":
                // Clicks and keys inside the WebView both arrive here, so they
                // share StepAsync's scroll-then-advance behaviour.
                _ = StepAsync(msg.Direction);
                break;

            case "key":
                // App shortcuts pressed while the reading pane holds focus.
                switch (msg.Key)
                {
                    case "1": SetMode(ViewMode.Single); break;
                    case "2": SetMode(ViewMode.Facing); break;
                    case "3": SetMode(ViewMode.Continuous); break;
                    case "F4": SetChapterPaneVisible(!_chapterPaneVisible); break;
                    case "F11": ToggleFullscreen(); break;
                    case "Escape":
                        if (_fullscreen) ToggleFullscreen();
                        else if (SearchToggle.IsChecked == true) SearchToggle.IsChecked = false;
                        break;
                }
                break;
        }
    }

    // ---------- Print / fullscreen ----------

    private async void Print_Click(object sender, RoutedEventArgs e)
    {
        if (_left is null || _doc is null) return;
        try
        {
            await _left.PrintAsync();
        }
        catch (Exception ex)
        {
            App.LogError(ex);
            Strings.ShowError(this, ex.Message);
        }
    }

    private void Fullscreen_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();

    private void ToggleFullscreen()
    {
        if (!_fullscreen)
        {
            _preFsChapterVisible = _chapterPaneVisible;
            if (_chapterPaneVisible)
                SetChapterPaneVisible(false);
            _preFsState = WindowState;
            _preFsStyle = WindowStyle;
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Normal;
            WindowState = WindowState.Maximized;
            ToolbarHost.Visibility = Visibility.Collapsed;
            StatusBar.Visibility = Visibility.Collapsed;
            SearchBar.Visibility = Visibility.Collapsed;
            _fullscreen = true;
        }
        else
        {
            WindowStyle = _preFsStyle;
            WindowState = _preFsState;
            ToolbarHost.Visibility = Visibility.Visible;
            StatusBar.Visibility = Visibility.Visible;
            if (SearchToggle.IsChecked == true)
                SearchBar.Visibility = Visibility.Visible;
            _fullscreen = false;
            if (_preFsChapterVisible)
                SetChapterPaneVisible(true);
        }

        WriteAutomationState();
    }

    // ---------- Automation ----------

    /// <summary>
    /// With --statefile=&lt;path&gt; on the command line, mirrors the UI state to a
    /// small JSON file so scripted captures can wait for real readiness instead
    /// of sleeping. Inert in normal use.
    /// </summary>
    private void WriteAutomationState(bool? navIdleOverride = null)
    {
        var file = App.AutomationStateFile;
        if (file is null) return;
        try
        {
            var state = new
            {
                book = _doc?.Title,
                mode = _mode.ToString(),
                spine = _spineIndex,
                spineCount = _doc?.SpineCount ?? 0,
                theme = _display.Theme.ToString(),
                fontScale = _display.FontScale,
                navIdle = navIdleOverride ?? (_viewPump is null || _viewPump.IsCompleted),
                searchStatus = SearchStatus.Text,
                fullscreen = _fullscreen,
                chapterPane = _chapterPaneVisible,
                bookmarkCount = _bookState?.Bookmarks.Count ?? 0,
                timestamp = DateTime.UtcNow.ToString("O")
            };
            File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(state));
        }
        catch
        {
            // Automation mirroring must never affect the app.
        }
    }

    // ---------- Keys ----------

    private async void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);

        if (SearchBox.IsKeyboardFocusWithin && e.Key is not Key.Escape and not Key.Enter)
            return;

        if (ReferenceEquals(e.OriginalSource, PageBox) && e.Key is Key.D1 or Key.D2 or Key.D3
            or Key.Left or Key.Right or Key.Home or Key.End or Key.B or Key.Space)
            return;

        if (ChapterTree.IsKeyboardFocusWithin && e.Key is Key.Left or Key.Right
            or Key.Home or Key.End or Key.PageUp or Key.PageDown)
            return;

        switch (e.Key)
        {
            case Key.O when ctrl:
                await ShowOpenDialogAsync();
                break;
            case Key.P when ctrl:
                Print_Click(this, new RoutedEventArgs());
                break;
            case Key.F when ctrl:
                SearchToggle.IsChecked = true;
                break;
            case Key.F4:
                SetChapterPaneVisible(!_chapterPaneVisible);
                break;
            case Key.F11:
                ToggleFullscreen();
                break;
            case Key.Escape when _fullscreen:
                ToggleFullscreen();
                break;
            case Key.Escape when SearchToggle.IsChecked == true:
                SearchToggle.IsChecked = false;
                break;

            case Key.D1 when !ctrl: SetMode(ViewMode.Single); break;
            case Key.D2 when !ctrl: SetMode(ViewMode.Facing); break;
            case Key.D3 when !ctrl: SetMode(ViewMode.Continuous); break;

            case Key.OemPlus when ctrl:
            case Key.Add when ctrl: ChangeFont(1.1); break;
            case Key.OemMinus when ctrl:
            case Key.Subtract when ctrl: ChangeFont(1 / 1.1); break;
            case Key.D0 when ctrl:
            case Key.NumPad0 when ctrl:
                _display.ResetTypography();
                PushDisplay();
                break;

            case Key.B when !ctrl && !SearchBox.IsKeyboardFocusWithin:
                await ToggleBookmarkAsync();
                break;

            case Key.PageDown:
            case Key.Right:
                // Consume the routed event before yielding, or WebView2 can
                // receive the same press and post a second page turn.
                e.Handled = true;
                await StepAsync(+1);
                return;
            case Key.PageUp:
            case Key.Left:
                e.Handled = true;
                await StepAsync(-1);
                return;
            // Space mirrors the in-page handler for when the toolbar, not the
            // reading pane, holds focus. Skipped while a button is focused so
            // it still activates that button instead.
            case Key.Space when !ctrl
                && Keyboard.FocusedElement is not System.Windows.Controls.Primitives.ButtonBase:
                e.Handled = true;
                await StepAsync(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : +1);
                return;
            case Key.Home:
                e.Handled = true;
                await GoToSpineAsync(0);
                return;
            case Key.End:
                e.Handled = true;
                await GoToSpineAsync(_doc?.SpineCount - 1 ?? 0);
                return;

            default:
                return;
        }

        e.Handled = true;
    }
}
