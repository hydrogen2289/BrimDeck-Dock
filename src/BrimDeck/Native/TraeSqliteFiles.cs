using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using BrimDeck.Core;

namespace BrimDeck.Native;

// A read-only SQLite file system (VFS) whose files are open Trae databases (TraeUsage.Database). SQLite asks it for the bytes
// it needs and gets them decrypted a page at a time, so a query reads the database without a decrypted copy of the whole of it,
// and without writing any plaintext to disk.
internal static unsafe class TraeSqliteFiles
{
    private const string VfsName = "brimdeck-trae";
    private const int SqliteOk = 0, SqliteReadOnly = 8, SqliteIoErr = 10, SqliteNotFound = 12, SqliteCantOpen = 14;
    private const int SqliteIoErrRead = SqliteIoErr | (1 << 8), SqliteIoErrShortRead = SqliteIoErr | (2 << 8);
    private const int OpenReadOnly = 0x1, OpenUri = 0x40, OpenMainDb = 0x100;
    private const int IoCapImmutable = 0x2000;

    private static readonly ConcurrentDictionary<long, TraeUsage.Database> Files = new();
    private static long _next;
    private static readonly Lazy<bool> Registered = new(Register);

    [StructLayout(LayoutKind.Sequential)]
    private struct SqliteFile
    {
        public IoMethods* Methods;
        public long Id;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoMethods
    {
        public int Version;
        public delegate* unmanaged[Cdecl]<SqliteFile*, int> Close;
        public delegate* unmanaged[Cdecl]<SqliteFile*, byte*, int, long, int> Read;
        public delegate* unmanaged[Cdecl]<SqliteFile*, byte*, int, long, int> Write;
        public delegate* unmanaged[Cdecl]<SqliteFile*, long, int> Truncate;
        public delegate* unmanaged[Cdecl]<SqliteFile*, int, int> Sync;
        public delegate* unmanaged[Cdecl]<SqliteFile*, long*, int> FileSize;
        public delegate* unmanaged[Cdecl]<SqliteFile*, int, int> Lock;
        public delegate* unmanaged[Cdecl]<SqliteFile*, int, int> Unlock;
        public delegate* unmanaged[Cdecl]<SqliteFile*, int*, int> CheckReservedLock;
        public delegate* unmanaged[Cdecl]<SqliteFile*, int, void*, int> FileControl;
        public delegate* unmanaged[Cdecl]<SqliteFile*, int> SectorSize;
        public delegate* unmanaged[Cdecl]<SqliteFile*, int> DeviceCharacteristics;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Vfs
    {
        public int Version, FileSize, MaxPathname;
        public IntPtr Next, Name, AppData;
        public delegate* unmanaged[Cdecl]<Vfs*, byte*, SqliteFile*, int, int*, int> Open;
        public delegate* unmanaged[Cdecl]<Vfs*, byte*, int, int> Delete;
        public delegate* unmanaged[Cdecl]<Vfs*, byte*, int, int*, int> Access;
        public delegate* unmanaged[Cdecl]<Vfs*, byte*, int, byte*, int> FullPathname;
        public IntPtr DlOpen, DlError, DlSym, DlClose;
        public delegate* unmanaged[Cdecl]<Vfs*, int, byte*, int> Randomness;
        public delegate* unmanaged[Cdecl]<Vfs*, int, int> Sleep;
        public delegate* unmanaged[Cdecl]<Vfs*, double*, int> CurrentTime;
        public delegate* unmanaged[Cdecl]<Vfs*, int, byte*, int> GetLastError;
    }

    private static IoMethods* _methods;

    // Runs sql read-only against database; null when it cannot be opened or queried.
    public static List<string?[]>? Query(TraeUsage.Database database, string sql, Func<IntPtr, string, List<string?[]>?> execute)
    {
        if (!Registered.Value) return null;
        long id = Interlocked.Increment(ref _next);
        Files[id] = database;
        IntPtr db = IntPtr.Zero;
        try
        {
            // immutable=1: SQLite takes no locks and looks for no journal, since nothing can write to these files.
            if (sqlite3_open_v2($"file:trae-{id}?immutable=1", out db, OpenReadOnly | OpenUri, VfsName) != SqliteOk) return null;
            return execute(db, sql);
        }
        finally
        {
            if (db != IntPtr.Zero) sqlite3_close(db);
            Files.TryRemove(id, out _);
        }
    }

    // The structures live for as long as BrimDeck runs: SQLite keeps pointers to them once the VFS is registered.
    private static bool Register()
    {
        _methods = (IoMethods*)NativeMemory.AllocZeroed((nuint)sizeof(IoMethods));
        *_methods = new IoMethods
        {
            Version = 1,
            Close = &Close,
            Read = &Read,
            Write = &Write,
            Truncate = &Truncate,
            Sync = &Sync,
            FileSize = &FileSize,
            Lock = &Lock,
            Unlock = &Lock,
            CheckReservedLock = &CheckReservedLock,
            FileControl = &FileControl,
            SectorSize = &SectorSize,
            DeviceCharacteristics = &DeviceCharacteristics,
        };
        var vfs = (Vfs*)NativeMemory.AllocZeroed((nuint)sizeof(Vfs));
        *vfs = new Vfs
        {
            Version = 1,
            FileSize = sizeof(SqliteFile),
            MaxPathname = 260,
            Name = Marshal.StringToCoTaskMemUTF8(VfsName),
            Open = &Open,
            Delete = &Delete,
            Access = &Access,
            FullPathname = &FullPathname,
            Randomness = &Randomness,
            Sleep = &Sleep,
            CurrentTime = &CurrentTime,
            GetLastError = &GetLastError,
        };
        return sqlite3_vfs_register(vfs, 0) == SqliteOk;
    }

    // Only the main database of a connection opened by Query is served: its name is "trae-<id>".
    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int Open(Vfs* vfs, byte* name, SqliteFile* file, int flags, int* outFlags)
    {
        file->Methods = null;
        if (name == null || (flags & OpenMainDb) == 0) return SqliteCantOpen;
        var text = Marshal.PtrToStringUTF8((IntPtr)name);
        if (text is null || !text.StartsWith("trae-", StringComparison.Ordinal) || !long.TryParse(text.AsSpan(5), out var id) || !Files.ContainsKey(id))
            return SqliteCantOpen;
        file->Id = id;
        file->Methods = _methods;
        if (outFlags != null) *outFlags = OpenReadOnly;
        return SqliteOk;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int Read(SqliteFile* file, byte* buffer, int amount, long offset)
    {
        try
        {
            if (!Files.TryGetValue(file->Id, out var database)) return SqliteIoErrRead;
            if (!database.Read(new Span<byte>(buffer, amount), offset)) return SqliteIoErrRead;
            return offset + amount > database.Length ? SqliteIoErrShortRead : SqliteOk;
        }
        // No exception may leave a function SQLite calls.
        catch (Exception) { return SqliteIoErrRead; }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int FileSize(SqliteFile* file, long* size)
    {
        if (!Files.TryGetValue(file->Id, out var database)) return SqliteIoErr;
        *size = database.Length;
        return SqliteOk;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int Close(SqliteFile* file) { file->Methods = null; return SqliteOk; }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int Write(SqliteFile* file, byte* buffer, int amount, long offset) => SqliteReadOnly;

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int Truncate(SqliteFile* file, long size) => SqliteReadOnly;

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int Sync(SqliteFile* file, int flags) => SqliteOk;

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int Lock(SqliteFile* file, int level) => SqliteOk;

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int CheckReservedLock(SqliteFile* file, int* result) { *result = 0; return SqliteOk; }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int FileControl(SqliteFile* file, int op, void* argument) => SqliteNotFound;

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int SectorSize(SqliteFile* file) => 4096;

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int DeviceCharacteristics(SqliteFile* file) => IoCapImmutable;

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int Delete(Vfs* vfs, byte* name, int syncDirectory) => SqliteReadOnly;

    // No journal or other file next to a database exists here.
    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int Access(Vfs* vfs, byte* name, int flags, int* result) { *result = 0; return SqliteOk; }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int FullPathname(Vfs* vfs, byte* name, int size, byte* output)
    {
        var length = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(name).Length;
        if (length + 1 > size) return SqliteCantOpen;
        new ReadOnlySpan<byte>(name, length + 1).CopyTo(new Span<byte>(output, size));
        return SqliteOk;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int Randomness(Vfs* vfs, int count, byte* output)
    {
        RandomNumberGenerator.Fill(new Span<byte>(output, count));
        return count;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int Sleep(Vfs* vfs, int microseconds)
    {
        Thread.Sleep(microseconds / 1000);
        return microseconds;
    }

    // As a Julian day number, which SQLite's date functions use.
    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int CurrentTime(Vfs* vfs, double* now)
    {
        *now = 2440587.5 + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 86400000.0;
        return SqliteOk;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvCdecl)])]
    private static int GetLastError(Vfs* vfs, int size, byte* output) => 0;

    [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_vfs_register(Vfs* vfs, int makeDefault);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_open_v2([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out IntPtr db, int flags, [MarshalAs(UnmanagedType.LPUTF8Str)] string vfs);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_close(IntPtr db);
}
