using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace musdownl
{
    /// <summary>
    /// Достаёт всё, что нужно программе, из встроенного ресурса при первом запуске.
    /// Ресурс — zip-архив <c>musdownl.Resources.Binaries.zip</c> внутри exe:
    /// в корне лежат yt-dlp и ffmpeg, в папке <c>libs/</c> — управляемые сборки.
    /// Поэтому рядом с программой ничего ставить не нужно, а интернет для первого
    /// запуска не требуется.
    /// </summary>
    internal static class EmbeddedBinaries
    {
        private const string ResourceName = "musdownl.Resources.Binaries.zip";

        /// <summary>Папка внутри архива, где лежат управляемые DLL (не бинарники).</summary>
        private const string LibrariesPrefix = "libs/";

        /// <summary>Маркер: хранит хеш архива, из которого уже распакованы бинарники.</summary>
        private const string BinariesStampFileName = ".binaries.stamp";

        /// <summary>Маркер: хранит хеш архива, из которого уже распакованы библиотеки.</summary>
        private const string LibrariesStampFileName = ".libs.stamp";

        /// <summary>Без этих файлов не работает скачивание.</summary>
        private static readonly string[] RequiredBinaries = { "yt-dlp.exe", "ffmpeg.exe" };

        /// <summary>
        /// Управляемые сборки, без которых exe не запустится. Список нужен и для
        /// проверки «всё ли на месте» после распаковки, и как документация состава.
        /// </summary>
        private static readonly string[] RequiredLibraries =
        {
            "Microsoft.Bcl.AsyncInterfaces.dll",
            "Newtonsoft.Json.dll",
            "SoundCloudExplode.dll",
            "System.Buffers.dll",
            "System.IO.Pipelines.dll",
            "System.Memory.dll",
            "System.Numerics.Vectors.dll",
            "System.Runtime.CompilerServices.Unsafe.dll",
            "System.Text.Encodings.Web.dll",
            "System.Text.Json.dll",
            "System.Threading.Tasks.Extensions.dll",
            "System.ValueTuple.dll",
            "TagLibSharp.dll",
            "YoutubeDLSharp.dll"
        };

        private static readonly object ResolverLock = new object();
        private static bool _resolverRegistered;

        /// <summary>
        /// Гарантирует, что yt-dlp и ffmpeg лежат в <paramref name="targetDir"/>.
        /// Возвращает true, если файлы на месте (распакованы сейчас или были раньше).
        /// </summary>
        public static bool EnsureBinaries(string targetDir, Action<string> log = null)
        {
            return EnsureArchive(
                targetDir, BinariesStampFileName, RequiredBinaries, librariesOnly: false,
                label: "yt-dlp и ffmpeg", log: log);
        }

        /// <summary>
        /// Гарантирует, что управляемые библиотеки распакованы в <paramref name="targetDir"/>,
        /// и подключает загрузчик, который берёт их только оттуда. Вызывается из Main
        /// до первого обращения к типам, которым эти библиотеки нужны.
        /// </summary>
        public static bool EnsureLibraries(string targetDir, Action<string> log = null)
        {
            bool ok = EnsureArchive(
                targetDir, LibrariesStampFileName, RequiredLibraries, librariesOnly: true,
                label: "встроенные библиотеки", log: log);

            if (ok)
                RegisterAssemblyResolver(targetDir);

            return ok;
        }

        /// <summary>
        /// Учит CLR искать отсутствующие сборки в папке, куда мы их распаковали.
        /// Без этого exe работал бы только при наличии DLL рядом с ним.
        /// </summary>
        public static void RegisterAssemblyResolver(string libraryDir)
        {
            if (string.IsNullOrWhiteSpace(libraryDir))
                throw new ArgumentException("Не указана папка с библиотеками.", nameof(libraryDir));

            string directory = Path.GetFullPath(libraryDir);

            lock (ResolverLock)
            {
                if (_resolverRegistered)
                    return;

                _resolverRegistered = true;
            }

            AppDomain.CurrentDomain.AssemblyResolve += (sender, args) =>
            {
                try
                {
                    AssemblyName requested;
                    try
                    {
                        requested = new AssemblyName(args.Name);
                    }
                    catch
                    {
                        return null;
                    }

                    string simpleName = requested.Name;
                    if (string.IsNullOrWhiteSpace(simpleName))
                        return null;

                    // Уже загруженная сборка с тем же именем и подходящей версией —
                    // лучший ответ: второй экземпляр той же библиотеки означает
                    // другой тип ValueTask и MissingMethodException на ровном месте.
                    Assembly loaded = FindLoaded(simpleName, requested.Version);
                    if (loaded != null)
                        return loaded;

                    string path = Path.Combine(directory, simpleName + ".dll");
                    if (!File.Exists(path))
                        return null;

                    Assembly fromDisk = Assembly.Load(File.ReadAllBytes(path));

                    // Если ровно эту версию уже загружали под другим запросом,
                    // отдаём загруженный экземпляр, а не свежую копию.
                    Assembly sameVersion = FindLoaded(simpleName, fromDisk.GetName().Version);
                    return sameVersion ?? fromDisk;
                }
                catch
                {
                    // Пусть CLR попробует найти сборку обычным способом.
                    return null;
                }
            };
        }

        /// <summary>
        /// Ищет уже загруженную сборку по простому имени. Если задана версия,
        /// сначала пробуем точное совпадение, потом любую загруженную копию:
        /// подсунуть её вместо запрошенной версии безопаснее, чем загрузить
        /// вторую копию того же типа (иначе типы из разных копий несовместимы).
        /// </summary>
        private static Assembly FindLoaded(string simpleName, Version version = null)
        {
            Assembly fallback = null;

            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (assembly.IsDynamic)
                    continue;

                AssemblyName name;
                try
                {
                    name = assembly.GetName();
                }
                catch
                {
                    continue;
                }

                if (!string.Equals(name.Name, simpleName, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (version != null && name.Version == version)
                    return assembly;

                if (fallback == null)
                    fallback = assembly;
            }

            return fallback;
        }

        /// <summary>
        /// Общая логика: проверить маркер, распаковать нужную часть архива,
        /// записать маркер. Возвращает true, если все требуемые файлы на месте.
        /// </summary>
        private static bool EnsureArchive(
            string targetDir, string stampFileName, string[] requiredFiles,
            bool librariesOnly, string label, Action<string> log)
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
                        log?.Invoke("Встроенный архив " + ResourceName + " не найден в сборке.");
                        return false;
                    }

                    Directory.CreateDirectory(targetDir);

                    string stampPath = Path.Combine(targetDir, stampFileName);
                    string currentHash = ComputeStreamHash(resource);

                    // Уже распаковано именно из этого архива и файлы целы — ничего не делаем.
                    if (IsUpToDate(stampPath, currentHash, targetDir, requiredFiles))
                    {
                        log?.Invoke(label + " уже распакованы.");
                        return true;
                    }

                    log?.Invoke("Распаковка: " + label + " (" +
                                FormatSize(resource.Length) + " архив)...");

                    resource.Position = 0;
                    ExtractArchive(resource, targetDir, librariesOnly);

                    try
                    {
                        File.WriteAllText(stampPath, currentHash);
                    }
                    catch
                    {
                        // Маркер не критичен: при следующем запуске просто распакуем заново.
                    }

                    bool complete = requiredFiles.All(
                        name => File.Exists(Path.Combine(targetDir, name)));

                    log?.Invoke(complete
                        ? label + " готовы."
                        : label + ": часть файлов не распаковалась.");

                    return complete;
                }
            }
            catch (Exception ex)
            {
                log?.Invoke("Не удалось распаковать " + label + ": " + ex.Message);
                return false;
            }
        }

        /// <summary>Проверяет маркер и наличие самих файлов.</summary>
        private static bool IsUpToDate(
            string stampPath, string expectedHash, string targetDir, string[] requiredFiles)
        {
            try
            {
                if (!File.Exists(stampPath))
                    return false;

                string storedHash = File.ReadAllText(stampPath).Trim();
                if (!string.Equals(storedHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                    return false;

                return requiredFiles.All(
                    name => File.Exists(Path.Combine(targetDir, name)));
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Распаковывает из zip-потока либо управляемые библиотеки (папка libs/),
        /// либо всё остальное — бинарники. Перезаписывает файлы.
        /// </summary>
        private static void ExtractArchive(Stream zipStream, string targetDir, bool librariesOnly)
        {
            using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true))
            {
                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    if (string.IsNullOrWhiteSpace(entry.Name))
                        continue; // каталог

                    string entryPath = entry.FullName.Replace('\\', '/');
                    bool isLibrary = entryPath.StartsWith(
                        LibrariesPrefix, StringComparison.OrdinalIgnoreCase);

                    if (isLibrary != librariesOnly)
                        continue;

                    // Для библиотек отрезаем префикс libs/: распаковываем их прямо в целевую папку.
                    string relativePath = isLibrary
                        ? entryPath.Substring(LibrariesPrefix.Length)
                        : entryPath;

                    if (string.IsNullOrWhiteSpace(relativePath))
                        continue;

                    // Защита от выхода за пределы целевой папки (zip-slip).
                    string destination = Path.GetFullPath(Path.Combine(targetDir, relativePath));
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
