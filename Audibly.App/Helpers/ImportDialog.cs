using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using static Audibly.App.Helpers.FolderDialog;

namespace Audibly.App.Helpers;

/// <summary>
///     The Windows file dialog for importing: several files can be picked, and an extra button
///     "Import this folder" takes the folder that is open in the dialog instead. Windows has no
///     dialog that picks files and folders at once.
/// </summary>
public static class ImportDialog
{
    private const uint FolderButtonId = 1;

    /// <summary>
    ///     Shows the dialog; the picked file paths, or the open folder's path when the folder button
    ///     was pressed, or an empty list when cancelled.
    /// </summary>
    public static IReadOnlyList<string> Pick(IntPtr owner)
    {
        var dialog = (IFileOpenDialog)new FileOpenDialogCoClass();
        var events = new Events(dialog);
        var eventsPointer = Marshal.GetComInterfaceForObject(events, typeof(IFileDialogEvents));
        uint cookie = 0;
        try
        {
            dialog.GetOptions(out var options);
            dialog.SetOptions(options | FosAllowMultiSelect | FosForceFileSystem);
            dialog.SetTitle("Import audiobooks");
            dialog.SetOkButtonLabel("Import");
            dialog.SetFileTypes(2,
            [
                new FilterSpec("Audiobooks and Audibly backups", "*.m4b;*.mp3;*.m4a;*.audibly"),
                new FilterSpec("All files", "*.*")
            ]);
            ((IFileDialogCustomize)dialog).AddPushButton(FolderButtonId, "Import this folder");
            dialog.Advise(eventsPointer, out cookie);

            var result = dialog.Show(owner);
            if (events.FolderPath != null) return [events.FolderPath];
            if (result == ErrorCancelled) return [];
            Marshal.ThrowExceptionForHR(result);

            dialog.GetResults(out var items);
            return Paths(items);
        }
        finally
        {
            if (cookie != 0) dialog.Unadvise(cookie);
            Marshal.Release(eventsPointer);
            Marshal.ReleaseComObject(dialog);
        }
    }

    /// <summary>Closes the dialog with the open folder when the folder button is pressed.</summary>
    [ComVisible(true)]
    private sealed class Events(IFileOpenDialog dialog) : IFileDialogEvents, IFileDialogControlEvents
    {
        private const int NotImplemented = unchecked((int)0x80004001);

        public string? FolderPath { get; private set; }

        public int OnButtonClicked(IntPtr customize, uint id)
        {
            if (id != FolderButtonId) return 0;
            // a highlighted folder is the one meant; otherwise the folder that is open
            FolderPath = HighlightedFolder() ?? OpenFolder();
            // a virtual folder such as "This PC" has no path: keep the dialog open
            if (FolderPath != null) dialog.Close(0);
            return 0;
        }

        private string? HighlightedFolder()
        {
            try
            {
                dialog.GetCurrentSelection(out var item);
                var path = FileSystemPath(item);
                return Directory.Exists(path) ? path : null;
            }
            catch (Exception)
            {
                // nothing highlighted
                return null;
            }
        }

        private string? OpenFolder()
        {
            try
            {
                dialog.GetFolder(out var folder);
                return FileSystemPath(folder);
            }
            catch (Exception)
            {
                return null;
            }
        }

        public int OnItemSelected(IntPtr customize, uint id, uint item) => NotImplemented;
        public int OnCheckButtonToggled(IntPtr customize, uint id, int isChecked) => NotImplemented;
        public int OnControlActivating(IntPtr customize, uint id) => NotImplemented;

        public int OnFileOk(IntPtr dialog) => 0;
        public int OnFolderChanging(IntPtr dialog, IntPtr folder) => 0;
        public int OnFolderChange(IntPtr dialog) => 0;
        public int OnSelectionChange(IntPtr dialog) => 0;
        public int OnShareViolation(IntPtr dialog, IntPtr item, out int response) { response = 0; return NotImplemented; }
        public int OnTypeChange(IntPtr dialog) => 0;
        public int OnOverwrite(IntPtr dialog, IntPtr item, out int response) { response = 0; return NotImplemented; }
    }

    [ComImport]
    [Guid("e6fdd21a-163f-4975-9c8c-a69f1ba37034")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileDialogCustomize
    {
        // only the start of the interface; later methods are not called
        void EnableOpenDropDown(uint id);
        void AddMenu(uint id, [MarshalAs(UnmanagedType.LPWStr)] string label);
        void AddPushButton(uint id, [MarshalAs(UnmanagedType.LPWStr)] string label);
    }

    [ComImport]
    [Guid("973510db-7d7f-452b-8975-74a85828d354")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileDialogEvents
    {
        [PreserveSig] int OnFileOk(IntPtr dialog);
        [PreserveSig] int OnFolderChanging(IntPtr dialog, IntPtr folder);
        [PreserveSig] int OnFolderChange(IntPtr dialog);
        [PreserveSig] int OnSelectionChange(IntPtr dialog);
        [PreserveSig] int OnShareViolation(IntPtr dialog, IntPtr item, out int response);
        [PreserveSig] int OnTypeChange(IntPtr dialog);
        [PreserveSig] int OnOverwrite(IntPtr dialog, IntPtr item, out int response);
    }

    [ComImport]
    [Guid("36116642-d713-4b97-9b83-7484a9d00433")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileDialogControlEvents
    {
        [PreserveSig] int OnItemSelected(IntPtr customize, uint id, uint item);
        [PreserveSig] int OnButtonClicked(IntPtr customize, uint id);
        [PreserveSig] int OnCheckButtonToggled(IntPtr customize, uint id, int isChecked);
        [PreserveSig] int OnControlActivating(IntPtr customize, uint id);
    }
}
