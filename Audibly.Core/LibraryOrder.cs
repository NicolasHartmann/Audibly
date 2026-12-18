using System;
using System.Collections.Generic;
using System.Linq;

namespace Audibly.Core;

/// <summary>
///     The library's order: the book listened to last first, then the others by when they were
///     last listened to; books never listened to after them, by title. The database query
///     (SqlAudiobookRepository.GetAsync) sorts the same way; this re-sorts a list already loaded.
/// </summary>
public static class LibraryOrder
{
    public static List<T> Sort<T>(IEnumerable<T> books, Func<T, DateTime?> lastPlayed, Func<T, string?> title) =>
        books.OrderBy(book => lastPlayed(book) == null)
            .ThenByDescending(lastPlayed)
            // ordinal, as SQLite compares titles
            .ThenBy(title, StringComparer.Ordinal)
            .ToList();
}
