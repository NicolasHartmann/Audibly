using Android.App;
using Android.Content;
using Android.Content.PM;
using AndroidX.Media3.Common;
using AndroidX.Media3.ExoPlayer;
using AndroidX.Media3.Session;
using Audibly.Mobile.Services;
using Android.Runtime;
using Google.Common.Util.Concurrent;

namespace Audibly.Mobile;

/// <summary>
///     Owns the player and its media session, so playback continues with the screen off and after
///     the app's pages are closed. Media3 shows the playback notification for this service itself.
///     The session is a media library: Android Auto and other media apps list the books and play one.
/// </summary>
[Service(Exported = true, ForegroundServiceType = ForegroundService.TypeMediaPlayback)]
[IntentFilter(["androidx.media3.session.MediaLibraryService", "android.media.browse.MediaBrowserService"])]
public class PlaybackService : MediaLibraryService
{
    private MediaLibrarySession? _session;

    public override void OnCreate()
    {
        base.OnCreate();

        // spoken word: pause for calls and other players, and when headphones are unplugged
        var audio = new AudioAttributes.Builder()!
            .SetUsage(C.UsageMedia)!
            .SetContentType(C.AudioContentTypeSpeech)!
            .Build()!;
        var player = new ExoPlayerBuilder(this)
            .SetAudioAttributes(audio, true)!
            .SetHandleAudioBecomingNoisy(true)!
            // without this the phone may put the CPU to sleep with the screen off and playback stalls
            .SetWakeMode(C.WakeModeLocal)!
            // the skip buttons of a car or the notification jump as far as the app's own
            .SetSeekBackIncrementMs(10_000)!
            .SetSeekForwardIncrementMs(30_000)!
            .Build()!;

        var builder = new MediaLibrarySession.Builder(this, player, new LibraryCallback());
        // tapping the playback notification opens the app
        if (PackageManager?.GetLaunchIntentForPackage(PackageName!) is { } launch)
            builder.SetSessionActivity(PendingIntent.GetActivity(this, 0, launch,
                PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent)!);
        _session = builder.Build();
    }

    // the binding names the library's override differently and keeps the plain session one as well
    public override MediaLibrarySession? OnGetSessionFromMediaLibraryService(MediaSession.ControllerInfo? controllerInfo) =>
        _session;

    public override MediaSession? OnGetSession(MediaSession.ControllerInfo? controllerInfo) => _session;

    public override void OnTaskRemoved(Intent? rootIntent)
    {
        // swiping the app away while paused ends the service; while playing it keeps going
        var player = _session?.Player;
        if (player is null || !player.PlayWhenReady || player.MediaItemCount == 0) StopSelf();
    }

    public override void OnDestroy()
    {
        _session?.Player?.Release();
        _session?.Release();
        _session = null;
        base.OnDestroy();
    }

    /// <summary>
    ///     What a car sees: one folder with the books, the last listened first. Picking a book opens
    ///     it through the app's <see cref="PlaybackCoordinator" />, so position, statistics and sync
    ///     work as when it is opened on the phone.
    /// </summary>
    private sealed class LibraryCallback : Java.Lang.Object, MediaLibrarySession.ICallback
    {
        private const string RootId = "root";
        private const string BookPrefix = "book:";

        private static IServiceProvider? Services => IPlatformApplication.Current?.Services;

        public IListenableFuture OnGetLibraryRoot(MediaLibrarySession session, MediaSession.ControllerInfo browser,
            LibraryParams? @params) =>
            JavaFuture.Done(LibraryResult.OfItem(Folder(), @params))!;

        public IListenableFuture OnGetItem(MediaLibrarySession session, MediaSession.ControllerInfo browser,
            string mediaId) =>
            Run(async () =>
            {
                if (mediaId == RootId) return LibraryResult.OfItem(Folder(), null);
                var entry = (await LibraryAsync()).FirstOrDefault(book => BookPrefix + book.Id.ToString("N") == mediaId);
                return entry == null ? LibraryResult.OfError(LibraryResult.ResultErrorBadValue) : LibraryResult.OfItem(Item(entry), null);
            });

        public IListenableFuture OnGetChildren(MediaLibrarySession session, MediaSession.ControllerInfo browser,
            string parentId, int page, int pageSize, LibraryParams? @params) =>
            Run(async () =>
            {
                if (parentId != RootId) return LibraryResult.OfItemList(new List<MediaItem>(), @params);
                var items = (await LibraryAsync())
                    .OrderByDescending(book => book.DateLastPlayed ?? DateTime.MinValue)
                    .ThenBy(book => book.Title, StringComparer.CurrentCultureIgnoreCase)
                    .Skip(Math.Max(0, page) * Math.Max(1, pageSize))
                    .Take(Math.Max(1, pageSize))
                    .Select(Item)
                    .ToList();
                return LibraryResult.OfItemList(items, @params);
            });

