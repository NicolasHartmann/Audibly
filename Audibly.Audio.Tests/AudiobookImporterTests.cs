using ATL;
using Audibly.Core.Import;
using Xunit;

namespace Audibly.Audio.Tests;

public sealed class AudiobookImporterTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "audibly-import-" + Guid.NewGuid().ToString("N"));

    public AudiobookImporterTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, true);
        }
        catch (IOException)
        {
            // a leftover temp folder is not worth failing a test for
        }
    }

    /// <summary>Writes a silent WAV file and, when given, its tags.</summary>
    private AudioFileSource Wav(string name, int seconds, string? title = null, string? artist = null,
        string? album = null)
    {
        const int sampleRate = 8000;
        var path = Path.Combine(_folder, name);
        var dataBytes = sampleRate * 2 * seconds;
        using (var writer = new BinaryWriter(File.Create(path)))
        {
            writer.Write("RIFF"u8);
            writer.Write(36 + dataBytes);
            writer.Write("WAVEfmt "u8);
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)1);
            writer.Write(sampleRate);
            writer.Write(sampleRate * 2);
            writer.Write((short)2);
            writer.Write((short)16);
            writer.Write("data"u8);
            writer.Write(dataBytes);
            writer.Write(new byte[dataBytes]);
        }

        if (title != null || artist != null || album != null)
        {
            var track = new Track(path);
            if (title != null) track.Title = title;
            if (artist != null) track.Artist = artist;
            if (album != null) track.Album = album;
            Assert.True(track.Save());
        }

        // a location that is not a path, as on Android, proves the importer only uses the stream
        return new AudioFileSource("content://books/" + name, name, () => File.OpenRead(path));
    }

    [Fact]
    public void ASingleFileBecomesABookWithOneChapter()
    {
        var imported = AudiobookImporter.Create([Wav("book.wav", 3, "The Title", "The Author")]);

        var book = imported.Audiobook;
        Assert.Equal("The Title", book.Title);
        Assert.Equal("The Author", book.Author);
        Assert.Equal(3, book.Duration);
        Assert.Equal(1.0, book.PlaybackSpeed);
        Assert.Equal(1.0, book.Volume);
        Assert.Equal(0, book.CurrentSourceFileIndex);
        Assert.Equal(0, book.CurrentChapterIndex);
        var file = Assert.Single(book.SourcePaths);
        Assert.Equal("content://books/book.wav", file.FilePath);
        Assert.Equal(3, file.Duration);
        var chapter = Assert.Single(book.Chapters);
        Assert.Equal(0u, chapter.StartTime);
        Assert.Equal(3000u, chapter.EndTime);
        Assert.Equal("The Title", chapter.Title);
    }

    [Fact]
    public void FilesThatShareATitleGetTheirFileNamesAsChapterTitles()
    {
        var imported = AudiobookImporter.Create(
        [
            Wav("Story - 01.wav", 2, "Story", "Author"),
            Wav("Story - 02.wav", 3, "Story", "Author"),
            Wav("Story - 03.wav", 2, "Story", "Author")
        ]);

        var book = imported.Audiobook;
        Assert.Equal("Story", book.Title);
        Assert.Equal(7, book.Duration);
        Assert.Equal([0, 1, 2], book.SourcePaths.Select(file => file.Index));
        Assert.Equal(["Story - 01", "Story - 02", "Story - 03"], book.Chapters.Select(chapter => chapter.Title));
        Assert.Equal([0, 1, 2], book.Chapters.Select(chapter => chapter.Index));
        Assert.Equal([0, 1, 2], book.Chapters.Select(chapter => chapter.ParentSourceFileIndex));
        Assert.Equal(3000u, book.Chapters[1].EndTime);
    }

    [Fact]
    public void ABookOfSeveralFilesIsNamedAfterItsAlbum()
    {
        var book = AudiobookImporter.Create(
        [
            Wav("01.wav", 2, "Chapter 1", "Author", "The Whole Book"),
            Wav("02.wav", 2, "Chapter 2", "Author", "The Whole Book")
        ]).Audiobook;

        Assert.Equal("The Whole Book", book.Title);
        Assert.Equal(["Chapter 1", "Chapter 2"], book.Chapters.Select(chapter => chapter.Title));
    }

    [Fact]
    public void ASingleFileKeepsItsOwnTitleEvenWithAnAlbum() =>
        Assert.Equal("The Title",
            AudiobookImporter.Create([Wav("one.wav", 2, "The Title", "Author", "Some Series")]).Audiobook.Title);

    [Fact]
    public void AFileWithoutTagsUsesItsFileNameAsTitle()
    {
        var book = AudiobookImporter.Create([Wav("Untagged Book.wav", 2)]).Audiobook;

        Assert.Equal("Untagged Book", book.Title);
        Assert.Equal("Untagged Book", Assert.Single(book.Chapters).Title);
        Assert.Null(AudiobookImporter.Create([Wav("other.wav", 2)]).CoverImage);
    }

    [Fact]
    public void CreateNeedsAtLeastOneFile() =>
        Assert.Throws<ArgumentException>(() => AudiobookImporter.Create([]));

    [Fact]
    public void ASubfolderIsOneBookAndARootFileIsItsOwnBook()
    {
        var books = AudiobookImporter.GroupIntoBooks(
        [
            ("root", "Single.m4b", "single"),
            ("root/Series", "Part 2.mp3", "p2"),
            ("root/Series", "Part 10.mp3", "p10"),
            ("root/Series", "Part 1.mp3", "p1"),
            ("root", "Another.mp3", "another"),
            ("root/Series", "cover.jpg", "cover"),
            ("root", "notes.txt", "notes")
        ], "root");

        Assert.Equal(3, books.Count);
        Assert.Contains(books, book => book.SequenceEqual(["single"]));
        Assert.Contains(books, book => book.SequenceEqual(["another"]));
        // natural order: 2 before 10
        Assert.Contains(books, book => book.SequenceEqual(["p1", "p2", "p10"]));
    }

    [Fact]
    public void GroupingIgnoresCaseOfExtensionsAndEmptyFolders()
    {
        var books = AudiobookImporter.GroupIntoBooks(
            [("root/A", "One.MP3", "one"), ("root/B", "readme.txt", "readme"), ("root/C/Deep", "x.M4A", "deep")], "root");

        Assert.Equal(2, books.Count);
        Assert.Contains(books, book => book.SequenceEqual(["one"]));
        Assert.Contains(books, book => book.SequenceEqual(["deep"]));
    }

    [Fact]
    public void DirectoryScanFindsOneBookPerAudioFolderAndKeepsLooseFilesSeparate()
    {
        var loose = CreateFile("Standalone.M4B");
        var looseSecond = CreateFile("Standalone 2.m4a");
        var partTen = CreateFile("Series/Book/Part 10.mp3");
        var partTwo = CreateFile("Series/Book/Part 2.MP3");
        var nestedBook = CreateFile("Series/Book/Another Book/single.m4a");
        CreateFile("Series/Book/cover.jpg");
        Directory.CreateDirectory(Path.Combine(_folder, "Empty"));

        var books = AudiobookImporter.ScanDirectory(_folder, CancellationToken.None);

        Assert.Equal(4, books.Count);
        Assert.Contains(books, book => book.SequenceEqual([loose]));
        Assert.Contains(books, book => book.SequenceEqual([looseSecond]));
        Assert.Contains(books, book => book.SequenceEqual([partTwo, partTen]));
        Assert.Contains(books, book => book.SequenceEqual([nestedBook]));
    }

    [Fact]
    public void CancelledDirectoryScanStopsBeforeLookingForFiles()
    {
        var missingDirectory = Path.Combine(_folder, "missing");
        Assert.Throws<OperationCanceledException>(() =>
            AudiobookImporter.ScanDirectory(missingDirectory, new CancellationToken(true)));
    }

    [Fact]
    public void SelectedFilesSortByFileNameAcrossFolders()
    {
        string[] paths = ["A/Part 10.mp3", "B/part 2.MP3", "A/Part 1.mp3"];

        Assert.Equal([paths[2], paths[1], paths[0]],
            AudiobookImporter.OrderByNaturalFileName(paths, Path.GetFileName));
    }

    [Fact]
    public void ScanDirectoriesMergesSeveralFolders()
    {
        var first = CreateFile("A/Book One/1.mp3");
        var second = CreateFile("B/Book Two/1.mp3");

        var books = AudiobookImporter.ScanDirectories(
            [Path.Combine(_folder, "A"), Path.Combine(_folder, "B")], CancellationToken.None);

        Assert.Equal(2, books.Count);
        Assert.Equal([first], books[0]);
        Assert.Equal([second], books[1]);
    }

    [Fact]
    public void ScanDirectoriesMakesOneBookOfAPickedBookFolder()
    {
        var partTen = CreateFile("Book/Part 10.mp3");
        var partTwo = CreateFile("Book/Part 2.mp3");

        var books = AudiobookImporter.ScanDirectories([Path.Combine(_folder, "Book")], CancellationToken.None);

        Assert.Single(books);
        Assert.Equal([partTwo, partTen], books[0]);
    }

    [Fact]
    public void ScanDirectoriesKeepsLooseM4bBooksApart()
    {
        // a folder of single-file books, as many libraries are kept
        var first = CreateFile("Library/First.m4b");
        var second = CreateFile("Library/Second.M4B");

        var books = AudiobookImporter.ScanDirectories([Path.Combine(_folder, "Library")], CancellationToken.None);

        Assert.Equal(2, books.Count);
        Assert.Contains(books, book => book.SequenceEqual([first]));
        Assert.Contains(books, book => book.SequenceEqual([second]));
    }

    [Fact]
    public void ScanDirectoriesSkipsBooksFoundTwice()
    {
        var bookA = CreateFile("library/BookA/1.mp3");
        var bookB = CreateFile("library/BookB/1.mp3");

        var books = AudiobookImporter.ScanDirectories(
            [Path.Combine(_folder, "library"), Path.Combine(_folder, "LIBRARY", "BookA")], CancellationToken.None);

        Assert.Equal(2, books.Count);
        Assert.Contains(books, book => book.SequenceEqual([bookA]));
        Assert.Contains(books, book => book.SequenceEqual([bookB]));
    }

    [Fact]
    public void ScanDirectoriesWithNoPathsIsEmpty() =>
        Assert.Empty(AudiobookImporter.ScanDirectories([], CancellationToken.None));

    /// <summary>Album tags by path below the test folder ("a/1.mp3"), instead of real tags.</summary>
    private Func<string, string?> Albums(Dictionary<string, string> albums) =>
        path => albums.GetValueOrDefault(Path.GetRelativePath(_folder, path).Replace('\\', '/'));

    [Fact]
    public void PickedFilesWithSameAlbumInOneFolderAreOneBook()
    {
        var two = CreateFile("a/2.mp3");
        var ten = CreateFile("a/10.mp3");
        var one = CreateFile("a/1.mp3");

        var books = AudiobookImporter.GroupPickedFiles([two, ten, one],
            Albums(new() { ["a/1.mp3"] = "X", ["a/2.mp3"] = "X", ["a/10.mp3"] = "x " }));

        Assert.Single(books);
        Assert.Equal([one, two, ten], books[0]);
    }

    [Fact]
    public void PickedM4bFilesAreBooksOfTheirOwn()
    {
        var x = CreateFile("a/x.m4b");
        var y = CreateFile("a/y.m4b");

        var books = AudiobookImporter.GroupPickedFiles([y, x], Albums(new() { ["a/x.m4b"] = "X", ["a/y.m4b"] = "X" }));

        Assert.Equal([[x], [y]], books);
    }

    [Fact]
    public void PickedFilesWithDifferentAlbumsAreSeparateBooks()
    {
        var one = CreateFile("a/1.mp3");
        var two = CreateFile("a/2.mp3");

        var books = AudiobookImporter.GroupPickedFiles([one, two], Albums(new() { ["a/1.mp3"] = "X", ["a/2.mp3"] = "Y" }));

        Assert.Equal([[one], [two]], books);
    }

    [Fact]
    public void SameAlbumInTwoFoldersIsTwoBooks()
    {
        var a = CreateFile("a/1.mp3");
        var b = CreateFile("b/1.mp3");

        var books = AudiobookImporter.GroupPickedFiles([b, a], Albums(new() { ["a/1.mp3"] = "X", ["b/1.mp3"] = "X" }));

        Assert.Equal([[a], [b]], books);
    }

    [Fact]
    public void UntaggedFilesOfOneFolderAreOneBook()
    {
        var one = CreateFile("a/1.mp3");
        var two = CreateFile("a/2.mp3");

        var books = AudiobookImporter.GroupPickedFiles([two, one], _ => null);

        Assert.Equal([[one, two]], books);
    }

    [Fact]
    public void UnreadableTagsCountAsNoAlbum()
    {
        var one = CreateFile("a/1.mp3");
        var two = CreateFile("a/2.mp3");

        var books = AudiobookImporter.GroupPickedFiles([one, two], _ => throw new IOException("corrupt"));

        Assert.Equal([[one, two]], books);
    }

    [Fact]
    public void NonAudioFilesAreIgnored() =>
        Assert.Empty(AudiobookImporter.GroupPickedFiles([CreateFile("a/book.epub"), CreateFile("a/notes.txt")],
            _ => null));

    [Fact]
    public void ScanSelectionMixesFoldersAndFiles()
    {
        var one = CreateFile("Lib/Book1/1.mp3");
        var two = CreateFile("Lib/Book1/2.mp3");
        var loose = CreateFile("c/x.m4b");

        var books = AudiobookImporter.ScanSelection([loose, Path.Combine(_folder, "Lib")], _ => null,
            CancellationToken.None);

        Assert.Equal([[one, two], [loose]], books);
    }

    [Fact]
    public void ScanSelectionImportsAFileInsideAPickedFolderOnce()
    {
        var one = CreateFile("Lib/Book1/1.mp3");

        var books = AudiobookImporter.ScanSelection([Path.Combine(_folder, "Lib"), one], _ => null,
            CancellationToken.None);

        Assert.Equal([[one]], books);
    }

    private string CreateFile(string relativePath)
    {
        var path = Path.GetFullPath(relativePath, _folder);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, []);
        return path;
    }
}
