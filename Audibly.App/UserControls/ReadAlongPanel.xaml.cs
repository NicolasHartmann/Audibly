using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;
using Audibly.App.ViewModels;
using Audibly.ReadAlong;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WinRT.Interop;

namespace Audibly.App.UserControls;

public sealed partial class ReadAlongPanel : UserControl
{
    private readonly ReadAlongStore _store = new(ApplicationData.Current.LocalFolder.Path);
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) }; // processing clock only
    private CancellationTokenSource? _operation;
    private AlignmentMap? _map;
    private BookAssociation? _association;
    private Guid? _book;
    private string? _epubLanguage;
    private Passage? _lastPassage;
    private Cue? _lastCue;
    private readonly NarrationFollower _follower = new();
    private bool _follow = true;
    private bool _busy;
    private readonly Stopwatch _processingClock = new();
    private long _lastElapsedSecond = -1;
    private string? _lastError;
    private string? _lastDiagnosticPath;
    private string? _lastErrorContext;
    private ScrollViewer? _scroll;
    private System.Collections.Generic.IReadOnlyList<ReadingChapter> _chapters = [];
    private int _lastTop = -1;
    private static string EngineFolder => Path.Combine(AppContext.BaseDirectory, "read-along");
    private AudiobookViewModel? Book => App.PlayerViewModel.NowPlaying;
    public ReadAlongPanel()
    {
        InitializeComponent();
        Loaded += OnLoaded; Unloaded += OnUnloaded;
        _timer.Tick += (_, _) => UpdateElapsed();
        Passages.AddHandler(PointerWheelChangedEvent, new PointerEventHandler((_, _) => StopFollowing()), true);
        Passages.AddHandler(PointerPressedEvent, new PointerEventHandler((_, _) => StopFollowing()), true);
        Passages.AddHandler(KeyDownEvent, new KeyEventHandler((_, _) => StopFollowing()), true);
    }
    private void StopFollowing() { _follow = false; ModeLabel.Text = "Manual scrolling · choose Follow narration to resume"; }
    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        App.PlayerViewModel.PropertyChanged += PlayerChanged;
        _scroll = FindChild<ScrollViewer>(Passages);
        if (_scroll is not null)
        {
            _scroll.DirectManipulationStarted += Scroll_ManipulationStarted;
            _scroll.ViewChanged += Scroll_ViewChanged;
        }
        CompositionTarget.Rendering += OnFrame;
        _timer.Start(); await LoadBookAsync();
    }
    // Follow the narration once per rendered frame: a 50 ms timer falls behind at high
    // playback speeds and the marker then skips words.
    private void OnFrame(object? sender, object e) => UpdatePosition();
    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        App.PlayerViewModel.PropertyChanged -= PlayerChanged;
        if (_scroll is not null)
        {
            _scroll.DirectManipulationStarted -= Scroll_ManipulationStarted;
            _scroll.ViewChanged -= Scroll_ViewChanged;
        }
        CompositionTarget.Rendering -= OnFrame;
        _timer.Stop(); _operation?.Cancel();
    }
    private void Scroll_ManipulationStarted(object? sender, object e) => StopFollowing();
    private async void PlayerChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PlayerViewModel.NowPlaying)) await LoadBookAsync();
    }
    private static string[] SourcePaths(AudiobookViewModel book) => book.SourcePaths.Select(s => s.FilePath).ToArray();
    private void SetBusy(bool busy)
    {
        _busy = busy; AttachButton.IsEnabled = GenerateButton.IsEnabled = AudioLanguage.IsEnabled = ProcessingDevice.IsEnabled = !busy;
        CancelButton.IsEnabled = busy;
        ProcessingPanel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (busy)
        {
            _processingClock.Restart(); _lastElapsedSecond = -1;
            ProcessingProgress.IsIndeterminate = true;
            ProcessingStage.Text = "Preparing Read Along…";
            ProcessingDetail.Text = "Checking your ebook and audio files";
        }
        else _processingClock.Stop();
        UpdateSetup();
    }
    private void UpdateSetup()
    {
        AttachButton.Visibility = _association is null ? Visibility.Collapsed : Visibility.Visible;
        EpubLabel.Text = _association is null ? "Choose the matching ebook. Audibly will prepare it for Read Along."
            : "Ebook: " + (_association.EpubName ?? "EPUB attached");
        GenerateButton.Content = _association is null ? "Choose EPUB and prepare" : _map is null ? "Prepare Read Along" : "Prepare again";
    }
    private void UpdateElapsed()
    {
        if (!_busy || (long)_processingClock.Elapsed.TotalSeconds == _lastElapsedSecond) return;
        _lastElapsedSecond = (long)_processingClock.Elapsed.TotalSeconds;
        ProcessingElapsed.Text = "Elapsed " + _processingClock.Elapsed.ToString(@"hh\:mm\:ss");
    }
    private void ReportProgress(string line)
    {
        if (AlignmentProgress.TryParse(line, out var progress) && progress is not null)
        {
            ProcessingStage.Text = progress.Stage + (progress.Fraction is { } f ? $" · {f * 100:0}%" : "");
            ProcessingProgress.IsIndeterminate = progress.Fraction is null;
            if (progress.Fraction is { } fraction) ProcessingProgress.Value = fraction * 100;
            ProcessingDetail.Text = progress.Detail ?? "";
        }
        else ProcessingDetail.Text = line.Length > 400 ? line[..400] : line;
    }
    private void ShowFailure(string message, string? diagnosticPath = null, string? context = null)
    {
        _lastError = message; _lastDiagnosticPath = diagnosticPath; _lastErrorContext = context;
        StatusText.Text = message;
        CopyErrorButton.Content = "Copy error details"; CopyErrorButton.Visibility = Visibility.Visible;
    }
    private void ClearFailure()
    {
        _lastError = null; _lastDiagnosticPath = null; _lastErrorContext = null;
        CopyErrorButton.Visibility = Visibility.Collapsed;
    }
    private async void CopyError_Click(object sender, RoutedEventArgs e)
    {
        if (_lastError is not { } error) return;
        try
        {
            var text = await FailureReport.CreateAsync(error, _lastDiagnosticPath, _lastErrorContext);
            var package = new DataPackage(); package.SetText(text); Clipboard.SetContent(package);
            CopyErrorButton.Content = "Copied";
        }
        catch (Exception ex) { CopyErrorButton.Content = "Copy failed"; StatusText.Text = error + "\n" + ex.Message; }
    }
    private async Task LoadBookAsync()
    {
        _operation?.Cancel();
        var operation = _operation = new CancellationTokenSource(); var token = operation.Token;
        _book = Book?.Id; _map = null; _association = null; _lastPassage = null; _lastCue = null;
        _epubLanguage = null; AudioLanguage.Text = "en";
        ClearFailure();
        Passages.ItemsSource = null; ShowChapters([]); SetBusy(false); _follow = true;
        if (Book is not { } book) { StatusText.Text = "Open an audiobook first."; return; }
        try
        {
            StatusText.Text = "Checking saved Read Along data…";
            var association = await _store.LoadAsync(book.Id, token);
            token.ThrowIfCancellationRequested();
            if (_operation != operation) return;
            if (association is null) { StatusText.Text = "Attach the matching EPUB to this audiobook."; return; }
            var shared = App.PlayerViewModel.ReadAlongDocument;
            var sources = SourcePaths(book);
            var map = shared is not null && shared.AudiobookId == book.Id &&
                string.Equals(shared.Epub.Path, association.EpubPath, StringComparison.OrdinalIgnoreCase) &&
                shared.Sources.Select(s => s.Path).SequenceEqual(sources, StringComparer.OrdinalIgnoreCase)
                ? shared : await Task.Run(async () =>
                {
                    var saved = await _store.LoadMapAsync(book.Id, association, sources, token);
                    return saved is null ? null : await ReadingLayout.CreateAsync(saved, token);
                }, token);
            var chapters = map is null ? [] : await ReadingChapters.CreateAsync(map, token);
            var epubLanguage = await EpubLanguage.ReadAsync(association.EpubPath, token);
            token.ThrowIfCancellationRequested();
            if (_operation != operation) return;
            _association = association; _map = map; _epubLanguage = epubLanguage;
            // the ebook's own language is what the narration should be matched in
            AudioLanguage.Text = epubLanguage ?? map?.Language ?? "en";
            App.PlayerViewModel.ReadAlongDocument = map;
            UpdateSetup();
            Passages.ItemsSource = map?.Passages;
            ShowChapters(chapters);
            StatusText.Text = map is not null ? MatchWarning(map, epubLanguage) ?? "Ready · published EPUB text · click an aligned word to seek"
                : association.Error?.Contains("only supports EPUB 3", StringComparison.Ordinal) == true
                    ? "Your ebook uses EPUB 2. This version can convert a working copy automatically. Choose Prepare Read Along to retry."
                    : association.Error ?? "EPUB attached. Choose Prepare Read Along to begin.";
            if (map is null && association.Error is { } savedError)
            {
                var diagnosticPath = association.DiagnosticPath;
                if (diagnosticPath is null && savedError.LastIndexOf("Details: ", StringComparison.Ordinal) is var index && index >= 0)
                    diagnosticPath = savedError[(index + 9)..].Trim();
                if (diagnosticPath is not null && !Path.GetFullPath(diagnosticPath).StartsWith(_store.BookFolder(book.Id) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    diagnosticPath = null;
                ShowFailure(StatusText.Text, diagnosticPath);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            if (_operation == operation) ShowFailure(e.Message + " Attach an EPUB or generate alignment again.", context: e.ToString());
            // Keep association available for regeneration when only the map is stale.
            if (_operation == operation) try { _association = await _store.LoadAsync(book.Id); } catch { }
            if (_operation == operation && _association is { } kept &&
                await EpubLanguage.ReadAsync(kept.EpubPath) is { } language && _operation == operation)
            {
                _epubLanguage = language; AudioLanguage.Text = language;
            }
            if (_operation == operation) UpdateSetup();
        }
    }
    private async void Attach_Click(object sender, RoutedEventArgs e)
    {
        await AttachEpubAsync();
    }
    private async Task<bool> AttachEpubAsync()
    {
        if (Book is not { } book || _busy) return false;
        try
        {
            var picker = new FileOpenPicker(); picker.FileTypeFilter.Add(".epub");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(App.Window));
            var file = await picker.PickSingleFileAsync();
            if (file is null || Book?.Id != book.Id) return false;
            _operation?.Cancel(); SetBusy(true);
            await _store.AttachAsync(book.Id, file.Path);
            await LoadBookAsync();
            return Book?.Id == book.Id && _association is not null;
        }
        catch (Exception ex) { ShowFailure(ex.Message, context: ex.ToString()); }
        finally { SetBusy(false); }
        return false;
    }
    private async void Generate_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || Book is not { } book) return;
        if (_association is null && !await AttachEpubAsync()) return;
        if (Book?.Id != book.Id || _association is not { } association) return;
        _operation?.Cancel(); var operation = _operation = new CancellationTokenSource(); var token = operation.Token;
        ClearFailure();
        SetBusy(true); var sources = SourcePaths(book); var language = AudioLanguage.Text.Trim();
        var device = (ProcessingDevice.SelectedItem as ComboBoxItem)?.Tag as string ?? "dml";
        try
        {
            StatusText.Text = "Preparing this book for Read Along…";
            var progress = new Progress<string>(text => { if (_operation == operation) ReportProgress(text); });
            var path = await new StorytellerProcessor().GenerateAsync(EngineFolder, Path.Combine(_store.BookFolder(book.Id), "cache"),
                book.Id, association.EpubPath, sources, language, progress, token, device);
            ReportProgress("PROGRESS:{\"stage\":\"Verifying saved alignment\"}");
            var updated = new BookAssociation { EpubPath = association.EpubPath, EpubName = association.EpubName, MapPath = path, Status = "ready" };
            // Validate result before replacing the last good association.
            var map = await Task.Run(async () =>
            {
                var saved = await _store.LoadMapAsync(book.Id, updated, sources, token);
                return saved is null ? null : await ReadingLayout.CreateAsync(saved, token);
            }, token);
            var chapters = map is null ? [] : await ReadingChapters.CreateAsync(map, token);
            token.ThrowIfCancellationRequested();
            await _store.SaveAsync(book.Id, updated, token);
            if (_operation != operation || Book?.Id != book.Id) return;
            _association = updated; _map = map; Passages.ItemsSource = map?.Passages;
            ShowChapters(chapters);
            App.PlayerViewModel.ReadAlongDocument = map;
            _follow = true; _lastPassage = null; _lastCue = null;
            StatusText.Text = (map is null ? null : MatchWarning(map, _epubLanguage)) ?? "Ready · reliable word timing · gaps remain unhighlighted";
        }
        catch (OperationCanceledException) { if (_operation == operation) StatusText.Text = "Cancelled. Completed audio analysis can be reused on retry."; }
        catch (Exception ex)
        {
            if (_operation == operation)
            {
                var diagnosticPath = (ex as AlignmentProcessingException)?.DiagnosticPath;
                ShowFailure(ex.Message, diagnosticPath, "Stage: " + ProcessingStage.Text + "\n" + ex);
                association.Status = "failed"; association.Error = ex.Message;
                association.DiagnosticPath = diagnosticPath;
                try { await _store.SaveAsync(book.Id, association); } catch { }
            }
        }
        finally { if (_operation == operation) SetBusy(false); }
    }
    // Below this share of matched text the narration was most likely analysed in the wrong language.
    private const double LowMatchedShare = 0.5;
    private static string? MatchWarning(AlignmentMap map, string? epubLanguage)
    {
        if (epubLanguage is not null && !EpubLanguage.Same(map.Language, epubLanguage))
            return $"Prepared with audio language \"{map.Language}\", but the ebook is \"{epubLanguage}\". " +
                   "Most of the book may not follow the narration. Choose Prepare again.";
        var share = map.MatchedTextFraction();
        return share < LowMatchedShare
            ? $"Only {Math.Floor(share * 100):0} % of the ebook text was matched to the narration. " +
              "Check the audio language under Processing options, and that the ebook is the same edition as the audiobook."
            : null;
    }
    private void Cancel_Click(object sender, RoutedEventArgs e) => _operation?.Cancel();
    private sealed record ChapterItem(int Index, string Label) { public override string ToString() => Label; }
    private void ShowChapters(System.Collections.Generic.IReadOnlyList<ReadingChapter> chapters)
    {
        _chapters = chapters; _lastTop = -1;
        // nested table of contents entries are indented with em spaces
        ChapterList.ItemsSource = chapters.Select((c, i) => new ChapterItem(i, new string(' ', c.Depth) + c.Title)).ToList();
        ChapterButtonText.Text = "Chapter";
        ChapterButton.Visibility = chapters.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ReadingPanel.Visibility = _map is null ? Visibility.Collapsed : Visibility.Visible;
        ReadingProgressText.Text = "";
        UpdateReadingProgress();
    }
    private void ChapterFlyout_Opened(object? sender, object e)
    {
        if (ChapterList.SelectedItem is { } current) ChapterList.ScrollIntoView(current, ScrollIntoViewAlignment.Leading);
    }
    // ItemClick, not SelectionChanged: choosing the chapter that is already shown must jump there too
    private async void ChapterList_ItemClick(object sender, ItemClickEventArgs e)
    {
        ChapterFlyout.Hide();
        if (e.ClickedItem is not ChapterItem { Index: var index } || _map is not { } map || index >= _chapters.Count) return;
        StopFollowing();
        var first = Math.Clamp(_chapters[index].FirstPassage, 0, map.Passages.Count - 1);
        Passages.ScrollIntoView(map.Passages[first], ScrollIntoViewAlignment.Leading);
        if (ReadingChapters.FirstCueIndex(map.Passages, _chapters, index) is not { } narrated)
        {
            ModeLabel.Text = "No narration found for this chapter · the audiobook stays where it is";
            return;
        }
        var cue = map.Passages[narrated].Cues[0];
        try { await App.PlayerViewModel.SeekReadAlongAsync(cue.SourceIndex, cue.StartSeconds); }
        catch (Exception ex) { await Services.DialogService.ShowErrorDialogAsync("Unable to seek", ex.Message); }
    }
    private void Scroll_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e) => UpdateReadingProgress();
    private void UpdateReadingProgress()
    {
        if (_map is not { Passages.Count: > 0 } map) return;
        var top = Math.Max(0, (Passages.ItemsPanelRoot as ItemsStackPanel)?.FirstVisibleIndex ?? 0);
        if (top == _lastTop) return;
        _lastTop = top;
        var position = ReadingChapters.Locate(map.Passages, _chapters, top);
        var book = $"Book {Math.Floor(position.BookFraction * 100):0} %";
        ReadingProgressText.Text = _chapters.Count == 0 ? book
            : $"{book} · Chapter {position.Chapter + 1}/{_chapters.Count} · {Math.Floor(position.ChapterFraction * 100):0} %";
        if (_chapters.Count == 0) return;
        ChapterList.SelectedIndex = position.Chapter;
        ChapterButtonText.Text = _chapters[position.Chapter].Title;
    }
    private void Follow_Click(object sender, RoutedEventArgs e)
    {
        _follow = true; _lastPassage = null;
        ModeLabel.Text = "Following narration"; UpdatePosition();
    }
    private void UpdatePosition()
    {
        if (Visibility != Visibility.Visible || _map is null || Book is not { } book || book.Id != _book) return;
        var current = _follower.Next(_map, book.CurrentSourceFileIndex, App.PlayerViewModel.CurrentPosition.TotalSeconds);
        var cue = current?.Cue;
        if (_follow && current is { } active && active.Passage != _lastPassage)
        {
            Passages.ScrollIntoView(active.Passage, ScrollIntoViewAlignment.Leading);
            _lastPassage = active.Passage;
            ModeLabel.Text = active.Cue.Granularity == "word" ? "Following · word timing" : "Following · sentence timing";
        }
        if (_lastCue == cue) return;
        _lastCue = cue;
        foreach (var row in VisibleRows())
        {
            row.Highlight(cue);
            if (_follow) row.BringWordIntoView(cue);
        }
    }
    private System.Collections.Generic.IEnumerable<ReadAlongPassage> VisibleRows()
    {
        var panel = Passages.ItemsPanelRoot;
        if (panel is null) yield break;
        foreach (var child in panel.Children)
            if (FindChild<ReadAlongPassage>(child) is { } row) yield return row;
    }
    private void Passages_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (!args.InRecycleQueue) args.RegisterUpdateCallback((_, a) =>
        {
            if (FindChild<ReadAlongPassage>(a.ItemContainer) is not { } row) return;
            row.Highlight(_lastCue);
            if (_follow) row.BringWordIntoView(_lastCue);
        });
    }
    private static T? FindChild<T>(DependencyObject parent) where T : DependencyObject
    {
        if (parent is T value) return value;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            if (FindChild<T>(VisualTreeHelper.GetChild(parent, i)) is { } child) return child;
        return null;
    }
}
