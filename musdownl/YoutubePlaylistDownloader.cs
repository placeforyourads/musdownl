using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using YoutubeDLSharp;
using YoutubeDLSharp.Metadata;
using YoutubeDLSharp.Options;

namespace musdownl
{
    /// <summary>
    /// Жёсткие пределы плейлистов. Нужны, чтобы одна ссылка на канал не забила диск:
    /// yt-dlp по такой ссылке готов качать тысячи файлов.
    /// </summary>
    public static class PlaylistLimits
    {
        /// <summary>Больше этого числа треков из одного плейлиста не берём.</summary>
        public const int MaxTracks = 200;

        /// <summary>Обложки вшиваем только первым N трекам: каждый трек — отдельный HTTP-запрос.</summary>
        public const int MaxCoverDownloads = 50;

        /// <summary>Текст ограничений, который показывается в логе перед скачиванием плейлиста.</summary>
        public static string Describe()
        {
            return string.Join(Environment.NewLine, new[]
            {
                "Ограничения плейлистов:",
                "  • берётся не больше " + MaxTracks + " треков на плейлист;",
                "  • поддерживаются только публичные плейлисты (без входа в аккаунт, без cookies);",
                "  • приватные, платные и DRM-треки пропускаются, остальные качаются;",
                "  • живые трансляции и премьеры могут не скачаться;",
                "  • обложки вшиваются первым " + MaxCoverDownloads + " трекам;",
                "  • плейлист определяется по ссылке: наличие параметра list= или /playlist.",
                "  • одна ссылка = один плейлист; вложенные каналы не разворачиваются."
            });
        }
    }

    /// <summary>Результат скачивания плейлиста: папка и треки в ней.</summary>
    public sealed class DownloadedPlaylist
    {
        /// <summary>Папка, куда сложены треки.</summary>
        public string FolderPath { get; private set; }

        /// <summary>Название плейлиста (из метаданных yt-dlp).</summary>
        public string Title { get; private set; }

        /// <summary>Успешно скачанные треки по порядку.</summary>
        public IList<DownloadedVideo> Tracks { get; private set; }

        /// <summary>Сколько треков было в плейлисте (с учётом обрезания по лимиту).</summary>
        public int TotalEntries { get; private set; }

        /// <summary>Сколько треков не удалось получить.</summary>
        public int FailedCount { get; private set; }

        public DownloadedPlaylist(
            string folderPath, string title, IList<DownloadedVideo> tracks,
            int totalEntries, int failedCount)
        {
            FolderPath = folderPath;
            Title = title;
            Tracks = tracks ?? new List<DownloadedVideo>();
            TotalEntries = totalEntries;
            FailedCount = failedCount;
        }
    }

    /// <summary>Определяет по ссылке, похожа ли она на плейлист. Без сетевых запросов.</summary>
    public static class PlaylistSupport
    {
        public static bool LooksLikePlaylist(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
                return false;

            Uri uri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri))
                return false;

            string query = uri.Query ?? string.Empty;
            if (query.IndexOf("list=", StringComparison.OrdinalIgnoreCase) >= 0)
                return true;

            string path = uri.AbsolutePath ?? string.Empty;
            if (path.IndexOf("/playlist", StringComparison.OrdinalIgnoreCase) >= 0)
                return true;

            // YouTube Music: альбомы и EP живут по адресу /playlist?list=..., но
            // ссылку иногда дают и как browse/MPRE... — считаем их плейлистами.
            if (path.IndexOf("/browse/", StringComparison.OrdinalIgnoreCase) >= 0)
                return true;

            // SoundCloud: плейлисты живут по адресу /user/sets/name.
            if (path.IndexOf("/sets/", StringComparison.OrdinalIgnoreCase) >= 0)
                return true;

            // music.youtube.com отдаёт альбомы по /playlist с параметром list=.
            if (string.Equals(uri.Host, "music.youtube.com", StringComparison.OrdinalIgnoreCase))
                return true;

