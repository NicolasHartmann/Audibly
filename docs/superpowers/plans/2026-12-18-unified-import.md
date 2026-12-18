# One Import + Library by Last Listened — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** One "Import" action (file dialog with an extra "Import this folder" button, plus drag & drop) that decides the books by itself; library ordered by last listened.

**Architecture:** A pure grouping function in `Audibly.Core.Import.AudiobookImporter` turns any mix of picked files and folders into books (album tag read through a delegate, so it is testable without real tags). The app gets one `FileImportService.ImportPathsAsync` and one `MainViewModel.ImportPathsAsync` that the dialog and drag & drop both call. A COM dialog helper (`ImportDialog`) next to `FolderDialog` adds the folder button. Sorting moves into `SqlAudiobookRepository.GetAsync`.

**Tech Stack:** .NET 8, WinUI 3, EF Core (SQLite), ATL, xUnit (`Audibly.Audio.Tests`).

**Spec:** `docs/superpowers/specs/2026-12-18-unified-import-design.md`

## Global Constraints

- Windows only. `Audibly.Mobile` keeps compiling unchanged (it uses `AudiobookImporter.GroupIntoBooks`, which must not change behavior).
- Audio extensions stay `.m4b`, `.mp3`, `.m4a`; backup extension `.audibly`.
- No EPUB in the import. The EPUB attach in the Read Along panel stays.
- Duplicate detection stays as it is in `FileImportService.ImportBookAsync`.
- Summary text: `"{imported} imported, {skipped} already in the library, {failed} failed."` (existing copy from the folder import).
- Library order: `DateLastPlayed` descending, books without `DateLastPlayed` after them, ties and unplayed books by `Title`.
- Build/test: `dotnet test Audibly.Audio.Tests`; app: `dotnet build Audibly.App -c Debug -p:Platform=x64`, dev deploy via the scratchpad `redeploy-dev.ps1` (identity Audibly.DevTest; never touch the Store install).

## Review Focus

- A picked file that is also inside a picked folder → imported once (test in Task 1).
- Picked files from two different folders with the same album → two books, not one (test in Task 1).
- A file whose tags cannot be read (corrupt mp3) → treated as having no album, does not abort the scan (test in Task 1 via a throwing delegate; Task 2 wraps ATL in try/catch).
- Selection with only non-audio files (e.g. a .txt, or an .epub) → no books, summary says no supported audio files (test in Task 1: empty result; Task 3 shows the message).
- Two books listened at the same moment, or one unplayed book named "A" → order stays deterministic (test in Task 4).

---

### Task 1: Grouping any mix of files and folders into books

**Files:**
- Modify: `Audibly.Core/Import/AudiobookImporter.cs`
- Test: `Audibly.Audio.Tests/AudiobookImporterTests.cs`

**Interfaces:**
- Produces:
  - `public static IReadOnlyList<IReadOnlyList<string>> GroupPickedFiles(IReadOnlyList<string> files, Func<string, string?> readAlbum)`
  - `public static IReadOnlyList<IReadOnlyList<string>> ScanSelection(IEnumerable<string> paths, Func<string, string?> readAlbum, CancellationToken cancellationToken)`

Rules for `GroupPickedFiles` (only audio files are considered, others ignored):
- group by containing folder (case-insensitive), folders in natural order;
- within a folder every `.m4b` is its own book;
- the other files are grouped by album (trimmed, case-insensitive); files with empty/null album form one group together;
- a `readAlbum` that throws counts as null album;
- each book in natural file name order (`OrderByNaturalFileName`); books of one folder ordered by their first file name.

`ScanSelection`: paths that are directories go through `ScanDirectories`; the remaining existing files through `GroupPickedFiles`; folder books first, then file books; a book containing a file already taken by an earlier book is left out (same rule as `ScanDirectories`).

- [ ] **Step 1: Write the failing tests** (temp folder `_folder` exists in the test class; create empty files with `File.WriteAllText`; album via a dictionary delegate `p => albums.GetValueOrDefault(Path.GetFileName(p))`)

