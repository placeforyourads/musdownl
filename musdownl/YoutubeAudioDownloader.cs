using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using YoutubeDLSharp;
using YoutubeDLSharp.Metadata;
using YoutubeDLSharp.Options;

namespace musdownl
{
    /// <summary>Скачивание аудио через yt-dlp + запись тегов и получение обложки.</summary>
    public sealed class YoutubeAudioDownloader : IMediaDownloader
    {
        private readonly YoutubeDL _ytdl;
        private readonly OptionSet _options;
        private readonly string _tempDir;
        private readonly AudioConversionFormat _format;

        /// <summary>Название ролика, полученное вместе с метаданными (может быть null).</summary>
        public string LastTitle { get; private set; }

        /// <param name="ytdl">Экземпляр YoutubeDL с настроенными путями.</param>
        /// <param name="tempDir">Папка для временных файлов (обложка).</param>
        /// <param name="format">Формат конвертации: Mp3, M4a, Wav, Flac.</param>
        /// <param name="options">Дополнительные опции yt-dlp.</param>
        public YoutubeAudioDownloader(
            YoutubeDL ytdl,
            string tempDir,
            AudioConversionFormat format = AudioConversionFormat.Mp3,
            OptionSet options = null)
        {
            if (ytdl == null)
                throw new ArgumentNullException(nameof(ytdl));
            if (string.IsNullOrWhiteSpace(tempDir))
                throw new ArgumentException("Не указана временная папка.", nameof(tempDir));

            _ytdl = ytdl;
            _options = options;
            _tempDir = tempDir;
            _format = format;
        }

        /// <summary>Расширение, которое yt-dlp даст файлу для выбранного формата.</summary>
        public static string ExtensionFor(AudioConversionFormat format)
        {
            switch (format)
            {
                case AudioConversionFormat.M4a: return ".m4a";
                case AudioConversionFormat.Wav: return ".wav";
                case AudioConversionFormat.Flac: return ".flac";
                case AudioConversionFormat.Aac: return ".aac";
                case AudioConversionFormat.Opus: return ".opus";
                case AudioConversionFormat.Vorbis: return ".ogg";
                default: return ".mp3";
            }
        }

        public async Task<DownloadedVideo> DownloadAsync(
            string url,
            CancellationToken ct,
            IProgress<DownloadProgress> progress,
            IProgress<string> output)
        {
            if (string.IsNullOrWhiteSpace(url))
                throw new ArgumentException("Не указана ссылка.", nameof(url));

            VideoData metadata = await MediaMetadata.FetchAsync(_ytdl, url, ct, _options);

            // Запоминаем название сразу: если скачивание упадёт, статус покажет его,
            // а не общую заглушку.
            LastTitle = metadata != null && !string.IsNullOrWhiteSpace(metadata.Title)
                ? metadata.Title
                : null;

            RunResult<string> result = await _ytdl.RunAudioDownload(
                url,
                _format,
                ct: ct,
                progress: progress,
                output: output,
                overrideOptions: _options);

            Utils.EnsureSuccess(result);

            // Путь из stdout может прийти искажённым (кодировка консоли Python).
            // Тогда ищем свежий файл во временной папке — теги всё равно запишутся.
            string audioPath = ResolveDownloadedPath(result.Data);

            if (string.IsNullOrWhiteSpace(audioPath) || !System.IO.File.Exists(audioPath))
                throw new InvalidOperationException("yt-dlp не вернул путь к скачанному аудиофайлу.");

            // Сразу прописываем теги в MP3: Title, автор (канал), альбом, год, жанр, обложка.
            string coverPath = null;
            try
            {
                coverPath = await DownloadCoverAsync(metadata, _tempDir, ct);
            }
            catch (Exception ex)
            {
                if (output != null)
                    output.Report("Обложка не получена: " + ex.Message);
            }

            try
            {
                AudioTags.Apply(
                    audioPath,
                    AudioTags.FromMetadata(metadata),
                    coverPath,
                    _ytdl.FFmpegPath,
                    line => { if (output != null) output.Report(line); });
            }
            catch (Exception ex)
            {
                if (output != null)
                    output.Report("Теги не записаны: " + ex.Message);
            }
            finally
            {
                if (!string.IsNullOrWhiteSpace(coverPath))
                {
                    try { System.IO.File.Delete(coverPath); } catch { }
                }
            }

            return new DownloadedVideo(audioPath, metadata);
        }

