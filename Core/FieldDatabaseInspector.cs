using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;

namespace ExpertNormCAD.Core;

/// <summary>
/// Read-only reconnaissance of SQLite databases in a user-selected field export.
/// It reads schema metadata only; no project rows or BLOB payloads are loaded.
/// </summary>
public static class FieldDatabaseInspector
{
    private static readonly byte[] SqliteHeader = System.Text.Encoding.ASCII.GetBytes("SQLite format 3\0");
    private const long MaximumEmbeddedDatabaseBytes = 1024L * 1024 * 1024;
    private static readonly HashSet<string> CommonDatabaseExtensions = new(StringComparer.OrdinalIgnoreCase)
    { ".db", ".sqlite", ".sqlite3", ".db3", ".s3db", ".sl3" };

    public static FieldDatabaseInspectionResult InspectFolder(string root, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            throw new DirectoryNotFoundException("Не найдена папка полевой выгрузки.");

        string fullRoot = Path.GetFullPath(root);
        var result = new FieldDatabaseInspectionResult { RootDirectory = fullRoot, StartedUtc = DateTime.UtcNow };
        var pending = new Stack<string>();
        pending.Push(fullRoot);

        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            string current = pending.Pop();
            try
            {
                foreach (string directory in Directory.EnumerateDirectories(current))
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0)
                            pending.Push(directory);
                    }
                    catch (Exception ex)
                    {
                        result.Warnings.Add(Path.GetRelativePath(fullRoot, directory) + " — " + ex.Message);
                    }
                }

                foreach (string file in Directory.EnumerateFiles(current))
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                            continue;
                    }
                    catch (Exception ex)
                    {
                        result.Warnings.Add(Path.GetRelativePath(fullRoot, file) + " — " + ex.Message);
                        continue;
                    }
                    string extension = Path.GetExtension(file);
                    if (extension.Equals(".zip", StringComparison.OrdinalIgnoreCase))
                    {
                        InspectZipArchive(file, Path.GetRelativePath(fullRoot, file), result, token);
                        continue;
                    }
                    bool extensionSuggestsDatabase = CommonDatabaseExtensions.Contains(extension);
                    bool hasHeader;
                    try { hasHeader = HasSqliteHeader(file); }
                    catch (Exception ex)
                    {
                        if (extensionSuggestsDatabase)
                            result.Files.Add(new FieldDatabaseFileInspection
                            {
                                RelativePath = Path.GetRelativePath(fullRoot, file),
                                LooksLikeDatabase = true,
                                Error = "Не удалось прочитать заголовок: " + ex.Message
                            });
                        continue;
                    }

                    if (!hasHeader && !extensionSuggestsDatabase)
                        continue;

                    var entry = new FieldDatabaseFileInspection
                    {
                        RelativePath = Path.GetRelativePath(fullRoot, file),
                        LooksLikeDatabase = hasHeader,
                        FileSizeBytes = SafeFileLength(file)
                    };
                    if (!hasHeader)
                    {
                        entry.Error = "Расширение похоже на базу данных, но сигнатура SQLite не обнаружена. Возможны другой формат или шифрование.";
                        result.Files.Add(entry);
                        continue;
                    }

                    try
                    {
                        InspectSqlite(file, entry, token);
                        result.OpenedDatabases++;
                        result.TotalTables += entry.Tables.Count(t => t.ObjectType == "table");
                        result.TotalViews += entry.Tables.Count(t => t.ObjectType == "view");
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        entry.Error = ex.GetType().Name + ": " + ex.Message;
                    }
                    result.Files.Add(entry);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                result.Warnings.Add(Path.GetRelativePath(fullRoot, current) + " — " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        result.CompletedUtc = DateTime.UtcNow;
        return result;
    }

    private static void InspectZipArchive(string archivePath, string relativeArchivePath,
        FieldDatabaseInspectionResult result, CancellationToken token)
    {
        try
        {
            using var archive = ZipFile.OpenRead(archivePath);
            foreach (var zipEntry in archive.Entries)
            {
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrEmpty(zipEntry.Name) || zipEntry.Length < SqliteHeader.Length)
                    continue;

                string entryExtension = Path.GetExtension(zipEntry.FullName);
                bool extensionSuggestsDatabase = CommonDatabaseExtensions.Contains(entryExtension);
                bool hasHeader = false;
                try
                {
                    using var entryStream = zipEntry.Open();
                    Span<byte> header = stackalloc byte[16];
                    entryStream.ReadExactly(header);
                    hasHeader = header.SequenceEqual(SqliteHeader);
                }
                catch (Exception ex)
                {
                    if (extensionSuggestsDatabase)
                    {
                        result.Files.Add(new FieldDatabaseFileInspection
                        {
                            RelativePath = relativeArchivePath + "!/" + zipEntry.FullName,
                            LooksLikeDatabase = true,
                            FileSizeBytes = zipEntry.Length,
                            Error = "Не удалось прочитать заголовок записи ZIP: " + ex.Message
                        });
                    }
                    continue;
                }

                if (!hasHeader && !extensionSuggestsDatabase)
                    continue;

                var entryInspection = new FieldDatabaseFileInspection
                {
                    RelativePath = relativeArchivePath + "!/" + zipEntry.FullName,
                    LooksLikeDatabase = hasHeader,
                    FileSizeBytes = zipEntry.Length
                };
                if (!hasHeader)
                {
                    entryInspection.Error = "Расширение записи похоже на БД, но сигнатура SQLite не обнаружена; возможен другой формат или шифрование.";
                    result.Files.Add(entryInspection);
                    continue;
                }
                if (zipEntry.Length > MaximumEmbeddedDatabaseBytes)
                {
                    entryInspection.Error = $"SQLite-файл внутри ZIP превышает защитный предел {MaximumEmbeddedDatabaseBytes:N0} байт; автоматическое извлечение пропущено.";
                    result.Files.Add(entryInspection);
                    continue;
                }

                string tempPath = Path.Combine(Path.GetTempPath(),
                    "ExpertNormCAD_LandStarDbProbe_" + Guid.NewGuid().ToString("N") + ".sqlite");
                try
                {
                    using (var input = zipEntry.Open())
                    using (var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                        1024 * 1024, FileOptions.SequentialScan))
                    {
                        byte[] buffer = new byte[1024 * 1024];
                        long written = 0;
                        while (true)
                        {
                            token.ThrowIfCancellationRequested();
                            int read = input.Read(buffer, 0, buffer.Length);
                            if (read == 0) break;
                            output.Write(buffer, 0, read);
                            written += read;
                        }
                        output.Flush(true);
                        if (written != zipEntry.Length)
                            throw new IOException($"Размер извлечённой записи ({written:N0}) не совпал с ZIP-метаданными ({zipEntry.Length:N0}).");
                    }

                    InspectSqlite(tempPath, entryInspection, token);
                    result.OpenedDatabases++;
                    result.TotalTables += entryInspection.Tables.Count(t => t.ObjectType == "table");
                    result.TotalViews += entryInspection.Tables.Count(t => t.ObjectType == "view");
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    entryInspection.Error = ex.GetType().Name + ": " + ex.Message;
                }
                finally
                {
                    try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                }
                result.Files.Add(entryInspection);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            result.Warnings.Add(relativeArchivePath + " — ZIP не удалось прочитать: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static bool HasSqliteHeader(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);
        if (stream.Length < SqliteHeader.Length)
            return false;
        Span<byte> header = stackalloc byte[16];
        stream.ReadExactly(header);
        return header.SequenceEqual(SqliteHeader);
    }

    private static long SafeFileLength(string path)
    {
        try { return new FileInfo(path).Length; }
        catch { return 0; }
    }

    private static void InspectSqlite(string path, FieldDatabaseFileInspection entry, CancellationToken token)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private,
            Pooling = false
        }.ToString();

        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        using (var queryOnly = connection.CreateCommand())
        {
            queryOnly.CommandText = "PRAGMA query_only=ON;";
            queryOnly.ExecuteNonQuery();
        }

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT type, name, tbl_name, sql FROM sqlite_master " +
                              "WHERE type IN ('table','view') ORDER BY type, name;";
        var objects = new List<FieldDatabaseObjectInspection>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                string objectType = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
                string name = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
                string tableName = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
                string sql = reader.IsDBNull(3) ? string.Empty : reader.GetString(3);
                objects.Add(new FieldDatabaseObjectInspection
                {
                    ObjectType = objectType,
                    Name = name,
                    TableName = tableName,
                    CreateSql = sql.Length > 8000 ? sql[..8000] : sql
                });
            }
        }

        foreach (var item in objects)
        {
            token.ThrowIfCancellationRequested();
            if (item.ObjectType == "table")
                ReadColumns(connection, item.Name, item, token);
            entry.Tables.Add(item);
        }
    }

    private static void ReadColumns(SqliteConnection connection, string tableName,
        FieldDatabaseObjectInspection item, CancellationToken token)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA table_info(" + QuoteIdentifier(tableName) + ");";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            token.ThrowIfCancellationRequested();
            item.Columns.Add(new FieldDatabaseColumnInspection
            {
                Name = reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
                DeclaredType = reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
                NotNull = !reader.IsDBNull(3) && reader.GetInt32(3) != 0,
                DefaultValue = reader.IsDBNull(4) ? null : Convert.ToString(reader.GetValue(4)),
                PrimaryKeyOrder = reader.IsDBNull(5) ? 0 : reader.GetInt32(5)
            });
        }
    }

    private static string QuoteIdentifier(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";
}

