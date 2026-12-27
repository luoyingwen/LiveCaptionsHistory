using System.Runtime.InteropServices;
using LiveCaptionsHistory;

internal static class EnglishDictionaryTests
{
    public static void Run()
    {
        Check("normalizes case and surrounding punctuation", EnglishDictionary.NormalizeSelection(" ‘WEEK.’ "), "week");
        Check("normalizes curly apostrophes", EnglishDictionary.NormalizeSelection("Don’t"), "don't");
        Check("supports hyphenated words", EnglishDictionary.NormalizeSelection("Well-Known"), "well-known");
        Check("rejects multiple words", EnglishDictionary.NormalizeSelection("hello world"), null);
        Check("rejects non-English text", EnglishDictionary.NormalizeSelection("星期"), null);
        Check("rejects SQL injection as selection", EnglishDictionary.NormalizeSelection("' OR 1=1 --"), null);
        Check("rejects overlong selections", EnglishDictionary.NormalizeSelection(new string('a', 49)), null);
        Check("rejects trailing hyphens", EnglishDictionary.NormalizeSelection("word-"), null);

        if (!OperatingSystem.IsWindows())
        {
            Console.WriteLine("SKIP SQLite compatibility tests: Windows system SQLite is required.");
            return;
        }

        var directory = Path.Combine(Path.GetTempPath(), "caption-dictionary-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "词典.sqlite");
        try
        {
            CreateDictionary(path);
            var dictionary = new EnglishDictionary(path);
            Check("reads CtrlLookup SQLite schema and UTF-8 gloss", dictionary.LookupSelection("WEEK."), "n. 星期, 周\n一周");
            Check("finds apostrophe entry", dictionary.LookupSelection("Don’t"), "不要");
            Check("unknown word does not match", dictionary.LookupSelection("missing"), null);
            Check("invalid selection never reaches SQL", dictionary.LookupSelection("' OR 1=1 --"), null);
            Check("missing database returns no result", new EnglishDictionary(Path.Combine(directory, "missing.sqlite")).Lookup("week"), null);

            var corrupt = Path.Combine(directory, "corrupt.sqlite");
            File.WriteAllText(corrupt, "not a database");
            Check("corrupt database returns no result", new EnglishDictionary(corrupt).Lookup("week"), null);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
        Console.WriteLine("English dictionary tests passed.");
    }

    private static void Check(string name, string? actual, string? expected)
    {
        if (actual != expected) throw new Exception($"{name}: expected [{expected}], got [{actual}]");
        Console.WriteLine("PASS " + name);
    }

    private static void CreateDictionary(string path)
    {
        // Exercise the same Windows SQLite library that the app uses.
        if (sqlite3_open_v2(path, out var db, 0x2 | 0x4, IntPtr.Zero) != 0)
            throw new InvalidOperationException("Cannot create SQLite test database");
        try
        {
            const string sql = "CREATE TABLE entry (word TEXT PRIMARY KEY, gloss TEXT NOT NULL) WITHOUT ROWID;" +
                "INSERT INTO entry VALUES ('week', 'n. 星期, 周\n一周');" +
                "INSERT INTO entry VALUES ('don''t', '不要');";
            if (sqlite3_exec(db, sql, IntPtr.Zero, IntPtr.Zero, out var error) != 0)
            {
                var detail = Marshal.PtrToStringUTF8(error);
                if (error != IntPtr.Zero) sqlite3_free(error);
                throw new InvalidOperationException("Cannot create test entries: " + detail);
            }
        }
        finally { sqlite3_close_v2(db); }
    }

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string filename,
        out IntPtr database, int flags, IntPtr vfs);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_exec(IntPtr database, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql,
        IntPtr callback, IntPtr argument, out IntPtr error);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void sqlite3_free(IntPtr value);
    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_close_v2(IntPtr database);
}