```csharp
[Fact] public void PickedFilesWithSameAlbumInOneFolderAreOneBook()
// a/2.mp3, a/10.mp3, a/1.mp3 all album "X" → one book [1, 2, 10]

[Fact] public void PickedM4bFilesAreBooksOfTheirOwn()
// a/x.m4b, a/y.m4b → two books

[Fact] public void PickedFilesWithDifferentAlbumsAreSeparateBooks()
// a/1.mp3 "X", a/2.mp3 "Y" → two books

[Fact] public void SameAlbumInTwoFoldersIsTwoBooks()
// a/1.mp3 "X", b/1.mp3 "X" → two books

[Fact] public void UntaggedFilesOfOneFolderAreOneBook()
// a/1.mp3, a/2.mp3 no album → one book

[Fact] public void UnreadableTagsCountAsNoAlbum()
// readAlbum throws for every file; a/1.mp3, a/2.mp3 → one book, no exception

[Fact] public void NonAudioFilesAreIgnored()
// GroupPickedFiles([a/book.epub, a/notes.txt]) → empty

[Fact] public void ScanSelectionMixesFoldersAndFiles()
// folder Lib/Book1/{1,2}.mp3 picked, plus loose c/x.m4b → [[Book1/1, Book1/2], [c/x.m4b]]

[Fact] public void ScanSelectionImportsAFileInsideAPickedFolderOnce()
// pick Lib (contains Lib/Book1/1.mp3) and Lib/Book1/1.mp3 → exactly one book
```

- [ ] **Step 2: Run to verify they fail**

Run: `dotnet test Audibly.Audio.Tests --filter "FullyQualifiedName~AudiobookImporterTests"`
Expected: build error, `GroupPickedFiles` / `ScanSelection` not defined.

- [ ] **Step 3: Implement both methods in `AudiobookImporter.cs`** following the rules above; reuse `AudioExtensions`, `NaturalOrder`, `SameFolder`, `ScanDirectories`.

- [ ] **Step 4: Run tests**

Run: `dotnet test Audibly.Audio.Tests --filter "FullyQualifiedName~AudiobookImporterTests"`
Expected: all pass, including the existing `ScanDirectories*` and `GroupIntoBooks*` tests.

- [ ] **Step 5: Commit** — `git commit -m "Import: group any mix of picked files and folders into books"`

---

### Task 2: One import entry in the service

**Files:**
- Modify: `Audibly.App/Services/FileImportService.cs`, `Audibly.App/Services/Interfaces/IImportFiles.cs`

**Interfaces:**
- Consumes: `AudiobookImporter.ScanSelection` (Task 1).
- Produces: `Task ImportPathsAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken, Func<int, int, string, BookImportStatus, Task> progressCallback)` on `IImportFiles`.

- [ ] **Step 1: Add `ImportPathsAsync`**: `Task.Run(() => AudiobookImporter.ScanSelection(paths, ReadAlbum, ct), ct)` then the existing private `ImportBooksAsync`. `private static string? ReadAlbum(string path)` returns `new Track(path).Album`, `null` on any exception.
- [ ] **Step 2: Remove `ImportDirectoriesAsync` and `ImportFromMultipleFilesAsync`** from service and interface (their callers go away in Task 3). Keep `ImportDirectoryAsync` (watched folders), `ImportFileAsync` (file activation), `ImportFromJsonAsync`.
- [ ] **Step 3: Build** — `dotnet build Audibly.App -c Debug -p:Platform=x64`. Expected: errors only at the old ViewModel callers (fixed in Task 3). Do Task 3 before committing if the build must be green; commit both together.

---

### Task 3: Dialog with folder button, one menu entry, drag & drop

**Files:**
- Create: `Audibly.App/Helpers/ImportDialog.cs`
- Modify: `Audibly.App/ViewModels/MainViewModel.cs`, `Audibly.App/Views/LibraryCardPage.xaml`, `Audibly.App/Views/LibraryCardPage.xaml.cs`
- Modify: `Audibly.ReadAlong/AudiobookImportSelection.cs` (delete), `Audibly.ReadAlong.Tests/Program.cs` (remove its 6 checks, lines 58-63)

**Interfaces:**
- Consumes: `IImportFiles.ImportPathsAsync` (Task 2).
- Produces:
  - `public static IReadOnlyList<string> ImportDialog.Pick(IntPtr owner)` — picked file paths, or the current folder's path when "Import this folder" was pressed; empty when cancelled.
  - `public async void MainViewModel.ImportAsync()` and `public async Task MainViewModel.ImportPathsAsync(IReadOnlyList<string> paths)`.

