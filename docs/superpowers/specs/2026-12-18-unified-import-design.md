# One import + library ordered by last listened (Windows)

## Intent
Importing should be one action: whatever the user picks (one file, several files, folders,
or a mix), the app decides which books that is. Separately, the library's default view shows
the most recently listened book top left, then the rest by when they were last listened to.

## Goals
- One "Import" entry replaces the five current menu entries (single file, folders, several
  files as one book, custom file order, .audibly restore).
- Picking: the Windows file dialog with an extra button "Import this folder"
  (IFileDialogCustomize on the COM dialog, as in `FolderDialog`). Multi-select of files stays.
- Drag & drop of files and folders onto the library runs through the same path.
- Automatic grouping:
  - folders: existing rules (`AudiobookImporter.ScanDirectories`)
  - every .m4b is a book of its own
  - several mp3/m4a in one folder with the same album tag: one book, natural file name order
  - different albums or folders: separate books
  - .audibly file: restored as a backup (existing JSON import)
- One summary at the end: "x imported, y already in the library, z failed".
- Library order: books with `DateLastPlayed`, newest first; never played books after them by
  title. Re-sorted when the list is reloaded (e.g. returning to the library).

## Non-goals
- EPUB in the import. It is attached later in the Read Along panel (already exists).
- Custom file order before import. Editing the order afterwards is a separate later item.
- Android. Comes later.
- A sort selector in the UI.

## Anti-goals
- Asking the user "files or folder?" or any extra step before the dialog.
- Splitting one book into several, or merging two books, where today's folder import gets it right.

## Constraints
- The Windows dialog cannot pick files and folders at once; hence the extra button.
- Existing duplicate detection (by file path, then title/author/composer) stays.

## Approaches
- **A: file dialog with "Import this folder" button (picked).** One action, covers everything;
  costs some COM work, which `FolderDialog` already shows how to do.
- B: file dialog only, folders via drag & drop. Simple, but folders not reachable by the button.
- C: one button, then a question "files or folders?". Extra click, against the goal.

## Left to the builder
- How the grouping is split into testable pure functions (Audibly.Core) vs. app glue.
- Where the sort lives (repository query or view model).
- Exact text of the dialog button and the summary.
