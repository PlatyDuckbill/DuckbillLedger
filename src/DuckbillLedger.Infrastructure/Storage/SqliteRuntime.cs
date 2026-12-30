using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace DuckbillLedger.Infrastructure.Storage;

public static class SqliteRuntime
{
    private static readonly object NativeGate = new();
    private static readonly Lazy<string> Runtime = new(Initialize);
    private static string? nativeDirectory;
    private static bool initializationStarted;
    public static string Version => Runtime.Value;
    public static string NativePath { get; private set; } = "";
    internal static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    /// <summary>The host must supply its registered plugin directory when assemblies are loaded
    /// from bytes/streams and Assembly.Location is empty. No library or database is opened here.</summary>
    public static void ConfigureNativeDirectory(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (!Path.IsPathFullyQualified(directory)) throw new ArgumentException("An absolute plugin directory is required.", nameof(directory));
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        lock (NativeGate)
        {
            if (initializationStarted && !string.Equals(nativeDirectory, fullPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("SQLite was already initialized with a different native directory.");
            nativeDirectory = fullPath;
        }
    }

    private static string Initialize()
    {
        // Resolve the packaged Windows library by absolute, product-specific filename. Do not
        // resolve a game/other plugin's e_sqlite3.dll through the process search path.
        if (OperatingSystem.IsWindows())
        {
            string root;
            lock (NativeGate)
            {
                var location = typeof(SqliteRuntime).Assembly.Location;
                var candidate = nativeDirectory ?? (string.IsNullOrEmpty(location) ? null : Path.GetDirectoryName(location));
                if (string.IsNullOrWhiteSpace(candidate))
                    throw new InvalidOperationException("The host must configure the plugin's native directory before opening storage for a memory-loaded assembly.");
                root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
                nativeDirectory = root;
                initializationStarted = true;
            }
            NativePath = Path.Combine(root, "DuckbillLedger.sqlite3.dll");
            if (!File.Exists(NativePath)) throw new FileNotFoundException("Packaged ledger SQLite library is missing.", NativePath);
            var handle = NativeLibrary.Load(NativePath);
            NativeLibrary.SetDllImportResolver(typeof(SQLitePCL.SQLite3Provider_e_sqlite3).Assembly,
                (name, _, _) => name == "e_sqlite3" ? handle : IntPtr.Zero);
        }
        SQLitePCL.Batteries_V2.Init();
        var version = SQLitePCL.raw.sqlite3_libversion().utf8_to_string();
        if (System.Version.Parse(version) < new Version(3, 51, 3))
            throw new NotSupportedException("SQLite 3.51.3 or newer is required for the WAL-reset fix.");
        return version;
    }

    internal static SqliteConnection Open(string path, bool readOnly, bool create = true, bool uri = false)
    {
        _ = Version;
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = uri ? new Uri(Path.GetFullPath(path)).AbsoluteUri : Path.GetFullPath(path),
            Mode = readOnly ? SqliteOpenMode.ReadOnly : create ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite,
            Pooling = false, Cache = SqliteCacheMode.Private, DefaultTimeout = 1,
        }.ToString());
        try
        {
            connection.Open();
            Execute(connection, "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=250; PRAGMA cache_size=-4096;");
            if (readOnly) Execute(connection, "PRAGMA query_only=ON;");
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    internal static CancellationTokenRegistration ObserveCancellation(SqliteConnection connection, CancellationToken token)
    {
        SQLitePCL.raw.sqlite3_progress_handler(connection.Handle, 1000, _ => token.IsCancellationRequested ? 1 : 0, null);
        return token.Register(() => SQLitePCL.raw.sqlite3_interrupt(connection.Handle));
    }

    internal static SqliteCommand Command(SqliteConnection connection, string sql, params (string, object?)[] values)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    internal static void Execute(SqliteConnection connection, string sql, params (string, object?)[] values)
    {
        using var command = Command(connection, sql, values);
        command.ExecuteNonQuery();
    }

    internal static long Long(SqliteConnection connection, string sql, params (string, object?)[] values)
    {
        using var command = Command(connection, sql, values);
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    internal static string String(SqliteConnection connection, string sql, params (string, object?)[] values)
    {
        using var command = Command(connection, sql, values);
        return (string)command.ExecuteScalar()!;
    }
}

internal sealed class SqliteUnitOfWork : IDisposable
{
    private readonly SqliteConnection connection;
    private bool committed;
    public SqliteUnitOfWork(SqliteConnection connection, bool readOnly = false)
    {
        this.connection = connection;
        SqliteRuntime.Execute(connection, readOnly ? "BEGIN" : "BEGIN IMMEDIATE");
    }
    public void Commit() { SqliteRuntime.Execute(connection, "COMMIT"); committed = true; }
    public void Dispose() { if (!committed) SqliteRuntime.Execute(connection, "ROLLBACK"); }
}
