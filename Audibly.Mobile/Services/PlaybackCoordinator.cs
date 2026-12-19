using Audibly.Core;
using Audibly.Models;
using Audibly.Stats;
using Audibly.Sync;

namespace Audibly.Mobile.Services;

/// <summary>
///     The book that is playing: keeps its position, chapter and progress up to date, saves them and
///     records listening time. Lives as long as the process, independent of any page, so playback
///     with the screen off is tracked as well.
/// </summary>
public sealed class PlaybackCoordinator
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan SaveInterval = TimeSpan.FromSeconds(10);

    private readonly AppData _data;
    private readonly IPlaybackService _player;
    private readonly ListeningStatsRecorder _stats;
    private readonly SyncHost _sync;
    private IDispatcherTimer? _timer;
    private DateTime _lastSave = DateTime.MinValue;
    private DateTime _lastStatsFlush = DateTime.MinValue;

    public PlaybackCoordinator(AppData data, IPlaybackService player, SyncHost sync)
    {
        _data = data;
        _player = player;
        _sync = sync;
        // the sync writes the position of this moment, not the one last saved to the database
        _sync.PlayingBook = () => Book;
        _stats = new ListeningStatsRecorder(data.Stats, () => DateTime.Now, () => LibraryCount,
            e => System.Diagnostics.Debug.WriteLine("[Stats] " + e));
        _player.StateChanged += OnPlayerStateChanged;
        _player.Ended += OnPlayerEnded;
        _player.Failed += message => Failed?.Invoke(message);
    }

    /// <summary>Titles in the library; the library page keeps it current for the Collector trophy.</summary>
    public int LibraryCount { get; set; }

    public Audiobook? Book { get; private set; }
    public bool IsPlaying => _player.IsPlaying;

    /// <summary>
    ///     True when the listener asked for playback, also while a phone call or another app holds it
    ///     up. The play and pause buttons show this, so a tap always does what its label says.
    /// </summary>
    public bool WantsToPlay => _player.PlayWhenReady && !_player.HasEnded;

    /// <summary>Raised on the main thread whenever position, chapter, state or book changed.</summary>
    public event Action? Changed;

    public event Action<string>? Failed;

    public ChapterInfo? CurrentChapter => Book is { } book
        ? book.Chapters.FirstOrDefault(chapter => chapter.Index == book.CurrentChapterIndex) ?? book.Chapters.FirstOrDefault()
        : null;

    private double CurrentFileMs => Book is { } book && book.SourcePaths.Count > 0
        ? book.SourcePaths[Math.Clamp(book.CurrentSourceFileIndex, 0, book.SourcePaths.Count - 1)].CurrentTimeMs
        : 0;

    private List<double> FileDurations => Book?.SourcePaths.Select(file => (double)file.Duration).ToList() ?? [];

    /// <summary>Position in the whole book, in audio milliseconds.</summary>
    public double BookPositionMs => Book is { } book
        ? PlayerProgress.BookPositionMs(FileDurations, book.CurrentSourceFileIndex, CurrentFileMs)
        : 0;

    public double BookDurationMs => (Book?.Duration ?? 0) * 1000.0;

    /// <summary>Position inside the current chapter, in audio milliseconds.</summary>
    public double ChapterPositionMs => CurrentChapter is { } chapter ? Math.Max(0, CurrentFileMs - chapter.StartTime) : 0;

    public double ChapterDurationMs => CurrentChapter is { } chapter && chapter.EndTime > chapter.StartTime
        ? chapter.EndTime - chapter.StartTime
        : 0;

    // when the minutes timer pauses playback; at most one of this and _chapterTimer is set
    private DateTime? _sleepTimerEnd;

    // pauses at the end of the chapter it was set in, on the audio timeline, so speed changes keep it exact
    private ChapterSleepTimer? _chapterTimer;

    public bool IsSleepTimerOn => _sleepTimerEnd != null || _chapterTimer != null;

    /// <summary>Time until the sleep timer pauses playback, or null when it is off.</summary>
    public TimeSpan? SleepTimerRemaining => _chapterTimer is { } chapterTimer && Book is { } book
        ? chapterTimer.GetRemainingTime(book.CurrentSourceFileIndex, CurrentFileMs, book.PlaybackSpeed)
        : _sleepTimerEnd - DateTime.Now;

    public void SetSleepTimer(TimeSpan? duration)
    {
        _chapterTimer = null;
        _sleepTimerEnd = duration is { } time ? DateTime.Now + time : null;
        Changed?.Invoke();
    }

    /// <summary>Pauses playback when the current chapter ends.</summary>
    public void SetSleepTimerToChapterEnd()
    {
        if (Book is not { } book || CurrentChapter is not { } chapter) return;
        var fileIndex = Math.Clamp(chapter.ParentSourceFileIndex, 0, book.SourcePaths.Count - 1);
        // a chapter without a known end runs to the end of its file
        double endMs = chapter.EndTime > chapter.StartTime
            ? chapter.EndTime
            : book.SourcePaths[fileIndex].Duration * 1000.0;
        _sleepTimerEnd = null;
        _chapterTimer = new ChapterSleepTimer(FileDurations, fileIndex, endMs);
        Changed?.Invoke();
    }

    private void StopForSleepTimer()
    {
        _sleepTimerEnd = null;
        _chapterTimer = null;
        _player.Pause();
    }

    private void CheckSleepTimer()
    {
        if (_sleepTimerEnd is { } end)
        {
            if (DateTime.Now >= end) StopForSleepTimer();
            return;
        }

        if (_chapterTimer is not { } timer || SleepTimerRemaining is not { } remaining) return;
        if (remaining <= TimeSpan.Zero)
        {
            StopForSleepTimer();
            return;
        }

        // the chapter ends before the next tick: pause right at its end, not up to a tick into the next one
        if (remaining < TickInterval)
            Application.Current!.Dispatcher.DispatchDelayed(remaining, () =>
            {
                if (!ReferenceEquals(_chapterTimer, timer) || !_player.IsPlaying) return;
                ReadPosition();
                // a seek in the meantime leaves the rest to the next tick
                if (SleepTimerRemaining is { } left && left <= TimeSpan.FromMilliseconds(100))
                {
                    StopForSleepTimer();
                    Changed?.Invoke();
                }
            });
    }

    /// <summary>The speed a book starts with when it was never listened to; set in the speed panel.</summary>
    public static double DefaultSpeed
    {
        get => PlaybackSpeedPresets.Snap(Preferences.Default.Get(nameof(DefaultSpeed), 1.0));
        set => Preferences.Default.Set(nameof(DefaultSpeed), PlaybackSpeedPresets.Snap(value));
    }

    /// <summary>
    ///     Loads the book that was listened to last, paused, so the app opens where the listener
    ///     left. Does nothing when a book is open already, for example because the player service
    ///     kept running while the app's pages were closed.
    /// </summary>
    public async Task RestoreAsync()
    {
        if (Book != null) return;
        if (await LastBookIdAsync() is not { } last) return;
        var book = await _data.LoadBookAsync(last);
        if (book != null && Book == null) await OpenAsync(book, false);
    }

    public async Task OpenAsync(Audiobook book, bool play)
    {
        var start = await BeginOpenAsync(book, play);
        await _player.OpenAsync(start.Items, start.SourceIndex, start.PositionMs, start.Speed, play);
        await FinishOpenAsync(book);
    }

    /// <summary>
    ///     Opens a book that a car or another media app asked for. The session sets the returned
    ///     files on the player itself; everything else happens as when the listener opens the book.
    ///     Null when the book is not in the library or has no files.
    /// </summary>
    public async Task<PlaybackStart?> OpenForMediaRequestAsync(Guid bookId)
    {
        if (Book is { } open && open.Id == bookId) return await StartOfOpenBookAsync(open);
        var book = await _data.LoadBookAsync(bookId);
        if (book == null || book.SourcePaths.Count == 0) return null;
        var start = await BeginOpenAsync(book, true);
        _ = FinishAfterPlayerAsync(book);
        return start;
    }

    /// <summary>
    ///     What a car's "resume" plays: the open book, or else the one listened to last. Null with
    ///     an empty library.
    /// </summary>
    public async Task<PlaybackStart?> ResumeForMediaRequestAsync()
    {
        if (Book is { } open) return await StartOfOpenBookAsync(open);
        var last = await LastBookIdAsync();
        return last is { } id ? await OpenForMediaRequestAsync(id) : null;
    }

    private async Task<PlaybackStart> StartOfOpenBookAsync(Audiobook book)
    {
        ReadPosition();
        await SaveAsync();
        return new PlaybackStart(Items(book), book.CurrentSourceFileIndex, CurrentFileMs, book.PlaybackSpeed);
    }

    // the session sets the files after the request returns; the rest waits a moment for that
    private async Task FinishAfterPlayerAsync(Audiobook book)
    {
        await Task.Yield();
        try
        {
            await FinishOpenAsync(book);
        }
        catch (Exception e)
        {
            System.Diagnostics.Debug.WriteLine("[Playback] media request open failed: " + e);
        }
    }

    private async Task<PlaybackStart> BeginOpenAsync(Audiobook book, bool play)
    {
        if (Book != null && Book.Id != book.Id)
        {
            _stats.OnInterrupted();
            Book.IsNowPlaying = false;
            await SaveAsync();
            // the book that was playing until now: tell the other devices where it stopped
            await _sync.PushAsync(force: true);
        }

        // the chapter the timer waits for belongs to the book that was open
        if (!ReferenceEquals(Book, book)) _chapterTimer = null;
        Book = book;
        PendingOffer = null;
        _playAfterAnswer = false;
        // a book opened paused is checked before its first Play; one opened playing is the listener's choice
        _checkedSincePlay = play;
        book.IsNowPlaying = true;
        // DateLastPlayed is only set while listening: the other devices compare it to decide whose
        // position is newer, and merely opening a book must not make this device look newer.
        // A book that was never listened to starts at the listener's default speed.
        if (book.DateLastPlayed == null || book.PlaybackSpeed <= 0) book.PlaybackSpeed = DefaultSpeed;

        var index = Math.Clamp(book.CurrentSourceFileIndex, 0, Math.Max(0, book.SourcePaths.Count - 1));
        book.CurrentSourceFileIndex = index;
        return new PlaybackStart(Items(book), index, CurrentFileMs, book.PlaybackSpeed);
    }

    private async Task FinishOpenAsync(Audiobook book)
    {
        EnsureTimer();
        await SaveAsync();
        Changed?.Invoke();
        _ = LookForOtherDevicesAsync(book.Id);
    }

    private static List<PlaybackItem> Items(Audiobook book) => book.SourcePaths
        .Select(file => new PlaybackItem(file.FilePath, book.Title ?? string.Empty, book.Author ?? string.Empty,
            book.CoverImagePath))
        .ToList();

    private async Task<Guid?> LastBookIdAsync()
    {
        // the light list finds the book; only that one book is read with its chapters
        var books = await _data.LoadLibraryAsync();
        var last = books.FirstOrDefault(candidate => candidate.IsNowPlaying)
                   ?? books.Where(candidate => candidate.DateLastPlayed != null)
                       .OrderByDescending(candidate => candidate.DateLastPlayed)
                       .FirstOrDefault();
        return last?.Id;
    }

    /// <summary>Stops and unloads the open book when it is the one being removed from the library.</summary>
    public void Close(Guid bookId)
    {
        if (Book?.Id != bookId) return;
        _stats.OnInterrupted();
        _player.Stop();
        Book = null;
        PendingOffer = null;
        _sleepTimerEnd = null;
        _chapterTimer = null;
        Changed?.Invoke();
    }

    public async void PlayPause()
    {
        if (Book is not { } book) return;
        if (WantsToPlay)
        {
            _player.Pause();
            return;
        }

        // The first Play after the app came to the front looks at the other devices first: once
        // this device plays, its position is the newest and another device's place is never offered.
        if (!_checkedSincePlay && !_checkingBeforePlay)
        {
            _checkingBeforePlay = true;
            try
            {
                await Task.WhenAny(LookForOtherDevicesAsync(book.Id), Task.Delay(BeforePlayWait));
            }
            finally
            {
                _checkingBeforePlay = false;
            }

            if (Book?.Id != book.Id || WantsToPlay) return;
            if (PendingOffer != null)
            {
                // the question is on screen; either answer starts playback
                _playAfterAnswer = true;
                Changed?.Invoke();
                return;
            }
        }
        else if (_checkingBeforePlay) return;

        StartPlayback();
    }

    private void StartPlayback()
    {
        _checkedSincePlay = true;
        // Play on a finished book starts it over instead of doing nothing
        if (_player.HasEnded) SeekTo(0, 0);
        _player.Play();
    }

    public void Pause() => _player.Pause();

    /// <summary>Skips forward or back in the book, across files, stopping at its start and end.</summary>
    public void Skip(double seconds)
    {
        if (Book is not { } book) return;
        if (PlaybackPosition.Skip(FileDurations, book.CurrentSourceFileIndex, CurrentFileMs, seconds) is { } target)
            SeekTo(target.SourceIndex, target.PositionMs);
    }

    public void SeekBook(double bookPositionMs)
    {
        if (Book == null) return;
        var (sourceIndex, positionMs) = PlayerProgress.Locate(FileDurations, bookPositionMs);
        SeekTo(sourceIndex, positionMs);
    }

    /// <summary>Seeks to a position inside the current chapter.</summary>
    public void SeekChapter(double chapterPositionMs)
    {
        if (CurrentChapter is { } chapter)
            SeekTo(chapter.ParentSourceFileIndex, chapter.StartTime + Math.Max(0, chapterPositionMs));
    }

    public void GoToChapter(ChapterInfo chapter) => SeekTo(chapter.ParentSourceFileIndex, chapter.StartTime);

    public void NextChapter()
    {
        if (Book is { } book && PlaybackPosition.Neighbor(book.Chapters, book.CurrentChapterIndex ?? 0, 1) is { } next)
            GoToChapter(next);
    }

    /// <summary>Back to the start of the chapter, or to the previous chapter when already near its start.</summary>
    public void PreviousChapter()
    {
        if (Book is not { } book || CurrentChapter is not { } chapter) return;
        var intoChapterMs = CurrentFileMs - chapter.StartTime;
        var target = intoChapterMs > 3000
            ? chapter
            : PlaybackPosition.Neighbor(book.Chapters, chapter.Index, -1) ?? chapter;
        GoToChapter(target);
    }

    public void SetSpeed(double speed)
    {
        if (Book is not { } book) return;
        book.PlaybackSpeed = speed;
        _player.SetSpeed(speed);
        _ = SaveAsync();
        Changed?.Invoke();
    }

    /// <summary>Call when the app goes to the background or is about to close.</summary>
    public async Task FlushAsync()
    {
        ReadPosition();
        await SaveAsync();
        await _stats.FlushAsync();
        await _sync.PushAsync(force: true);
    }

    /// <summary>
    ///     Another device listened to the open book more recently and is at a different place. The
    ///     player page shows this until the listener answers; nothing changes before that, and an
    ///     unanswered offer is simply asked again the next time the book is opened.
    /// </summary>
    public PositionOffer? PendingOffer { get; private set; }

    /// <summary>The listener chose to continue where the other device stopped.</summary>
    public void AcceptOffer()
    {
        if (PendingOffer is not { } offer) return;
        PendingOffer = null;
        if (Book is { } book && book.Id == offer.BookId)
        {
            SeekBook(offer.PositionSeconds * 1000);
            // from now on this device's position is the newest one
            book.DateLastPlayed = DateTime.Now;
            _ = SaveAsync();
        }

        PlayIfAsked();
        Changed?.Invoke();
    }

    private void PlayIfAsked()
    {
        if (!_playAfterAnswer) return;
        _playAfterAnswer = false;
        if (Book != null && !WantsToPlay) StartPlayback();
    }

    /// <summary>The listener chose to stay; this state of the other device is not offered again.</summary>
    public void DeclineOffer()
    {
        if (PendingOffer is not { } offer) return;
        PendingOffer = null;
        _sync.Decline(offer);
        PlayIfAsked();
        Changed?.Invoke();
    }

    /// <summary>
    ///     False while the app is in the background; the app sets it. Nobody could see an offer
    ///     then, so the sync folder is not read for one.
    /// </summary>
    public bool IsInForeground
    {
        get => _isInForeground;
        set
        {
            // after a while in the background another device may have moved on
            if (!value) _checkedSincePlay = false;
            _isInForeground = value;
        }
    }

    private bool _isInForeground = true;

    // true once this device played since the app last came to the front; until then Play checks first
    private bool _checkedSincePlay;
    private bool _checkingBeforePlay;
    private bool _playAfterAnswer;

    /// <summary>How long Play waits for the sync folder before it plays anyway.</summary>
    private static readonly TimeSpan BeforePlayWait = TimeSpan.FromSeconds(3);

    /// <summary>
    ///     When the app comes to the front the sync folder is read right away and twice more a little
    ///     later: a cloud app often needs some seconds to fetch a file another device wrote.
    /// </summary>
    private static readonly TimeSpan[] ComingForwardRetries = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15)];

    private int _comingForward;

    /// <summary>The app's window or the player page came to the front.</summary>
    public async Task CameForwardAsync()
    {
        IsInForeground = true;
        var round = ++_comingForward;
        await CheckOtherDevicesAsync();
        foreach (var delay in ComingForwardRetries)
        {
            await Task.Delay(delay);
            // a newer call took over, or the listener started playing or left the app
            if (round != _comingForward || !IsInForeground || WantsToPlay) return;
            await CheckOtherDevicesAsync();
        }
    }

    /// <summary>
    ///     Looks again whether another device is further in the open book: when the app comes back to
    ///     the front and every little while on the player page. Not while playing: then this device's
    ///     position is the newest anyway.
    /// </summary>
    public Task CheckOtherDevicesAsync() =>
        IsInForeground && Book is { } book && !WantsToPlay ? LookForOtherDevicesAsync(book.Id) : Task.CompletedTask;

    // The book is open already; the other devices are read in the background and the question
    // may appear a moment later.
    private async Task LookForOtherDevicesAsync(Guid bookId)
    {
        try
        {
            var offer = await _sync.OfferForAsync(bookId);
            if (offer == null) return;
            // awaited, so Play sees the question once this returns
            await MainThread.InvokeOnMainThreadAsync(() =>
            {
                if (Book?.Id != bookId) return;
                // the same question is on screen already
                if (PendingOffer is { } shown && shown.BookId == offer.BookId &&
                    shown.UpdatedUtc == offer.UpdatedUtc) return;
                PendingOffer = offer;
                Changed?.Invoke();
            });
        }
        catch (Exception e)
        {
            System.Diagnostics.Debug.WriteLine("[Sync] offer failed: " + e);
        }
    }

    private void SeekTo(int sourceIndex, double positionMs)
    {
        if (Book is not { } book) return;
        // a jump is not listening time
        _stats.OnInterrupted();
        _player.Seek(sourceIndex, positionMs);
        Apply(book, sourceIndex, positionMs);
        // a jump past the chapter the timer waits for: the listener moved on, the timer would only pause at once
        if (_chapterTimer?.HasReachedEnd(book.CurrentSourceFileIndex, CurrentFileMs) == true) _chapterTimer = null;
        Changed?.Invoke();
    }

    private void EnsureTimer()
    {
        if (_timer != null) return;
        _timer = Application.Current!.Dispatcher.CreateTimer();
        _timer.Interval = TickInterval;
        _timer.Tick += (_, _) => OnTick();
        _timer.Start();
    }

    private void OnTick()
    {
        if (Book is not { } book) return;
        if (!_player.IsPlaying) return;

        var wasCompleted = book.IsCompleted;
        ReadPosition();
        book.DateLastPlayed = DateTime.Now;
        _ = _sync.PushAsync(force: false);
        _stats.OnPosition(book.Id, book.CurrentSourceFileIndex, CurrentFileMs / 1000, book.PlaybackSpeed);
        // only reaching the end while listening counts as finishing, not a jump to the end
        if (!wasCompleted && book.IsCompleted) _ = _stats.OnCompletedAsync(book.Id);

        CheckSleepTimer();

        var now = DateTime.UtcNow;
        if (now - _lastSave >= SaveInterval) _ = SaveAsync();
        if (now - _lastStatsFlush >= TimeSpan.FromSeconds(30))
        {
            _lastStatsFlush = now;
            _ = _stats.FlushAsync();
        }

        Changed?.Invoke();
    }

    private void ReadPosition()
    {
        if (Book is { } book && book.SourcePaths.Count > 0) Apply(book, _player.SourceIndex, _player.PositionMs);
    }

    private static void Apply(Audiobook book, int sourceIndex, double positionMs)
    {
        sourceIndex = Math.Clamp(sourceIndex, 0, book.SourcePaths.Count - 1);
        book.CurrentSourceFileIndex = sourceIndex;
        book.SourcePaths[sourceIndex].CurrentTimeMs = (int)Math.Max(0, positionMs);
        if (PlaybackPosition.ChapterAt(book.Chapters, sourceIndex, positionMs) is { } chapter)
            book.CurrentChapterIndex = chapter.Index;

        if (book.Duration > 0)
        {
            var bookMs = PlayerProgress.BookPositionMs(book.SourcePaths.Select(file => (double)file.Duration),
                sourceIndex, positionMs);
            book.Progress = Math.Ceiling(bookMs / (book.Duration * 1000.0) * 100);
            // same rule as on Windows; jumping back into a finished book makes it unfinished again
            book.IsCompleted = book.Progress >= 99.9;
        }
    }

    private void OnPlayerStateChanged()
    {
        if (Book == null) return;
        ReadPosition();
        if (!_player.IsPlaying)
        {
            // pausing is the moment a listener may put the phone away: save now
            _stats.OnInterrupted();
            _ = SaveAsync();
            _ = FlushStatsThenSyncAsync();
        }

        Changed?.Invoke();
    }

    // listening time first, so the state written for the other devices includes it
    private async Task FlushStatsThenSyncAsync()
    {
        await _stats.FlushAsync();
        await _sync.PushAsync(force: true);
    }

    private async void OnPlayerEnded()
    {
        if (Book is not { } book) return;
        // the last tick before the end normally recorded the completion already
        var wasCompleted = book.IsCompleted;
        book.Progress = 100;
        book.IsCompleted = true;
        // the book ended, so did its last chapter
        _chapterTimer = null;
        if (!wasCompleted) await _stats.OnCompletedAsync(book.Id);

        await SaveAsync();
        await _stats.FlushAsync();
        Changed?.Invoke();
    }

    private Task SaveAsync() => Book is { } book ? SaveAsync(book) : Task.CompletedTask;

    private async Task SaveAsync(Audiobook book)
    {
        _lastSave = DateTime.UtcNow;
        try
        {
            // the values are copied here, on the thread that changes them; the writing happens elsewhere
            await _data.SavePositionAsync(BookPosition.Of(book));
        }
        catch (Exception e)
        {
            System.Diagnostics.Debug.WriteLine("[Playback] save failed: " + e);
        }
    }
}