        /// <summary>
        ///     A book picked in the car arrives as its id; the app's own controller sends the files
        ///     themselves, which pass unchanged.
        /// </summary>
        public IListenableFuture OnSetMediaItems(MediaSession mediaSession, MediaSession.ControllerInfo controller,
            IList<MediaItem> mediaItems, int startIndex, long startPositionMs)
        {
            var requested = mediaItems.Count == 1 ? mediaItems[0].MediaId : null;
            if (requested == null || !requested.StartsWith(BookPrefix, StringComparison.Ordinal) ||
                !Guid.TryParseExact(requested[BookPrefix.Length..], "N", out var bookId))
                return JavaFuture.Done(
                    new MediaSession.MediaItemsWithStartPosition(mediaItems, startIndex, startPositionMs))!;

            return Run(async () => Start(mediaSession,
                await (Coordinator()?.OpenForMediaRequestAsync(bookId) ?? Task.FromResult<PlaybackStart?>(null))));
        }

        /// <summary>The car's resume button and "play" without a pick: the open book or the last one.</summary>
        public IListenableFuture OnPlaybackResumption(MediaSession mediaSession, MediaSession.ControllerInfo controller) =>
            Run(async () => Start(mediaSession,
                await (Coordinator()?.ResumeForMediaRequestAsync() ?? Task.FromResult<PlaybackStart?>(null))));

        private static Java.Lang.Object Start(MediaSession session, PlaybackStart? start)
        {
            if (start == null) throw new InvalidOperationException("The book is not in the library.");
            session.Player.SetPlaybackSpeed((float)start.Speed);
            return new MediaSession.MediaItemsWithStartPosition(PlaybackMediaItems.From(start.Items),
                Math.Clamp(start.SourceIndex, 0, Math.Max(0, start.Items.Count - 1)), (long)Math.Max(0, start.PositionMs));
        }

        private static PlaybackCoordinator? Coordinator() => Services?.GetService(typeof(PlaybackCoordinator)) as PlaybackCoordinator;

        private static Task<List<LibraryEntry>> LibraryAsync() =>
            Services?.GetService(typeof(AppData)) is AppData data ? data.LoadLibraryAsync() : Task.FromResult(new List<LibraryEntry>());

        private static MediaItem Folder() => new MediaItem.Builder()!
            .SetMediaId(RootId)!
            .SetMediaMetadata(new MediaMetadata.Builder()!
                .SetTitle("Audiobooks")!
                .SetIsBrowsable(Java.Lang.Boolean.True)!
                .SetIsPlayable(Java.Lang.Boolean.False)!
                .SetMediaType(Java.Lang.Integer.ValueOf(MediaMetadata.MediaTypeFolderAudioBooks))!
                .Build())!
            .Build()!;

        private static MediaItem Item(LibraryEntry book) => new MediaItem.Builder()!
            .SetMediaId(BookPrefix + book.Id.ToString("N"))!
            .SetMediaMetadata(new MediaMetadata.Builder()!
                .SetTitle(book.Title ?? "Audiobook")!
                .SetArtist(book.Author)!
                .SetIsBrowsable(Java.Lang.Boolean.False)!
                .SetIsPlayable(Java.Lang.Boolean.True)!
                .SetMediaType(Java.Lang.Integer.ValueOf(MediaMetadata.MediaTypeAudioBook))!
                .Build())!
            .Build()!;

        // The app's playback state lives on the main thread; the answer goes back through a future.
        private static IListenableFuture Run(Func<Task<Java.Lang.Object>> work)
        {
            var future = new JavaFuture();
            MainThread.BeginInvokeOnMainThread(async () =>
            {
                try
                {
                    future.Set(await work());
                }
                catch (Exception e)
                {
                    System.Diagnostics.Debug.WriteLine("[Library] " + e);
                    future.Fail(new Java.Lang.IllegalStateException(e.Message));
                }
            });
            return future.Future;
        }
    }
}

/// <summary>
///     Guava's SettableFuture, which Media3 expects answers in. The .NET binding of Guava leaves the
///     class out, but it is part of the app through Media3, so it is called directly.
/// </summary>
internal sealed class JavaFuture
{
    private static readonly IntPtr Class = JNIEnv.FindClass("com/google/common/util/concurrent/SettableFuture");
    private static readonly IntPtr CreateMethod =
        JNIEnv.GetStaticMethodID(Class, "create", "()Lcom/google/common/util/concurrent/SettableFuture;");
    private static readonly IntPtr SetMethod = JNIEnv.GetMethodID(Class, "set", "(Ljava/lang/Object;)Z");
    private static readonly IntPtr SetExceptionMethod =
        JNIEnv.GetMethodID(Class, "setException", "(Ljava/lang/Throwable;)Z");

    private readonly Java.Lang.Object _future;

    public JavaFuture()
    {
        _future = Java.Lang.Object.GetObject<Java.Lang.Object>(JNIEnv.CallStaticObjectMethod(Class, CreateMethod),
            JniHandleOwnership.TransferLocalRef)!;
        Future = _future.JavaCast<IListenableFuture>()!;
    }

    public IListenableFuture Future { get; }

    public void Set(Java.Lang.Object? value) => JNIEnv.CallBooleanMethod(_future.Handle, SetMethod, new JValue(value));

    public void Fail(Java.Lang.Throwable error) =>
        JNIEnv.CallBooleanMethod(_future.Handle, SetExceptionMethod, new JValue(error));

    /// <summary>A future that already holds its value.</summary>
    public static IListenableFuture Done(Java.Lang.Object value)
    {
        var future = new JavaFuture();
        future.Set(value);
        return future.Future;
    }
}
