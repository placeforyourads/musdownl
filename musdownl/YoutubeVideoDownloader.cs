using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using YoutubeDLSharp;
using YoutubeDLSharp.Metadata;
using YoutubeDLSharp.Options;

namespace musdownl
{
    /// <summary>Общий контракт загрузчика: возвращает скачанный файл как объект.</summary>
    public interface IMediaDownloader
    {
        Task<DownloadedVideo> DownloadAsync(
            string url,
            CancellationToken ct,
            IProgress<DownloadProgress> progress,
            IProgress<string> output);
    }

    /// <summary>Получение метаданных без скачивания. Нужно и видео, и аудио.</summary>
    internal static class MediaMetadata
    {
        public static async Task<VideoData> FetchAsync(
            YoutubeDL ytdl, string url, CancellationToken ct, OptionSet options)
        {
            var result = await ytdl.RunVideoDataFetch(url, ct: ct, overrideOptions: options);
            Utils.EnsureSuccess(result);
            return result.Data;
        }
    }

    /// <summary>Скачивание видеофайла (MP4) через yt-dlp с выбором максимальной высоты.</summary>
    public sealed class YoutubeVideoDownloader : IMediaDownloader
    {
        private readonly YoutubeDL _ytdl;
        private readonly OptionSet _options;
        private readonly int _maxHeight;

        /// <param name="ytdl">Экземпляр YoutubeDL с настроенными путями.</param>
        /// <param name="maxHeight">Максимальная высота кадра (1080/720/480/360). 0 — без ограничения.</param>
        /// <param name="options">Дополнительные опции yt-dlp.</param>
        public YoutubeVideoDownloader(YoutubeDL ytdl, int maxHeight = 0, OptionSet options = null)
        {
            if (ytdl == null)
                throw new ArgumentNullException(nameof(ytdl));

            _ytdl = ytdl;
            _options = options;
            _maxHeight = maxHeight > 0 ? maxHeight : 0;
        }

        /// <summary>
        /// Селектор формата: видео не выше заданной высоты + лучшее аудио.
        /// Приоритет — mp4/h264, чтобы результат склеивался без перекодирования.
        /// </summary>
        private string FormatSelector
        {
            get
            {
                if (_maxHeight <= 0)
                    return "bestvideo+bestaudio/best";

                // Сначала пробуем mp4-совместимый поток нужной высоты, потом любой.
                return string.Format(
                    "bestvideo[height<={0}][ext=mp4]+bestaudio[ext=m4a]/" +
                    "bestvideo[height<={0}]+bestaudio/best[height<={0}]/best",
                    _maxHeight);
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

            RunResult<string> result = await _ytdl.RunVideoDownload(
                url,
                FormatSelector,
                DownloadMergeFormat.Mp4,
                VideoRecodeFormat.None,
                ct: ct,
                progress: progress,
                output: output,
                overrideOptions: _options);

            Utils.EnsureSuccess(result);

            return BuildResult(ResolveDownloadedPath(result.Data), metadata);
        }

        /// <summary>
        /// Проверяет путь, который вернул yt-dlp. Если файла по нему нет,
        /// ищет самый свежий видеофайл во временной папке: путь мог прийти
        /// в неверной кодировке, но сам файл на диске лежит правильно.
        /// </summary>
        private static string ResolveDownloadedPath(string reportedPath)
        {
            if (!string.IsNullOrWhiteSpace(reportedPath) && System.IO.File.Exists(reportedPath))
                return reportedPath;

            try
            {
                string tempDir = Path.GetDirectoryName(reportedPath);
                if (string.IsNullOrWhiteSpace(tempDir) || !Directory.Exists(tempDir))
                    return reportedPath;

                var known = new[] { ".mp4", ".mkv", ".webm", ".flv", ".avi", ".mov" };
                var candidates = Directory
                    .GetFiles(tempDir)
                    .Where(f => known.Contains(Path.GetExtension(f).ToLowerInvariant()))
                    .Select(f => new FileInfo(f))
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .ToList();

                if (candidates.Count == 0)
                    return reportedPath;

                FileInfo newest = candidates[0];
                if ((DateTime.UtcNow - newest.LastWriteTimeUtc).TotalMinutes > 5)
                    return reportedPath;

                return newest.FullName;
            }
            catch
            {
                return reportedPath;
            }
        }

        private static DownloadedVideo BuildResult(string filePath, VideoData metadata)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !System.IO.File.Exists(filePath))
                throw new InvalidOperationException("yt-dlp не вернул путь к скачанному видеофайлу.");

            return new DownloadedVideo(filePath, metadata);
        }
    }
}