        /// <summary>
        /// Проверяет путь, который вернул yt-dlp. Если файла по нему нет,
        /// ищет самый свежий аудиофайл во временной папке: путь мог прийти
        /// в неверной кодировке, но сам файл на диске лежит правильно.
        /// </summary>
        private string ResolveDownloadedPath(string reportedPath)
        {
            if (!string.IsNullOrWhiteSpace(reportedPath) && System.IO.File.Exists(reportedPath))
                return reportedPath;

            try
            {
                if (string.IsNullOrWhiteSpace(_tempDir) || !System.IO.Directory.Exists(_tempDir))
                    return reportedPath;

                var known = new[] { ".mp3", ".m4a", ".wav", ".flac", ".aac", ".opus", ".ogg" };
                var candidates = System.IO.Directory
                    .GetFiles(_tempDir)
                    .Where(f => known.Contains(System.IO.Path.GetExtension(f).ToLowerInvariant()))
                    .Select(f => new System.IO.FileInfo(f))
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .ToList();

                if (candidates.Count == 0)
                    return reportedPath;

                // Свежий файл моложе минуты — почти наверняка только что скачанный.
                System.IO.FileInfo newest = candidates[0];
                if ((DateTime.UtcNow - newest.LastWriteTimeUtc).TotalMinutes > 5)
                    return reportedPath;

                return newest.FullName;
            }
            catch
            {
                return reportedPath;
            }
        }

        /// <summary>
        /// Скачивает превью во временный файл, чтобы вшить его в теги.
        /// Возвращает null, если обложки нет.
        /// </summary>
        public static async Task<string> DownloadCoverAsync(
            VideoData metadata,
            string tempDir,
            CancellationToken ct = default(CancellationToken))
        {
            if (metadata == null)
                return null;

            string url = metadata.Thumbnail;
            if (string.IsNullOrWhiteSpace(url) && metadata.Thumbnails != null && metadata.Thumbnails.Length > 0)
                url = metadata.Thumbnails[0].Url;

            if (string.IsNullOrWhiteSpace(url))
                return null;

            using (var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) })
            {
                http.DefaultRequestHeaders.UserAgent.ParseAdd(
                    "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");

                byte[] bytes = await http.GetByteArrayAsync(url);
                if (bytes == null || bytes.Length < 512)
                    return null;

                // Расширение должно соответствовать реальному содержимому:
                // иначе MIME в теге не совпадёт с данными и обложка не откроется.
                string ext;
                if (bytes.Length > 3 && bytes[0] == 0x89 && bytes[1] == 0x50)
                    ext = ".png";
                else if (bytes.Length > 11 && bytes[0] == 'R' && bytes[1] == 'I'
                         && bytes[8] == 'W' && bytes[9] == 'E' && bytes[10] == 'B' && bytes[11] == 'P')
                    ext = ".webp";
                else if (bytes.Length > 2 && bytes[0] == 0xFF && bytes[1] == 0xD8)
                    ext = ".jpg";
                else if (bytes.Length > 5 && bytes[0] == 'G' && bytes[1] == 'I' && bytes[2] == 'F')
                    ext = ".gif";
                else
                    ext = ".jpg";

                string path = Path.Combine(tempDir, "cover_" + Guid.NewGuid().ToString("N") + ext);

                System.IO.File.WriteAllBytes(path, bytes);
                return path;
            }
        }
    }
}
