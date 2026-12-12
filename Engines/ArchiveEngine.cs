using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Readers;

namespace ExpertNormCAD.Engines
{
    /// <summary>Элемент архива: имя, размер, признак папки.</summary>
    public sealed class ArchiveEntryInfo
    {
        public string Key { get; set; } = string.Empty;
        public long Size { get; set; }
        public bool IsDirectory { get; set; }
    }

    /// <summary>
    /// Работа с архивами: zip, rar, 7z, tar, gzip, bzip2. Программа читает архив как папку —
    /// показывает содержимое и распаковывает во временную папку, чтобы импортировать файлы.
    /// </summary>
    public static class ArchiveEngine
    {
        public static readonly string[] SupportedExtensions =
        {
            ".zip", ".rar", ".7z", ".tar", ".gz", ".tgz", ".bz2", ".xz", ".cab"
        };

        public static bool IsArchive(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (SupportedExtensions.Contains(ext)) return true;

            // Проверка по сигнатуре: файл могли назвать без расширения
            try
            {
                using var fs = File.OpenRead(path);
                var head = new byte[8];
                int read = fs.Read(head, 0, 8);
                if (read < 2) return false;

                if (head[0] == 0x50 && head[1] == 0x4B) return true;             // PK — zip
                if (head[0] == 0x52 && head[1] == 0x61 && head[2] == 0x72) return true; // Rar!
                if (head[0] == 0x37 && head[1] == 0x7A) return true;             // 7z
                if (head[0] == 0x1F && head[1] == 0x8B) return true;             // gzip
                if (head[0] == 0x42 && head[1] == 0x5A) return true;             // bzip2
                if (head[0] == 0xFD && head[1] == 0x37) return true;             // xz
                if (read >= 8 && head[0] == 0x75 && head[1] == 0x73 && head[2] == 0x74 && head[3] == 0x61) return true; // tar (ustar)
            }
            catch
            {
                // не читается — не архив
            }
            return false;
        }

        /// <summary>Список содержимого архива без распаковки.</summary>
        public static (bool Ok, string Message, List<ArchiveEntryInfo> Entries) List(string archivePath)
        {
            var list = new List<ArchiveEntryInfo>();
            try
            {
                using var archive = ArchiveFactory.OpenArchive(archivePath, new ReaderOptions());
                foreach (var entry in archive.Entries)
                {
                    list.Add(new ArchiveEntryInfo
                    {
                        Key = entry.Key ?? string.Empty,
                        Size = entry.Size,
                        IsDirectory = entry.IsDirectory
                    });
                }
                long totalMb = list.Where(e => !e.IsDirectory).Sum(e => e.Size) / (1024 * 1024);
                return (true, $"Файлов: {list.Count(e => !e.IsDirectory)}, объём {totalMb} МБ", list);
            }
            catch (Exception ex)
            {
                return (false, "Не удалось прочитать архив: " + ex.Message, list);
            }
        }

        /// <summary>
        /// Распаковка архива в указанную папку с проверкой путей: запись за пределы папки
        /// назначения блокируется (защита от zip-slip, CVE-2026-44788).
        /// </summary>
        public static (bool Ok, string Message, int Files) ExtractTo(string archivePath, string destination)
        {
            try
            {
                Directory.CreateDirectory(destination);
                string root = Path.GetFullPath(destination);
                if (!root.EndsWith(Path.DirectorySeparatorChar)) root += Path.DirectorySeparatorChar;

                int count = 0;
                int blocked = 0;

                using var archive = ArchiveFactory.OpenArchive(archivePath, new ReaderOptions());
                foreach (var entry in archive.Entries)
                {
                    if (entry.Key == null) continue;

                    // Нормализуем путь и убеждаемся, что он остаётся внутри папки распаковки
                    string relative = entry.Key.Replace('\\', '/').TrimStart('/');
                    string targetPath;
                    try
                    {
                        targetPath = Path.GetFullPath(Path.Combine(root, relative));
                    }
                    catch
                    {
                        blocked++;
                        continue;
                    }

                    if (!targetPath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    {
                        blocked++;
                        continue;
                    }

                    if (entry.IsDirectory)
                    {
                        Directory.CreateDirectory(targetPath);
                        continue;
                    }

                    string? dir = Path.GetDirectoryName(targetPath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                    using var input = entry.OpenEntryStream();
                    using var output = File.Create(targetPath);
                    input.CopyTo(output);
                    count++;
                }

                string note = blocked > 0 ? $" (заблокировано опасных путей: {blocked})" : string.Empty;
                return (true, $"Распаковано файлов: {count}{note}", count);
            }
            catch (Exception ex)
            {
                return (false, "Ошибка распаковки: " + ex.Message, 0);
            }
        }

        /// <summary>Распаковать во временную папку и вернуть её путь — для быстрого импорта.</summary>
        public static (bool Ok, string Message, string Folder) ExtractToTemp(string archivePath)
        {
            string folder = Path.Combine(Path.GetTempPath(), "ExpertNormCAD_Archives",
                Path.GetFileNameWithoutExtension(archivePath) + "_" + DateTime.Now.ToString("HHmmss"));
            var res = ExtractTo(archivePath, folder);
            return (res.Ok, res.Message, folder);
        }

        /// <summary>Найти все архивы в папке (для пакетной обработки).</summary>
        public static List<string> FindArchives(string folder, bool recursive = true)
        {
            if (!Directory.Exists(folder)) return new List<string>();
            return Directory.EnumerateFiles(folder, "*.*",
                    recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly)
                .Where(IsArchive)
                .ToList();
        }
    }
}
