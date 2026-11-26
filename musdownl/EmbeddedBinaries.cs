using System;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace musdownl
{
    /// <summary>
    /// Достаёт yt-dlp и ffmpeg из встроенного ресурса при первом запуске.
    /// Ресурс — zip-архив <c>musdownl.Resources.Binaries.zip</c> внутри exe,
    /// поэтому рядом с программой ничего устанавливать не нужно.
    /// </summary>
    internal static class EmbeddedBinaries
    {
        private const string ResourceName = "musdownl.Resources.Binaries.zip";

        /// <summary>Имя файла-маркера: хранит хеш архива, для которого уже распакованы бинарники.</summary>
        private const string StampFileName = ".binaries.stamp";

        /// <summary>
        /// Гарантирует, что бинарники лежат в <paramref name="targetDir"/>.
        /// Возвращает true, если файлы на месте (распакованы сейчас или были раньше).
        /// </summary>
        /// <param name="targetDir">Куда распаковывать (обычно папка bin рядом с exe).</param>
        /// <param name="log">Необязательный лог для сообщений о прогрессе.</param>
        public static bool Ensure(string targetDir, Action<string> log = null)
        {
            if (string.IsNullOrWhiteSpace(targetDir))
                throw new ArgumentException("Не указана папка для распаковки.", nameof(targetDir));

            try
            {
                Assembly assembly = Assembly.GetExecutingAssembly();
                using (Stream resource = assembly.GetManifestResourceStream(ResourceName))
                {
                    if (resource == null)
                    {
                        if (log != null)
                            log("Встроенный архив с yt-dlp/ffmpeg не найден в сборке.");
                        return false;
                    }

                    Directory.CreateDirectory(targetDir);

                    string stampPath = Path.Combine(targetDir, StampFileName);
                    string currentHash = ComputeStreamHash(resource);

                    // Уже распаковано именно из этого архива и файлы целы — ничего не делаем.
                    if (IsUpToDate(stampPath, currentHash, targetDir))
                    {
                        if (log != null)
                            log("yt-dlp и ffmpeg уже распакованы.");
                        return true;
                    }

                    if (log != null)
                        log("Распаковка yt-dlp и ffmpeg (один раз, " +
                            FormatSize(resource.Length) + ")...");

                    resource.Position = 0;
                    ExtractArchive(resource, targetDir);

                    try
                    {
                        File.WriteAllText(stampPath, currentHash);
                    }
                    catch
                    {
                        // Маркер не критичен: при следующем запуске просто распакуем заново.
                    }

                    if (log != null)
                        log("yt-dlp и ffmpeg готовы.");

                    return true;
                }
            }
            catch (Exception ex)
            {
                if (log != null)
                    log("Не удалось распаковать yt-dlp/ffmpeg: " + ex.Message);
                return false;
            }
        }

        /// <summary>Проверяет маркер и наличие самих файлов.</summary>
        private static bool IsUpToDate(string stampPath, string expectedHash, string targetDir)
        {
            try
            {
                if (!File.Exists(stampPath))
                    return false;

                string storedHash = File.ReadAllText(stampPath).Trim();
                if (!string.Equals(storedHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                    return false;

                return File.Exists(Path.Combine(targetDir, "yt-dlp.exe"))
                    && File.Exists(Path.Combine(targetDir, "ffmpeg.exe"));
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Распаковывает zip-поток в папку, перезаписывая файлы.</summary>
        private static void ExtractArchive(Stream zipStream, string targetDir)
        {
            using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true))
            {
                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    if (string.IsNullOrWhiteSpace(entry.Name))
                        continue; // каталог

                    // Защита от выхода за пределы целевой папки (zip-slip).
                    string destination = Path.GetFullPath(Path.Combine(targetDir, entry.FullName));
                    string targetRoot = Path.GetFullPath(targetDir)
                        .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

                    if (!destination.StartsWith(targetRoot, StringComparison.OrdinalIgnoreCase))
                        continue;

                    string dir = Path.GetDirectoryName(destination);
                    if (!string.IsNullOrEmpty(dir))
                        Directory.CreateDirectory(dir);

                    string tempPath = destination + ".tmp";

                    using (Stream source = entry.Open())
                    using (var target = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        source.CopyTo(target);
                    }

                    // Атомарная замена: недокачанный файл не останется под рабочим именем.
                    if (File.Exists(destination))
                        File.Delete(destination);

                    File.Move(tempPath, destination);
                }
            }
        }

        /// <summary>MD5-хеш потока, не меняющий его позицию вызывающего кода.</summary>
        private static string ComputeStreamHash(Stream stream)
        {
            long position = stream.Position;
            try
            {
                stream.Position = 0;
                using (var md5 = MD5.Create())
                {
                    byte[] hash = md5.ComputeHash(stream);
                    var sb = new StringBuilder(hash.Length * 2);
                    foreach (byte b in hash)
                        sb.Append(b.ToString("x2"));
                    return sb.ToString();
                }
            }
            finally
            {
                stream.Position = position;
            }
        }

        private static string FormatSize(long bytes)
        {
            if (bytes >= 1024L * 1024L)
                return (bytes / (1024.0 * 1024.0)).ToString("N1") + " МБ";
            return (bytes / 1024.0).ToString("N0") + " КБ";
        }
    }
}
