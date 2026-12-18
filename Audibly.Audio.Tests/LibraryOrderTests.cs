using Audibly.Core;
using Xunit;

namespace Audibly.Audio.Tests;

public sealed class LibraryOrderTests
{
    private sealed record Book(string Title, DateTime? LastPlayed);

    [Fact]
    public void LastListenedComeFirstThenUnplayedByTitle()
    {
        Book[] books =
        [
            new("Zeta", new DateTime(2026, 12, 1)), new("Beta", null), new("A", null),
            new("Alpha", new DateTime(2026, 12, 10))
        ];

        var ordered = LibraryOrder.Sort(books, book => book.LastPlayed, book => book.Title);

        Assert.Equal(["Alpha", "Zeta", "A", "Beta"], ordered.Select(book => book.Title));
    }

    [Fact]
    public void BookJustListenedMovesToTheFront()
    {
        Book[] books = [new("First", new DateTime(2026, 12, 10)), new("Second", new DateTime(2026, 12, 18, 20, 0, 0))];

        var ordered = LibraryOrder.Sort(books, book => book.LastPlayed, book => book.Title);

        Assert.Equal("Second", ordered[0].Title);
    }
}
