using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace LiveCaptionsHistory;

/// <summary>Reads the optional ECDICT database installed by CtrlLookup.</summary>
internal sealed class EnglishDictionary(string? path = null)
{
    private readonly string _path = path ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SelectionPreview", "dictionary-v1.sqlite");

    internal static string? NormalizeSelection(string selection)
    {
        const string punctuation = ".,!?;:()[]{}\"'‘’“”，。！？；：";
        var word = selection.Trim().Trim(punctuation.ToCharArray()).Trim();
        if (word.Length is 0 or > 48) return null;

        var previousWasLetter = false;
        foreach (var character in word)
        {
            var isLetter = character is >= 'A' and <= 'Z' or >= 'a' and <= 'z';
            if (!isLetter && (!previousWasLetter || character is not ('\'' or '’' or '-'))) return null;
            previousWasLetter = isLetter;
        }

        return previousWasLetter ? word.Replace('’', '\'').ToLowerInvariant() : null;
    }

    internal string? LookupSelection(string selection)
    {
        var normalized = NormalizeSelection(selection);
        return normalized is null ? null : Lookup(normalized);
    }

    internal string? Lookup(string normalizedWord)
    {
        if (!File.Exists(_path)) return null;
        IntPtr database = IntPtr.Zero;
        IntPtr statement = IntPtr.Zero;
        try
        {
            const int SqliteOpenReadOnly = 0x00000001;
            if (Native.sqlite3_open_v2(_path, out database, SqliteOpenReadOnly, IntPtr.Zero) != 0)
                return null;

            if (Native.sqlite3_prepare_v2(database, "SELECT gloss FROM entry WHERE word = ?1", -1,
                out statement, IntPtr.Zero) != 0)
                return null;

            // SQLITE_TRANSIENT asks SQLite to copy the managed UTF-8 parameter.
            if (Native.sqlite3_bind_text(statement, 1, normalizedWord, -1, new IntPtr(-1)) != 0)
                return null;

            if (Native.sqlite3_step(statement) != 100) return null; // SQLITE_ROW
            var value = Native.sqlite3_column_text(statement, 0);
            var length = Native.sqlite3_column_bytes(statement, 0);
            if (value == IntPtr.Zero || length <= 0) return null;

            var bytes = new byte[length];
            Marshal.Copy(value, bytes, 0, length);
            var gloss = Encoding.UTF8.GetString(bytes).Trim();
            return string.IsNullOrWhiteSpace(gloss) ? null : gloss;
        }
        catch (DllNotFoundException) { return null; }
        catch (EntryPointNotFoundException) { return null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        finally
        {
            if (statement != IntPtr.Zero) Native.sqlite3_finalize(statement);
            if (database != IntPtr.Zero) Native.sqlite3_close_v2(database);
        }
    }

    private static class Native
    {
        private const string Library = "winsqlite3.dll";

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_open_v2(
            [MarshalAs(UnmanagedType.LPUTF8Str)] string filename, out IntPtr database, int flags, IntPtr vfs);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_prepare_v2(
            IntPtr database, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int byteCount,
            out IntPtr statement, IntPtr tail);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_bind_text(
            IntPtr statement, int index, [MarshalAs(UnmanagedType.LPUTF8Str)] string value,
            int byteCount, IntPtr destructor);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_step(IntPtr statement);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern IntPtr sqlite3_column_text(IntPtr statement, int column);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_column_bytes(IntPtr statement, int column);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_finalize(IntPtr statement);

        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int sqlite3_close_v2(IntPtr database);
    }
}