public sealed class FieldDatabaseInspectionResult
{
    public string RootDirectory { get; set; } = string.Empty;
    public DateTime StartedUtc { get; set; }
    public DateTime? CompletedUtc { get; set; }
    public int OpenedDatabases { get; set; }
    public int TotalTables { get; set; }
    public int TotalViews { get; set; }
    public List<FieldDatabaseFileInspection> Files { get; } = new();
    public List<string> Warnings { get; } = new();
}

public sealed class FieldDatabaseFileInspection
{
    public string RelativePath { get; set; } = string.Empty;
    public bool LooksLikeDatabase { get; set; }
    public long FileSizeBytes { get; set; }
    public string? Error { get; set; }
    public List<FieldDatabaseObjectInspection> Tables { get; } = new();
}

public sealed class FieldDatabaseObjectInspection
{
    public string ObjectType { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string TableName { get; set; } = string.Empty;
    public string CreateSql { get; set; } = string.Empty;
    public List<FieldDatabaseColumnInspection> Columns { get; } = new();
}

public sealed class FieldDatabaseColumnInspection
{
    public string Name { get; set; } = string.Empty;
    public string DeclaredType { get; set; } = string.Empty;
    public bool NotNull { get; set; }
    public string? DefaultValue { get; set; }
    public int PrimaryKeyOrder { get; set; }
}
