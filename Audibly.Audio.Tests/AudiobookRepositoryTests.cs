using System.Data.Common;
using Audibly.Models;
using Audibly.Repository.Sql;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Audibly.Audio.Tests;

/// <summary>
///     Loading books with their files and chapters. Joining both lists in one query returns
///     files × chapters rows per book, which took seconds for books with many files.
/// </summary>
public sealed class AudiobookRepositoryTests : IDisposable
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), "audibly-repo-" + Guid.NewGuid().ToString("N") + ".db");
    private readonly CommandLog _log = new();
    private readonly DbContextOptions<AudiblyContext> _options;
    private readonly Audiobook _book;

    public AudiobookRepositoryTests()
    {
        _options = new DbContextOptionsBuilder<AudiblyContext>()
            .UseSqlite("Data Source=" + _file + ";Pooling=False")
            .AddInterceptors(_log)
            .Options;
        using var db = new AudiblyContext(_options);
        db.Database.Migrate();

        _book = NewBook("Book", files: 3, chaptersPerFile: 4);
        _book.IsNowPlaying = true;
        db.Audiobooks.Add(_book);
        db.Audiobooks.Add(NewBook("Other", files: 2, chaptersPerFile: 1));
        db.SaveChanges();
        _log.Commands.Clear();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_file);
    }

    private static Audiobook NewBook(string title, int files, int chaptersPerFile)
    {
        var book = new Audiobook
        {
            Title = title, Author = "Author", Composer = "", Description = "", CoverImagePath = "", ThumbnailPath = "",
            SourcePaths = [], Chapters = []
        };
        // stored in reverse, so only the query's ordering puts them in order
        for (var file = files - 1; file >= 0; file--)
        {
            book.SourcePaths.Add(new SourceFile { Index = file, FilePath = $"{title}-{file}.mp3", Duration = 600 });
            for (var chapter = chaptersPerFile - 1; chapter >= 0; chapter--)
            {
                var index = file * chaptersPerFile + chapter;
                book.Chapters.Add(new ChapterInfo
                {
                    Index = index, ParentSourceFileIndex = file, Title = $"Chapter {index}", UniqueID = "", Subtitle = ""
                });
            }
        }

        return book;
    }

    private SqlAudiobookRepository Repository() => new(new AudiblyContext(_options));

    private void AssertFilesAndChaptersInOrder(Audiobook? book)
    {
        Assert.NotNull(book);
        Assert.Equal([0, 1, 2], book.SourcePaths.Select(file => file.Index));
        Assert.Equal(Enumerable.Range(0, 12), book.Chapters.Select(chapter => chapter.Index));
        // files × chapters would be 3 × 12 rows for this book
        // (a filter on the files may still appear as EXISTS in the chapters' query)
        Assert.DoesNotContain(_log.Commands,
            sql => sql.Contains("JOIN \"SourceFiles\"") && sql.Contains("JOIN \"Chapters\""));
    }

    [Fact]
    public async Task All_books_load_files_and_chapters_without_joining_them()
    {
        var books = (await Repository().GetAsync()).ToList();

        Assert.Equal(["Book", "Other"], books.Select(book => book.Title));
        AssertFilesAndChaptersInOrder(books[0]);
        Assert.Equal(2, books[1].SourcePaths.Count);
    }

    [Fact]
    public async Task All_books_come_last_listened_first_then_unplayed_by_title()
    {
        using (var db = new AudiblyContext(_options))
        {
            var zeta = NewBook("Zeta", files: 1, chaptersPerFile: 1);
            zeta.DateLastPlayed = new DateTime(2026, 12, 1);
            var alpha = NewBook("Alpha", files: 1, chaptersPerFile: 1);
            alpha.DateLastPlayed = new DateTime(2026, 12, 10);
            db.Audiobooks.AddRange(zeta, alpha, NewBook("Beta", files: 1, chaptersPerFile: 1));
            db.SaveChanges();
        }

        var titles = (await Repository().GetAsync()).Select(book => book.Title);

        Assert.Equal(["Alpha", "Zeta", "Beta", "Book", "Other"], titles);
    }

    [Fact]
    public async Task One_book_loads_files_and_chapters_without_joining_them() =>
        AssertFilesAndChaptersInOrder(await Repository().GetAsync(_book.Id));

    [Fact]
    public async Task Now_playing_loads_files_and_chapters_without_joining_them() =>
        AssertFilesAndChaptersInOrder(await Repository().GetNowPlayingAsync());

    [Fact]
    public async Task Book_by_file_loads_files_and_chapters_without_joining_them() =>
        AssertFilesAndChaptersInOrder(await Repository().GetByFilePathAsync("Book-1.mp3"));

    [Fact]
    public async Task Books_with_files_only_never_read_chapters()
    {
        var books = (await Repository().GetWithFilesAsync()).ToList();

        Assert.Equal(["Book", "Other"], books.Select(book => book.Title));
        Assert.Equal([0, 1, 2], books[0].SourcePaths.Select(file => file.Index));
        Assert.Empty(books[0].Chapters);
        Assert.DoesNotContain(_log.Commands, sql => sql.Contains("\"Chapters\""));
    }

    private sealed class CommandLog : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result)
        {
            Commands.Add(command.CommandText);
            return base.ReaderExecuting(command, eventData, result);
        }
    }
}
