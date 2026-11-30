using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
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
        /// <summary>
        /// Название последнего файла, известное загрузчику. Заполняется, как только
        /// получены метаданные — нужно, чтобы при ошибке в списке статусов было
        /// видно название трека, а не заглушка «Скачивание...».
        /// </summary>
        string LastTitle { get; }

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

    /// <summary>
    /// Достаёт название ролика напрямую из YouTube, минуя yt-dlp. Нужен, когда
    /// скачивание падает на недоступном видео: yt-dlp в этом случае метаданных
    /// не отдаёт, а веб-страница/oEmbed название обычно ещё знают.
    /// </summary>
    internal static class VideoTitleResolver
    {
        private const int TimeoutMs = 8000;

        /// <summary>
        /// Пробует получить название: oEmbed, затем og:title со страницы ролика.
        /// Возвращает null, если оба источника не ответили (удалённое видео,
        /// приватный ролик, нет сети). Ошибки наружу не пробрасываются.
        /// </summary>
        public static async Task<string> TryResolveAsync(string url, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(url))
                return null;

            foreach (string candidate in Candidates(url))
            {
                string title = await TryOEmbedAsync(candidate, ct);
                if (!string.IsNullOrWhiteSpace(title))
                    return title;
            }

            // og:title со страницы — последняя попытка, уже по исходной ссылке.
            return await TryPageTitleAsync(url, ct);
        }

        /// <summary>
        /// Ссылки для запроса названия: исходная и каноническая watch-ссылка.
        /// Вторая нужна, когда пользователь дал ссылку на плейлист с параметром v=
        /// (например, трек внутри альбома): название есть у самого ролика.
        /// </summary>
        private static System.Collections.Generic.IEnumerable<string> Candidates(string url)
        {
            yield return url;

            string id = ExtractVideoId(url);
            if (id == null)
                yield break;

            string canonical = "https://www.youtube.com/watch?v=" + id;
            if (!string.Equals(canonical, url, StringComparison.OrdinalIgnoreCase))
                yield return canonical;
        }

        private static string ExtractVideoId(string url)
        {
            try
            {
                var uri = new Uri(url);

                string query = uri.Query;
                if (!string.IsNullOrEmpty(query))
                {
                    int at = query.IndexOf("v=", StringComparison.OrdinalIgnoreCase);
                    if (at >= 0)
                    {
                        string rest = query.Substring(at + 2);
                        int amp = rest.IndexOf('&');
                        if (amp >= 0)
                            rest = rest.Substring(0, amp);

                        rest = Uri.UnescapeDataString(rest).Trim();
                        return rest.Length == 11 ? rest : null;
                    }
                }

                string host = uri.Host.ToLowerInvariant();
                string path = uri.AbsolutePath.Trim('/');

                if (host == "youtu.be")
                {
                    int slash = path.IndexOf('/');
                    string id = slash >= 0 ? path.Substring(0, slash) : path;
                    return id.Length == 11 ? id : null;
                }

                // /shorts/<id>, /embed/<id>, /live/<id>
                string[] prefixes = { "shorts/", "embed/", "live/" };
                foreach (string prefix in prefixes)
                {
                    if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        string id = path.Substring(prefix.Length);
                        int slash = id.IndexOf('/');
                        if (slash >= 0)
                            id = id.Substring(0, slash);

                        return id.Length == 11 ? id : null;
                    }
                }
            }
            catch (Exception)
            {
                // Некорректная ссылка — каноническую не построить.
            }

            return null;
        }

        private static async Task<string> TryOEmbedAsync(string url, CancellationToken ct)
        {
            // У YouTube и SoundCloud свои oEmbed-эндпоинты, формат ответа одинаковый.
            string[] endpoints =
            {
                "https://www.youtube.com/oembed?format=json&url=" + Uri.EscapeDataString(url),
                "https://soundcloud.com/oembed?format=json&url=" + Uri.EscapeDataString(url)
            };

            foreach (string endpoint in endpoints)
            {
                try
                {
                    string body = await GetStringAsync(endpoint, ct);
                    if (string.IsNullOrWhiteSpace(body))
                        continue;

                    var json = Newtonsoft.Json.Linq.JObject.Parse(body);
                    string title = (string)json["title"];

                    if (!string.IsNullOrWhiteSpace(title))
                        return title.Trim();
                }
                catch (Exception)
                {
                    // Пробуем следующий эндпоинт.
                }
            }

            return null;
        }

        private static async Task<string> TryPageTitleAsync(string url, CancellationToken ct)
        {
            try
            {
                string html = await GetStringAsync(url, ct);
                if (string.IsNullOrWhiteSpace(html))
                    return null;

                // og:title — точнее, чем <title> (в <title> бывает дописан суффикс).
                // Атрибуты у разных сайтов идут в разном порядке — пробуем оба варианта.
                string title = Match(html,
                    "<meta[^>]+property=[\"']og:title[\"'][^>]+content=[\"']([^\"']+)[\"']");

                if (string.IsNullOrWhiteSpace(title))
                {
                    title = Match(html,
                        "<meta[^>]+content=[\"']([^\"']+)[\"'][^>]+property=[\"']og:title[\"']");
                }

                if (string.IsNullOrWhiteSpace(title))
                {
                    title = Match(html, "<title>([^<]+)</title>");

                    if (!string.IsNullOrWhiteSpace(title))
                    {
                        const string suffix = " - YouTube";
                        if (title.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                            title = title.Substring(0, title.Length - suffix.Length);
                    }
                }

                if (string.IsNullOrWhiteSpace(title))
                    return null;

                title = WebUtility.HtmlDecode(title).Trim();

                // Стены согласия/капчи и заглушки сайта — не название трека.
                if (IsUseless(title))
                    return null;

                return title;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>Служебные заголовки, которые названием ролика не являются.</summary>
        private static bool IsUseless(string title)
        {
            if (title.Length < 2)
                return true;

            string[] junk =
            {
                "youtube", "youtube music", "soundcloud", "before you continue",
                "before you continue to youtube", "sign in", "access denied", "error"
            };

            foreach (string word in junk)
            {
                if (string.Equals(title, word, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        private static string Match(string text, string pattern)
        {
            var match = System.Text.RegularExpressions.Regex.Match(
                text, pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            return match.Success ? match.Groups[1].Value : null;
        }

        private static async Task<string> GetStringAsync(string address, CancellationToken ct)
        {
            var request = (HttpWebRequest)WebRequest.Create(address);
            request.Timeout = TimeoutMs;
            request.ReadWriteTimeout = TimeoutMs;
            request.UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64)";
            request.Accept = "text/html,application/json";

            using (ct.Register(() => { try { request.Abort(); } catch (Exception) { } }))
            using (var response = (HttpWebResponse)await request.GetResponseAsync())
            using (var stream = response.GetResponseStream())
            {
                if (stream == null)
                    return null;

                using (var reader = new StreamReader(stream, Encoding.UTF8))
                    return await reader.ReadToEndAsync();
            }
        }
    }

    /// <summary>Скачивание видеофайла (MP4) через yt-dlp с выбором максимальной высоты.</summary>
    public sealed class YoutubeVideoDownloader : IMediaDownloader
    {
        private readonly YoutubeDL _ytdl;
        private readonly OptionSet _options;
        private readonly int _maxHeight;

        /// <summary>Название ролика, полученное вместе с метаданными (может быть null).</summary>
        public string LastTitle { get; private set; }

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

            // Запоминаем название сразу: если скачивание упадёт, статус покажет его,
            // а не общую заглушку.
            LastTitle = metadata != null && !string.IsNullOrWhiteSpace(metadata.Title)
                ? metadata.Title
                : null;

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
