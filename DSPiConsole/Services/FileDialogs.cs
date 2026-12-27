using System.Runtime.InteropServices;

namespace DSPiConsole.Services;

/// <summary>
/// The Windows open and save dialogs, called directly. The Windows.Storage
/// pickers show the same dialogs but run them in another process, which fails
/// with an exception that has no message when this app runs as administrator.
/// These also create no empty file for a new name.
/// </summary>
internal static class FileDialogs
{
    /// <summary>The chosen path, with an extension, or null when cancelled. An
    /// existing file has been confirmed.</summary>
    public static Task<string?> SaveAsync(IntPtr owner, string suggestedName, string typeName, string extension) =>
        ShowAsync(owner, save: true, suggestedName, typeName, extension);

    /// <summary>The chosen file, or null when cancelled. The extensions carry their dot.</summary>
    public static Task<string?> OpenAsync(IntPtr owner, string typeName, params string[] extensions) =>
        ShowAsync(owner, save: false, null, typeName, extensions);

    /// <summary>On a thread of its own: the dialog runs a message loop, which
    /// must not be entered from inside a XAML event.</summary>
    private static Task<string?> ShowAsync(IntPtr owner, bool save, string? suggestedName, string typeName, params string[] extensions)
    {
        var result = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { result.TrySetResult(Show(owner, save, suggestedName, typeName, extensions)); }
            catch (Exception ex) { result.TrySetException(ex); }
        }) { IsBackground = true, Name = "File dialog" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return result.Task;
    }

    private static string? Show(IntPtr owner, bool save, string? suggestedName, string typeName, string[] extensions)
    {
        var dialog = (IFileDialog)Activator.CreateInstance(Type.GetTypeFromCLSID(save ? SaveDialogClass : OpenDialogClass, true)!)!;
        try
        {
            dialog.GetOptions(out uint options);
            dialog.SetOptions(options | ForceFileSystem | NoChangeDir | PathMustExist | (save ? OverwritePrompt : FileMustExist));
            dialog.SetFileTypes(1, [new FilterSpec { Name = typeName, Spec = string.Join(';', extensions.Select(e => "*" + e)) }]);
            dialog.SetDefaultExtension(extensions[0].TrimStart('.'));
            if (suggestedName != null) dialog.SetFileName(suggestedName);
            // Only where the user has not saved or opened such a file before.
            var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            var itemType = typeof(IShellItem).GUID;
            if (documents.Length > 0 && SHCreateItemFromParsingName(documents, IntPtr.Zero, ref itemType, out var folder) == 0)
                dialog.SetDefaultFolder(folder);

            int shown = dialog.Show(owner);
            if (shown == Cancelled) return null;
            Marshal.ThrowExceptionForHR(shown);
            dialog.GetResult(out var item);
            item.GetDisplayName(FileSystemPath, out var path);
            return path;
        }
        finally { Marshal.FinalReleaseComObject(dialog); }
    }

    private static readonly Guid SaveDialogClass = new("C0B4E2F3-BA21-4773-8DBA-335EC946EB8B");
    private static readonly Guid OpenDialogClass = new("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7");
    private const uint OverwritePrompt = 0x2, NoChangeDir = 0x8, ForceFileSystem = 0x40, PathMustExist = 0x800, FileMustExist = 0x1000;
    private const uint FileSystemPath = 0x80058000;
    private const int Cancelled = unchecked((int)0x800704C7);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(string path, IntPtr context, ref Guid type, out IShellItem item);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FilterSpec
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string Name;
        [MarshalAs(UnmanagedType.LPWStr)] public string Spec;
    }

    [ComImport, Guid("42F85136-DB7E-439C-85F1-E4075D135FC8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileDialog
    {
        [PreserveSig] int Show(IntPtr owner);
        void SetFileTypes(uint count, [MarshalAs(UnmanagedType.LPArray)] FilterSpec[] types);
        void SetFileTypeIndex(uint index);
        void GetFileTypeIndex(out uint index);
        void Advise(IntPtr events, out uint cookie);
        void Unadvise(uint cookie);
        void SetOptions(uint options);
        void GetOptions(out uint options);
        void SetDefaultFolder(IShellItem item);
        void SetFolder(IShellItem item);
        void GetFolder(out IShellItem item);
        void GetCurrentSelection(out IShellItem item);
        void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string name);
        void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
        void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string text);
        void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string label);
        void GetResult(out IShellItem item);
        void AddPlace(IShellItem item, int place);
        void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string extension);
    }

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(IntPtr context, ref Guid handler, ref Guid type, out IntPtr result);
        void GetParent(out IShellItem parent);
        void GetDisplayName(uint form, [MarshalAs(UnmanagedType.LPWStr)] out string name);
    }
}