- [ ] **Step 1: `ImportDialog.Pick`** — same COM pattern as `FolderDialog` (`IFileOpenDialog`, `FosAllowMultiSelect | FosForceFileSystem`), file filter "Audiobooks (*.m4b;*.mp3;*.m4a;*.audibly)" plus "All files". Query `IFileDialogCustomize` (IID `e6fdd21a-163f-4975-9c8c-a69f1ba37034`) and `AddPushButton(1, "Import this folder")`. `Advise` an `IFileDialogEvents` + `IFileDialogControlEvents` (IID `36116642-d713-4b97-9b83-7484a9d00433`) sink: on `OnButtonClicked(1)` call `GetFolder` → remember its file-system path → `Close(0)`. After `Show`: remembered folder path wins, otherwise `GetResults`. Unadvise and release in `finally`. Window title "Import audiobooks", OK label "Import".
- [ ] **Step 2: `MainViewModel.ImportPathsAsync(paths)`** — the body of today's `ImportAudiobooksFromDirectoryAsync` (progress dialog "Importing Audiobooks", counters, cancellation, summary notification, `GetAudiobookListAsync`) calling `FileImporter.ImportPathsAsync`. Before that, `.audibly` paths are split off and each is passed to the existing `ImportFromJsonFileAsync(await StorageFile.GetFileFromPathAsync(p))` after the audio import. When nothing but `.audibly` was picked, skip the audio part. Empty-result message: `"No supported audio files found."`.
- [ ] **Step 3: `ImportAsync()`** = `ImportDialog.Pick(WindowNative.GetWindowHandle(App.Window))`, return if empty, else `ImportPathsAsync`.
- [ ] **Step 4: Remove** `ImportAudiobookAsync`, `ImportAudiobooksFromDirectoryAsync`, `ImportAudiobookWithMultipleFilesAsync`, `ImportAudiobookWithCustomFileOrderAsync`, `ImportSelectedAudioFilesAsync`, `ImportFromUserSelectedJsonFileAsync` and the text constants for them in `LibraryCardPage.xaml.cs`; delete `AudiobookImportSelection` and its checks. `SelectFilesDialog` and `SelectedFiles` stay (follow-up "change file order after import" will reuse them).
- [ ] **Step 5: XAML** — command bar: the Import `AppBarButton` loses its flyout and calls `ImportAsync` directly. Start panel: the five `CustomHyperlinkButton`s become one (`Icon="&#xE8E5;"`, text constant `ImportText = "Import audiobooks (files or folders)"`). Library root grid: `AllowDrop="True"`, `DragOver` accepts `StandardDataFormats.StorageItems` with `AcceptedOperation = Copy` and caption "Import"; `Drop` collects `IStorageItem.Path` and calls `ViewModel.ImportPathsAsync`.
- [ ] **Step 6: Build and tests** — `dotnet build Audibly.App -c Debug -p:Platform=x64` (no errors), `dotnet test Audibly.Audio.Tests`, `dotnet run --project Audibly.ReadAlong.Tests` (all pass).
- [ ] **Step 7: Manual check in the dev app** (deploy via `redeploy-dev.ps1`):
  - pick one .m4b → 1 book; pick 3 mp3 of one album → 1 book; pick 2 .m4b → 2 books;
  - navigate into a library folder, press "Import this folder" → books as in today's folder import;
  - pick an .audibly backup → restored;
  - drag a folder and a loose .m4b onto the library together → both imported, summary correct;
  - pick an already imported file → "0 imported, 1 already in the library, 0 failed.";
  - cancel the dialog → nothing happens.
- [ ] **Step 8: Commit** (together with Task 2) — `git commit -m "Import: one entry for files and folders, folder button, drag & drop"`

---

### Task 4: Library ordered by last listened

**Files:**
- Modify: `Audibly.Repository/Sql/SqlAudiobookRepository.cs`
- Test: `Audibly.Audio.Tests/AudiobookRepositoryTests.cs`

**Interfaces:**
- Produces: `GetAsync()` returns books in library order (constraint above). Callers unchanged; `LibraryCardPage.OnNavigatedTo` already reloads, so returning to the library re-sorts.

- [ ] **Step 1: Write the failing test**

```csharp
[Fact]
public async Task All_books_come_last_listened_first_then_unplayed_by_title()
{
    // add "Zeta" (DateLastPlayed = 2026-12-01), "Alpha" (2026-12-10), "Beta" (null)
    // next to the fixture's "Book" and "Other" (both null)
    var titles = (await Repository().GetAsync()).Select(b => b.Title);
    Assert.Equal(["Alpha", "Zeta", "Beta", "Book", "Other"], titles);
}
```

- [ ] **Step 2: Run** — `dotnet test Audibly.Audio.Tests --filter "FullyQualifiedName~AudiobookRepositoryTests"`. Expected: FAIL (title order).
- [ ] **Step 3: Order in `GetAsync`**: `OrderBy(b => b.DateLastPlayed == null).ThenByDescending(b => b.DateLastPlayed).ThenBy(b => b.Title)`.
- [ ] **Step 4: Run** the same filter. Expected: all pass, existing `All_books_load_files_and_chapters_without_joining_them` still sees `["Book", "Other"]`.
- [ ] **Step 5: Manual check** in the dev app: play a book that is not first, go back to the library → it is top left.
- [ ] **Step 6: Commit** — `git commit -m "Library: last listened book first"`