            return false;
        }
    }

    /// <summary>
    /// Скачивание плейлиста: создаёт папку по названию плейлиста и складывает туда треки.
    /// Ничего не архивирует.
    /// </summary>
    public sealed class YoutubePlaylistDownloader
    {
        private readonly YoutubeDL _ytdl;
        private readonly OptionSet _options;
        private readonly string _tempDir;
        private readonly string _filesDir;
        private readonly bool _audioMode;
        private readonly int _maxHeight;
        private readonly AudioConversionFormat _audioFormat;
        private readonly IDownloadStatus _status;

        /// <summary>
        /// Название плейлиста, если оно уже известно. Нужно, чтобы при ошибке
        /// в списке статусов оставалось осмысленное название, а не заглушка.
        /// </summary>
        public string LastTitle { get; private set; }

        public YoutubePlaylistDownloader(
            YoutubeDL ytdl,
            string tempDir,
            string filesDir,
            bool audioMode,
            int maxHeight = 0,
            AudioConversionFormat audioFormat = AudioConversionFormat.Mp3,
            OptionSet options = null,
            IDownloadStatus status = null)
        {
            if (ytdl == null)
                throw new ArgumentNullException(nameof(ytdl));
            if (string.IsNullOrWhiteSpace(tempDir))
                throw new ArgumentException("Не указана временная папка.", nameof(tempDir));
            if (string.IsNullOrWhiteSpace(filesDir))
                throw new ArgumentException("Не указана папка для файлов.", nameof(filesDir));

            _ytdl = ytdl;
            _tempDir = tempDir;
            _filesDir = filesDir;
            _audioMode = audioMode;
            _maxHeight = maxHeight > 0 ? maxHeight : 0;
            _audioFormat = audioFormat;
            _options = options;
            _status = status;
        }

        /// <summary>
        /// Пробует скачать плейлист. Возвращает null, если ссылка оказалась одиночным видео —
        /// тогда вызывающий код качает её обычным путём.
        /// </summary>
        public async Task<DownloadedPlaylist> TryDownloadAsync(
            string url,
            CancellationToken ct,
            IProgress<DownloadProgress> progress,
            IProgress<string> output)
        {
            if (string.IsNullOrWhiteSpace(url))
                throw new ArgumentException("Не указана ссылка.", nameof(url));

            Report(output, "Проверка ссылки на плейлист...");

            var fetch = await _ytdl.RunVideoDataFetch(
                url, ct: ct, flat: true, overrideOptions: _options);
            Utils.EnsureSuccess(fetch);

            VideoData data = fetch.Data;

            // Ссылка вида watch?v=X&list=Y по умолчанию отдаёт одиночное видео.
            // Если в ссылке есть list=, принудительно просим yt-dlp развернуть плейлист.
            if ((data == null || data.ResultType != MetadataType.Playlist)
                && HasListParameter(url))
            {
                Report(output, "В ссылке есть list= — запрашиваю плейлист целиком...");

                var playlistFetchOptions = new OptionSet { YesPlaylist = true };
                if (_options != null && !string.IsNullOrWhiteSpace(_options.CacheDir))
                    playlistFetchOptions.CacheDir = _options.CacheDir;

                var retry = await _ytdl.RunVideoDataFetch(
                    url, ct: ct, flat: true, overrideOptions: playlistFetchOptions);

                if (retry != null && retry.Success && retry.Data != null)
                    data = retry.Data;
            }

            VideoData[] entries = data != null ? data.Entries : null;

            // Одиночное видео (в том числе ссылка на ролик внутри плейлиста) — не наш случай.
            if (data == null || data.ResultType != MetadataType.Playlist
                || entries == null || entries.Length < 2)
            {
                Report(output, "Это не плейлист — качаю как одиночный файл.");
                return null;
            }

            string title = string.IsNullOrWhiteSpace(data.Title)
                ? "Плейлист"
                : data.Title.Trim();

            LastTitle = title;

            int total = entries.Length;
            bool truncated = total > PlaylistLimits.MaxTracks;
            if (truncated)
            {
                Report(output, string.Format(
                    "В плейлисте {0} треков, возьму первые {1} (лимит).",
                    total, PlaylistLimits.MaxTracks));
                total = PlaylistLimits.MaxTracks;
                entries = entries.Take(total).ToArray();
            }

            string folder = CreatePlaylistFolder(title);
            Report(output, "Плейлист: " + title);
            Report(output, "Треков: " + total);
            Report(output, "Папка: " + StorePath.ToStored(folder));
            Report(output, PlaylistLimits.Describe());

            // Сразу показываем все треки как «в процессе»: yt-dlp качает их пачкой,
            // а по завершении перекрасим каждый в успех или неудачу.
            var statusIds = new int[entries.Length];
            for (int i = 0; i < entries.Length; i++)
            {
                string entryTitle = entries[i] != null && !string.IsNullOrWhiteSpace(entries[i].Title)
                    ? entries[i].Title
                    : "Трек " + (i + 1);
                statusIds[i] = _status != null ? _status.Add(entryTitle) : 0;
            }

            // Плейлист скачивается в свою папку; одиночные файлы остаются во временной.
            string previousFolder = _ytdl.OutputFolder;
            string[] files;

            try
            {
                _ytdl.OutputFolder = folder;

                var playlistOptions = new OptionSet
                {
                    // -I 1:N — современная замена устаревшему --playlist-end.
                    PlaylistItems = "1:" + total,
                    IgnoreErrors = true,
                    // Чистит только запрещённые в Windows символы, сохраняя кириллицу.
                    WindowsFilenames = true
                };

                if (_options != null && !string.IsNullOrWhiteSpace(_options.CacheDir))
                    playlistOptions.CacheDir = _options.CacheDir;

                if (!_audioMode)
                    playlistOptions.MergeOutputFormat = DownloadMergeFormat.Mp4;

                RunResult<string[]> result;

                if (_audioMode)
                {
                    result = await _ytdl.RunAudioPlaylistDownload(
                        url,
                        format: _audioFormat,
                        ct: ct,
                        progress: progress,
                        output: output,
                        overrideOptions: playlistOptions);
                }
                else
                {
                    result = await _ytdl.RunVideoPlaylistDownload(
                        url,
                        format: FormatSelector,
                        recodeFormat: VideoRecodeFormat.None,
                        ct: ct,
                        progress: progress,
                        output: output,
                        overrideOptions: playlistOptions);
                }

                // С IgnoreErrors yt-dlp возвращает ненулевой код, если хоть один трек
                // не скачался (в альбомах/EP часто есть недоступные). Раньше здесь
                // падал EnsureSuccess — и уже скачанные треки терялись вместе с ошибкой.
                files = result != null ? (result.Data ?? new string[0]) : new string[0];

                if (result == null || !result.Success)
                {
                    // Что реально легло на диск — важнее кода возврата.
                    string[] onDisk = ListFiles(folder);

                    if (onDisk.Length == 0)
                    {
                        if (result == null)
                            throw new InvalidOperationException("yt-dlp не вернул результат скачивания плейлиста.");

                        Utils.EnsureSuccess(result);   // бросит с внятным текстом
                        throw new InvalidOperationException("yt-dlp не скачал ни одного трека.");
                    }

                    if (files.Length == 0)
                    {
                        Report(output, "yt-dlp сообщил об ошибке, но файлы на диске есть — беру их.");
                        files = onDisk;
                    }
                    else
                    {
                        Report(output, "Часть треков не скачалась (так бывает в альбомах/EP).");
                    }
                }
            }
            finally
            {
                _ytdl.OutputFolder = previousFolder;
            }

            var tracks = new List<DownloadedVideo>();
            var limitWarningShown = false;
            // Отмечаем, чьи статусы уже перекрашены: остальные по завершении — неудачи.
            var reported = new bool[entries.Length];

            // Пути из stdout могли прийти в неверной кодировке (Python на русской Windows).
            // В этом случае файлы на диске правильные — берём список прямо из папки.
            bool pathsBroken = false;
            foreach (string reportedPath in files)
            {
                if (!string.IsNullOrWhiteSpace(reportedPath) && !File.Exists(reportedPath))
                {
                    pathsBroken = true;
                    break;
                }
            }

            if (pathsBroken)
            {
                string[] onDisk = ListFiles(folder);
                if (onDisk.Length > 0)
                {
                    Report(output, "Пути из yt-dlp были искажены — беру файлы из папки.");
                    files = onDisk;
                }
            }

            for (int i = 0; i < files.Length; i++)
            {
                ct.ThrowIfCancellationRequested();

                string file = files[i];
                if (string.IsNullOrWhiteSpace(file) || !File.Exists(file))
                    continue;

                // Метаданные берём по названию файла, а не по индексу:
                // при IgnoreErrors пропущенный трек сдвигает нумерацию.
                VideoData entry = MatchEntry(entries, file, i);
                var track = new DownloadedVideo(file, entry);
                tracks.Add(track);

                if (_audioMode)
                {
                    bool withCover = i < PlaylistLimits.MaxCoverDownloads;
                    if (!withCover && !limitWarningShown)
                    {
                        Report(output, string.Format(
                            "Обложки: вшиваю только первым {0} трекам.", PlaylistLimits.MaxCoverDownloads));
                        limitWarningShown = true;
                    }

                    await ApplyTagsAsync(track, entry, i + 1, withCover, ct, output);
                }

                // Трек реально лежит на диске — он успешен.
                int statusIndex = entry != null ? Array.IndexOf(entries, entry) : -1;
                if (statusIndex < 0)
                    statusIndex = i < entries.Length ? i : -1;

                if (statusIndex >= 0 && statusIndex < statusIds.Length)
                {
                    reported[statusIndex] = true;
                    if (_status != null)
                        _status.Success(statusIds[statusIndex], track.Title);
                }
            }

            // Всё, что yt-dlp не отдал (или отдал битым путём), считаем неудачным.
            for (int i = 0; i < statusIds.Length; i++)
            {
                if (reported[i] || _status == null)
                    continue;

                // Передаём название трека явно: при недоступном видео в списке
                // должна остаться его подпись, а не общая заглушка.
                string trackTitle = entries[i] != null && !string.IsNullOrWhiteSpace(entries[i].Title)
                    ? entries[i].Title
                    : "Трек " + (i + 1);

                _status.Fail(statusIds[i], trackTitle, "не скачано");
            }

            int failed = Math.Max(0, total - tracks.Count);
            if (failed > 0)
                Report(output, string.Format("Пропущено треков: {0}", failed));

            if (truncated)
                Report(output, "Внимание: плейлист обрезан по лимиту " + PlaylistLimits.MaxTracks + " треков.");

            return new DownloadedPlaylist(folder, title, tracks, total, failed);
        }

        /// <summary>
        /// Пытается узнать название трека по ссылке, даже если развернуть плейлист
        /// не удалось (недоступный ролик, удалённый список). Нужно только для
        /// подписи в списке статусов, поэтому любые ошибки глотаются.
        /// </summary>
        public async Task<string> TryGetSingleTitleAsync(string url, CancellationToken ct)
        {
            try
            {
                var options = new OptionSet { NoPlaylist = true };

                if (_options != null && !string.IsNullOrWhiteSpace(_options.CacheDir))
                    options.CacheDir = _options.CacheDir;

                var fetch = await _ytdl.RunVideoDataFetch(
                    url, ct: ct, flat: true, overrideOptions: options);

                if (fetch != null && fetch.Success && fetch.Data != null
                    && !string.IsNullOrWhiteSpace(fetch.Data.Title))
                {
                    return fetch.Data.Title.Trim();
                }
            }
            catch (Exception)
            {
                // Название — не повод показывать пользователю ещё одну ошибку.
            }

            // yt-dlp не смог (недоступный/удалённый ролик) — спрашиваем сам YouTube.
            // Это отдельный канал, он часто знает название даже для таких видео.
            return await VideoTitleResolver.TryResolveAsync(url, ct);
        }

        private async Task ApplyTagsAsync(
            DownloadedVideo track, VideoData entry, int number,
            bool withCover, CancellationToken ct, IProgress<string> output)
        {
            try
            {
                AudioTagData tags = AudioTags.FromMetadata(entry, track.Title);

                // В плейлисте номер трека — это его позиция, если yt-dlp не дал своего.
                if ((!tags.Track.HasValue || tags.Track.Value == 0) && number > 0)
                    tags.Track = (uint)number;

                string coverPath = null;
                if (withCover && entry != null)
                {
                    try
                    {
                        coverPath = await YoutubeAudioDownloader.DownloadCoverAsync(entry, _tempDir, ct);
                    }
                    catch (Exception ex)
                    {
                        Report(output, "Обложка не получена: " + ex.Message);
                    }
                }

                try
                {
                    AudioTags.Apply(
                        track.FilePath, tags, coverPath, _ytdl.FFmpegPath,
                        line => Report(output, "  " + Path.GetFileName(track.FilePath) + ": " + line));
                }
                finally
                {
                    if (!string.IsNullOrWhiteSpace(coverPath))
                    {
                        try { File.Delete(coverPath); } catch { }
                    }
                }
            }
            catch (Exception ex)
            {
                Report(output, "Теги не записаны (" + Path.GetFileName(track.FilePath) + "): " + ex.Message);
            }
        }

        /// <summary>В ссылке есть параметр list= (плейлист внутри ссылки на ролик).</summary>
        private static bool HasListParameter(string url)
        {
            Uri uri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri))
                return false;

            string query = uri.Query ?? string.Empty;
            return query.IndexOf("list=", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// Перечисляет готовые медиафайлы в папке плейлиста. Нужно, когда yt-dlp
        /// вернул ошибку или испорченные кодировкой пути: на диске файлы всё равно есть.
        /// </summary>
        private static string[] ListFiles(string folder)
        {
            try
            {
                if (!Directory.Exists(folder))
                    return new string[0];

                var known = new[]
                {
                    ".mp4", ".mkv", ".webm", ".flv", ".avi", ".mov",
                    ".mp3", ".m4a", ".wav", ".flac", ".aac", ".opus", ".ogg"
                };

                var files = new List<string>();
                foreach (string path in Directory.GetFiles(folder))
                {
                    if (path.EndsWith(".part", StringComparison.OrdinalIgnoreCase) ||
                        path.EndsWith(".ytdl", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (known.Contains(Path.GetExtension(path).ToLowerInvariant()))
                        files.Add(path);
                }

                files.Sort(StringComparer.OrdinalIgnoreCase);
                return files.ToArray();
            }
            catch
            {
                return new string[0];
            }
        }

        /// <summary>
        /// Ищет метаданные трека по имени скачанного файла.
        /// Сначала точное совпадение заголовка, потом позиция, потом ничего.
        /// </summary>
        private static VideoData MatchEntry(VideoData[] entries, string file, int index)
        {
            if (entries == null || entries.Length == 0)
                return null;

            string baseName = Path.GetFileNameWithoutExtension(file);

            foreach (VideoData candidate in entries)
            {
                if (candidate == null || string.IsNullOrWhiteSpace(candidate.Title))
                    continue;

                if (string.Equals(candidate.Title.Trim(), baseName, StringComparison.OrdinalIgnoreCase))
                    return candidate;

                // yt-dlp чистит имя (--windows-filenames), поэтому сравниваем и по префиксу.
                if (baseName.StartsWith(DownloadedVideo.SanitizeFileName(candidate.Title),
                        StringComparison.OrdinalIgnoreCase))
                    return candidate;
            }

            return index >= 0 && index < entries.Length ? entries[index] : null;
        }

        /// <summary>Создаёт папку плейлиста, не затирая уже существующую.</summary>
        private string CreatePlaylistFolder(string title)
        {
            Directory.CreateDirectory(_filesDir);

            string safe = DownloadedVideo.SanitizeFileName(title);
            if (safe == "video")
                safe = "Плейлист";
            string folder = Path.Combine(_filesDir, safe);
            int n = 2;
            while (Directory.Exists(folder) && Directory.GetFileSystemEntries(folder).Length > 0)
            {
                folder = Path.Combine(_filesDir, safe + " (" + n + ")");
                n++;
            }

            Directory.CreateDirectory(folder);
            return folder;
        }

        /// <summary>Селектор формата — тот же, что у одиночного видео.</summary>
        private string FormatSelector
        {
            get
            {
                if (_maxHeight <= 0)
                    return "bestvideo+bestaudio/best";

                return string.Format(
                    "bestvideo[height<={0}][ext=mp4]+bestaudio[ext=m4a]/" +
                    "bestvideo[height<={0}]+bestaudio/best[height<={0}]/best",
                    _maxHeight);
            }
        }

        private static void Report(IProgress<string> output, string message)
        {
            if (output != null && !string.IsNullOrWhiteSpace(message))
                output.Report(message);
        }
    }
}
