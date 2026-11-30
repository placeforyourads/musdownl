using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using SoundCloudExplode;
using SoundCloudExplode.Playlists;
using SoundCloudExplode.Tracks;
using YoutubeDLSharp;
using YoutubeDLSharp.Metadata;
using YoutubeDLSharp.Options;

namespace musdownl
{
    /// <summary>
    /// Скачивание аудио с SoundCloud через SoundCloudExplode.
    /// Библиотека сама достаёт client_id, разрешает ссылку в transcoding и качает
    /// progressive-поток или собирает HLS. Наша задача — выбрать формат, записать
    /// теги (см. <see cref="AudioTags.FromSoundCloudMetadata"/>) и вернуть файл.
    /// </summary>
    public sealed class SoundCloudAudioDownloader : IMediaDownloader
    {
        private static readonly object ClientLock = new object();
        private static SoundCloudClient _sharedClient;
        private static Task _sharedInit;

        private readonly string _tempDir;
        private readonly string _filesDir;
        private readonly AudioConversionFormat _format;
        private readonly string _ffmpegPath;
        private readonly Action<string> _log;
        private readonly IDownloadStatus _status;

        /// <summary>
        /// Один клиент на процесс: <see cref="SoundCloudClient.InitializeAsync"/> делает
        /// лишний запрос за client_id, а он нужен всем загрузкам.
        /// </summary>
        private readonly SoundCloudClient _client;

        /// <param name="tempDir">Папка для промежуточных файлов и обложек.</param>
        /// <param name="format">Желаемый формат результата (нужен ffmpeg для конвертации).</param>
        /// <param name="ffmpegPath">Путь к ffmpeg; может быть null — тогда формат остаётся исходным.</param>
        /// <param name="log">Необязательный приёмник сообщений.</param>
        /// <param name="status">Необязательный приёмник статусов файлов.</param>
        /// <param name="filesDir">Папка для готовых файлов. Если не задана — остаётся <paramref name="tempDir"/>.</param>
        public SoundCloudAudioDownloader(
            string tempDir,
            AudioConversionFormat format = AudioConversionFormat.Mp3,
            string ffmpegPath = null,
            Action<string> log = null,
            IDownloadStatus status = null,
            string filesDir = null)
        {
            if (string.IsNullOrWhiteSpace(tempDir))
                throw new ArgumentException("Не указана временная папка.", nameof(tempDir));

            _tempDir = tempDir;
            _filesDir = string.IsNullOrWhiteSpace(filesDir) ? tempDir : filesDir;
            _format = format;
            _ffmpegPath = ffmpegPath;
            _log = log;
            _status = status;
            _client = GetClient();
        }

        /// <summary>
        /// Название последнего трека/плейлиста, известное загрузчику. Заполняется сразу
        /// после получения метаданных, чтобы при ошибке в списке статусов было видно
        /// название, а не заглушка «Скачивание...».
        /// </summary>
        public string LastTitle { get; private set; }

        /// <summary>Общий инициализированный клиент SoundCloud.</summary>
        private static SoundCloudClient GetClient()
        {
            lock (ClientLock)
            {
                if (_sharedClient == null)
                    _sharedClient = new SoundCloudClient();

                return _sharedClient;
            }
        }

        /// <summary>
        /// Гарантирует, что client_id получен. Вызывается перед первым запросом;
        /// параллельные вызовы ждут одну и ту же инициализацию.
        /// </summary>
        private static async Task EnsureInitializedAsync(CancellationToken ct)
        {
            Task init;

            lock (ClientLock)
            {
                if (_sharedClient != null && _sharedClient.IsInitialized)
                    return;

                if (_sharedInit == null)
                    _sharedInit = GetClient().InitializeAsync(ct);

                init = _sharedInit;
            }

            try
            {
                await init;
            }
            catch
            {
                // Неудачную инициализацию не кэшируем: следующая попытка начнёт заново.
                lock (ClientLock)
                    _sharedInit = null;
                throw;
            }
        }

        // ------------------------------------------------------------ одиночный трек

        public async Task<DownloadedVideo> DownloadAsync(
            string url,
            CancellationToken ct,
            IProgress<DownloadProgress> progress,
            IProgress<string> output)
        {
            if (string.IsNullOrWhiteSpace(url))
                throw new ArgumentException("Не указана ссылка.", nameof(url));

            Report(output, "SoundCloud: инициализация...");
            await EnsureInitializedAsync(ct);

            Report(output, "SoundCloud: получение метаданных трека...");
            Track track = await _client.Tracks.GetAsync(url, ct);

            if (track == null)
                throw new InvalidOperationException("SoundCloud не вернул метаданные трека.");

            LastTitle = string.IsNullOrWhiteSpace(track.Title) ? null : track.Title.Trim();

            return await DownloadTrackAsync(
                track, imageUrl: null, number: 0, progress: progress, output: output, ct: ct);
        }

        /// <summary>
        /// Скачивает один уже разрешённый трек, конвертирует (если нужно) и пишет теги.
        /// </summary>
        /// <param name="imageUrl">Обложка плейлиста, если у трека своей нет.</param>
        /// <param name="number">Номер в плейлисте (0 — не плейлист).</param>
        private async Task<DownloadedVideo> DownloadTrackAsync(
            Track track,
            string imageUrl,
            int number,
            IProgress<DownloadProgress> progress,
            IProgress<string> output,
            CancellationToken ct)
        {
            string title = string.IsNullOrWhiteSpace(track.Title) ? "SoundCloud track" : track.Title.Trim();
            LastTitle = string.IsNullOrWhiteSpace(track.Title) ? null : title;

            // Треки, полученные пачкой из плейлиста, иногда приходят без transcoding'ов —
            // тогда дозапрашиваем полный трек по его постоянной ссылке.
            if ((track.Media == null || track.Media.Transcodings == null || track.Media.Transcodings.Count == 0)
                && track.PermalinkUrl != null)
            {
                try
                {
                    Track full = await _client.Tracks.GetAsync(track.PermalinkUrl.ToString(), ct);
                    if (full != null)
                        track = full;
                }
                catch (Exception ex)
                {
                    Report(output, "Не удалось получить потоки трека «" + title + "»: " + ex.Message);
                }
            }

            string sourceExt = SourceExtension(track);
            string targetExt = TargetExtension();

            // Временный файл получает id в имени: так остатки прошлой неудачной попытки
            // не будут приняты за свежее скачивание. Готовый файл переименовываем ниже.
            string sourcePath = Path.Combine(_tempDir, SafeName(title) + "_" + track.Id + sourceExt);

            Directory.CreateDirectory(_tempDir);

            Report(output, "SoundCloud: скачивание «" + title + "»...");

            // Библиотечный DownloadAsync здесь не годится: в 1.6.7 он молча выходит,
            // не создав файл, если не нашёл подходящий transcoding, и не умеет собирать
            // HLS. Поэтому ссылку разрешаем и качаем сами — с внятной причиной отказа.
            await DownloadAudioAsync(track, sourcePath, ProgressAdapter(progress), output, ct);

            if (!File.Exists(sourcePath) || new FileInfo(sourcePath).Length == 0)
            {
                throw new InvalidOperationException(
                    "SoundCloud не вернул аудиофайл: трек удалён, заблокирован по стране " +
                    "или доступен только по подписке Go+.");
            }

            // Реальный контейнер мог не совпасть с ожидаемым (HLS отдаёт поток без расширения).
            sourcePath = FixSourceExtension(sourcePath);
            sourceExt = Path.GetExtension(sourcePath);

            string filePath = sourcePath;

            // Библиотека сохраняет исходное кодирование. Если пользователь выбрал другой
            // формат — перекодируем ffmpeg'ом, иначе оставляем как есть.
            if (!string.Equals(sourceExt, targetExt, StringComparison.OrdinalIgnoreCase))
            {
                string converted = TryConvert(sourcePath, targetExt, output);

                if (!string.Equals(converted, sourcePath, StringComparison.OrdinalIgnoreCase))
                {
                    TryDelete(sourcePath);
                    filePath = converted;
                }
            }

            // Имя временного файла содержало id трека — убираем его у готового файла.
            filePath = NormalizeFileName(filePath, title);

            // Одиночный трек (number == 0) кладём в files, а не оставляем в temp:
            // иначе путь сохранения зависел бы от того, плейлист это или нет.
            // Трек из плейлиста сюда не попадает — его перенесёт DownloadPlaylistAsync.
            if (number <= 0 && !string.Equals(Path.GetDirectoryName(filePath), _filesDir,
                                               StringComparison.OrdinalIgnoreCase))
            {
                filePath = MoveToFolder(filePath, _filesDir, title);
            }

            await ApplyTagsAsync(track, filePath, imageUrl, number, output, ct);

            return new DownloadedVideo(filePath, AudioTags.ToVideoData(track));
        }

        // ------------------------------------------------------------------ плейлист

        /// <summary>
        /// Скачивает все треки плейлиста/альбома SoundCloud в отдельную папку.
        /// Лимит — <see cref="PlaylistLimits.MaxTracks"/>, обложки — первым
        /// <see cref="PlaylistLimits.MaxCoverDownloads"/> трекам.
        /// </summary>
        public async Task<DownloadedPlaylist> DownloadPlaylistAsync(
            string url,
            string filesDir,
            CancellationToken ct,
            IProgress<DownloadProgress> progress,
            IProgress<string> output)
        {
            if (string.IsNullOrWhiteSpace(filesDir))
                throw new ArgumentException("Не указана папка для файлов.", nameof(filesDir));

            await EnsureInitializedAsync(ct);

            Report(output, "SoundCloud: получение плейлиста...");
            Playlist playlist = await _client.Playlists.GetAsync(url, populateAllTracks: false, ct);
            if (playlist == null)
                throw new InvalidOperationException("SoundCloud не вернул метаданные плейлиста.");

            string title = string.IsNullOrWhiteSpace(playlist.Title) ? "Playlist" : playlist.Title.Trim();
            LastTitle = string.IsNullOrWhiteSpace(playlist.Title) ? null : title;
            string folder = CreateFolder(filesDir, title);
            string playlistCover = playlist.ArtworkUrl != null ? playlist.ArtworkUrl.ToString() : null;

            Report(output, "Плейлист: " + title);
            Report(output, "Папка: " + StorePath.ToStored(folder));

            var tracks = new List<DownloadedVideo>();
            int total = 0;
            int number = 0;
            bool coverLimitReported = false;
            int currentStatusId = 0;

            await foreach (Track track in _client.Playlists.GetTracksAsync(url, ct))
            {
                ct.ThrowIfCancellationRequested();

                if (track == null)
                    continue;

                if (total >= PlaylistLimits.MaxTracks)
                {
                    Report(output, "Достигнут лимит " + PlaylistLimits.MaxTracks + " треков — остаток пропущен.");
                    break;
                }

                total++;
                number++;

                if (number > PlaylistLimits.MaxCoverDownloads && !coverLimitReported)
                {
                    Report(output, "Обложки: вшиваю только первым " + PlaylistLimits.MaxCoverDownloads + " трекам.");
                    coverLimitReported = true;
                }

                try
                {
                    SetProgress(progress, total, title);

                    // Статус создаём до скачивания: строка сразу видна как «в процессе».
                    currentStatusId = _status != null
                        ? _status.Add(string.IsNullOrWhiteSpace(track.Title)
                            ? "Трек " + number
                            : track.Title)
                        : 0;

                    // В плейлисте трек должен попасть в папку плейлиста, а не в temp.
                    DownloadedVideo trackFile = await DownloadTrackAsync(
                        track,
                        number <= PlaylistLimits.MaxCoverDownloads ? playlistCover : null,
                        number,
                        progress,
                        output,
                        ct);

                    // Теги уже записаны во временном файле — в папку переносим готовый.
                    string moved = MoveToFolder(trackFile.FilePath, folder, track.Title);
                    tracks.Add(new DownloadedVideo(moved, trackFile.Metadata));

                    if (_status != null)
                        _status.Success(currentStatusId, track.Title);
                    currentStatusId = 0;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Report(output, "Пропущен трек «" + (track.Title ?? "?") + "»: " + ex.Message);

                    if (_status != null)
                        _status.Fail(currentStatusId, track.Title, "не скачано");
                    currentStatusId = 0;
                }
            }

            int failed = Math.Max(0, total - tracks.Count);
            if (failed > 0)
                Report(output, "Пропущено треков: " + failed);

            return new DownloadedPlaylist(folder, title, tracks, total, failed);
        }

        // --------------------------------------------------------------------- теги

        private async Task ApplyTagsAsync(
            Track track, string filePath, string fallbackCover, int number,
            IProgress<string> output, CancellationToken ct)
        {
            AudioTagData tags = AudioTags.FromSoundCloudMetadata(track);

            if (number > 0 && (!tags.Track.HasValue || tags.Track.Value == 0))
                tags.Track = (uint)number;

            string coverPath = null;
            try
            {
                string artwork = track.ArtworkUrl != null
                    ? BetterArtwork(track.ArtworkUrl.ToString())
                    : fallbackCover;

                if (!string.IsNullOrWhiteSpace(artwork))
                {
                    try
                    {
                        coverPath = await AudioTags.DownloadCoverAsync(artwork, _tempDir, ct);
                    }
                    catch (Exception ex)
                    {
                        Report(output, "Обложка не получена: " + ex.Message);
                    }
                }

                AudioTags.Apply(
                    filePath, tags, coverPath, _ffmpegPath,
                    line => Report(output, "  " + Path.GetFileName(filePath) + ": " + line));
            }
            catch (Exception ex)
            {
                Report(output, "Теги не записаны (" + Path.GetFileName(filePath) + "): " + ex.Message);
            }
            finally
            {
                if (!string.IsNullOrWhiteSpace(coverPath))
                    TryDelete(coverPath);
            }
        }

        /// <summary>SoundCloud отдаёт обложку вида ...-large.jpg; t500x500 заметно крупнее.</summary>
        private static string BetterArtwork(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
                return url;

            return url.Replace("-large.", "-t500x500.");
        }

        // ---------------------------------------------------------------- конвертация

        /// <summary>
        /// Проверяет первые байты файла и, если контейнер не совпадает с расширением,
        /// переименовывает файл. HLS-поток SoundCloud может прийти без явного контейнера.
        /// </summary>
        private static string FixSourceExtension(string path)
        {
            string actual = SniffExtension(path);
            string current = Path.GetExtension(path);

            if (string.IsNullOrEmpty(actual) ||
                string.Equals(actual, current, StringComparison.OrdinalIgnoreCase))
                return path;

            string renamed = Path.ChangeExtension(path, actual.TrimStart('.'));
            try
            {
                File.Move(path, renamed);
                return renamed;
            }
            catch
            {
                return path;
            }
        }

        /// <summary>Определяет контейнер аудио по сигнатуре файла. null — не распознан.</summary>
        private static string SniffExtension(string path)
        {
            try
            {
                byte[] head = new byte[12];
                using (var stream = File.OpenRead(path))
                {
                    int read = stream.Read(head, 0, head.Length);
                    if (read < 4)
                        return null;
                }

                // MP3: ID3-тег или кадр 0xFF 0xEx/0xFx.
                if (head[0] == 'I' && head[1] == 'D' && head[2] == '3')
                    return ".mp3";
                if (head[0] == 0xFF && (head[1] & 0xE0) == 0xE0)
                    return ".mp3";

                // MP4/M4A: ....ftyp
                if (head[4] == 'f' && head[5] == 't' && head[6] == 'y' && head[7] == 'p')
                    return ".m4a";

                // Ogg/Opus: OggS
                if (head[0] == 'O' && head[1] == 'g' && head[2] == 'g' && head[3] == 'S')
                    return ".ogg";

                // FLAC: fLaC
                if (head[0] == 'f' && head[1] == 'L' && head[2] == 'a' && head[3] == 'C')
                    return ".flac";

                // WAV: RIFF....WAVE
                if (head[0] == 'R' && head[1] == 'I' && head[2] == 'F' && head[3] == 'F'
                    && head[8] == 'W' && head[9] == 'A' && head[10] == 'V' && head[11] == 'E')
                    return ".wav";
            }
            catch
            {
                // Не смогли прочитать — оставляем как есть.
            }

            return null;
        }

        /// <summary>Расширение исходного аудио по выбранному библиотекой transcoding.</summary>
        private static string SourceExtension(Track track)
        {
            // Расширение должно совпадать с тем потоком, который реально выберет
            // SelectTranscoding, иначе конвертация пойдёт по неверному пути.
            Transcoding best = SelectTranscoding(track);
            if (best == null)
                return ".mp3";

            string mime = best.Format != null ? best.Format.MimeType : null;
            if (string.IsNullOrWhiteSpace(mime))
                return ".mp3";

            if (mime.Contains("audio/mp4") || mime.Contains("audio/aac"))
                return ".m4a";
            if (mime.Contains("ogg") || mime.Contains("opus"))
                return ".ogg";
            return ".mp3";
        }

        /// <summary>Расширение, которое должен получить итоговый файл.</summary>
        private string TargetExtension()
        {
            switch (_format)
            {
                case AudioConversionFormat.M4a: return ".m4a";
                case AudioConversionFormat.Wav: return ".wav";
                case AudioConversionFormat.Flac: return ".flac";
                case AudioConversionFormat.Opus: return ".opus";
                case AudioConversionFormat.Vorbis: return ".ogg";
                case AudioConversionFormat.Aac: return ".aac";
                default: return ".mp3";
            }
        }

        /// <summary>
        /// Перекодирует файл в нужный формат через ffmpeg.
        /// Если ffmpeg нет или он упал — возвращает исходный путь (файл не теряется).
        /// </summary>
        private string TryConvert(string sourcePath, string targetExt, IProgress<string> output)
        {
            if (string.IsNullOrWhiteSpace(_ffmpegPath) || !File.Exists(_ffmpegPath))
            {
                Report(output, "ffmpeg не найден — сохраняю исходный формат SoundCloud (" +
                                Path.GetExtension(sourcePath) + ").");
                return sourcePath;
            }

            string target = Path.ChangeExtension(sourcePath, targetExt.TrimStart('.'));

            // ffmpeg не умеет писать в тот же файл, из которого читает: такой вызов
            // затёр бы исходник. Совпадающие расширения отсекаются ещё у вызывающего.
            if (string.Equals(
                    Path.GetFullPath(target),
                    Path.GetFullPath(sourcePath),
                    StringComparison.OrdinalIgnoreCase))
                return sourcePath;

            string codec;
            switch (targetExt.ToLowerInvariant())
            {
                case ".mp3": codec = "-codec:a libmp3lame -q:a 2"; break;
                case ".m4a": codec = "-codec:a aac -b:a 256k"; break;
                case ".aac": codec = "-codec:a aac -b:a 256k"; break;
                case ".opus": codec = "-codec:a libopus -b:a 160k"; break;
                case ".ogg": codec = "-codec:a libvorbis -q:a 5"; break;
                case ".flac": codec = "-codec:a flac"; break;
                case ".wav": codec = "-codec:a pcm_s16le"; break;
                default: return sourcePath;
            }

            var psi = new ProcessStartInfo
            {
                FileName = _ffmpegPath,
                Arguments = string.Format(
                    "-hide_banner -loglevel error -y -i \"{0}\" -vn {1} \"{2}\"",
                    sourcePath, codec, target),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };

            try
            {
                using (var proc = Process.Start(psi))
                {
                    string error = proc.StandardError.ReadToEnd();
                    proc.WaitForExit(120000);

                    if (proc.ExitCode == 0 && File.Exists(target) && new FileInfo(target).Length > 0)
                    {
                        Report(output, "Конвертировано в " + targetExt + ".");
                        return target;
                    }

                    Report(output, "ffmpeg не смог конвертировать: " + FirstLine(error));
                }
            }
            catch (Exception ex)
            {
                Report(output, "Ошибка конвертации: " + ex.Message);
            }

            TryDelete(target);
            return sourcePath;
        }

        // ----------------------------------------------------------------- служебное

        /// <summary>
        /// Разрешает ссылку на поток и скачивает его.
        /// Библиотека 1.6.7 умеет только progressive-потоки с mime audio/mp4 и audio/mpeg,
        /// а на HLS (.m3u8) выходит из <c>DownloadAsync</c>, не создав файл, — поэтому
        /// разрешение и загрузку делаем сами.
        /// </summary>
        private async Task DownloadAudioAsync(
            Track track,
            string destinationPath,
            IProgress<double> progress,
            IProgress<string> output,
            CancellationToken ct)
        {
            if (string.Equals(track.Policy, "block", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    "Трек заблокирован правообладателем и недоступен для скачивания.");

            Transcoding transcoding = SelectTranscoding(track);
            if (transcoding == null || transcoding.Url == null)
            {
                throw new InvalidOperationException(
                    "У трека нет доступных аудиопотоков (возможно, он доступен только " +
                    "по подписке SoundCloud Go+).");
            }

            // Прямой URL выдаётся отдельным запросом к api-v2 и живёт ограниченное время.
            string streamUrl = await ResolveStreamUrlAsync(transcoding.Url, ct);
            if (string.IsNullOrWhiteSpace(streamUrl))
                throw new InvalidOperationException("SoundCloud не выдал ссылку на аудиопоток.");

            if (streamUrl.IndexOf(".m3u8", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                await DownloadHlsAsync(streamUrl, destinationPath, progress, output, ct);
                return;
            }

            await DownloadFileAsync(streamUrl, destinationPath, progress, ct);
        }

        /// <summary>
        /// Выбирает лучший поток: сначала progressive (обычный файл), затем HLS.
        /// Внутри каждой группы — по качеству hq → sq → остальное.
        /// </summary>
        private static Transcoding SelectTranscoding(Track track)
        {
            var all = track.Media != null ? track.Media.Transcodings : null;
            if (all == null || all.Count == 0)
                return null;

            IEnumerable<Transcoding> usable = all.Where(t => t != null && t.Url != null);
            if (!usable.Any())
                return null;

            return usable
                .OrderBy(t => IsProgressive(t) ? 0 : 1)
                .ThenBy(t => QualityRank(t))
                .FirstOrDefault();
        }

        private static bool IsProgressive(Transcoding t) =>
            t.Format != null &&
            string.Equals(t.Format.Protocol, "progressive", StringComparison.OrdinalIgnoreCase);

        private static int QualityRank(Transcoding t)
        {
            string q = t.Quality != null ? t.Quality.ToLowerInvariant() : null;
            if (q == "hq") return 0;
            if (q == "sq") return 1;
            if (q == "lq") return 2;
            return 3;
        }

        /// <summary>Меняет разрешающий URL transcoding'а на прямой адрес потока.</summary>
        private async Task<string> ResolveStreamUrlAsync(Uri transcodingUrl, CancellationToken ct)
        {
            string url = transcodingUrl.ToString();
            if (url.IndexOf("client_id=", StringComparison.OrdinalIgnoreCase) < 0 &&
                !string.IsNullOrEmpty(_client.ClientId))
            {
                url += (url.IndexOf('?') >= 0 ? "&" : "?") +
                       "client_id=" + Uri.EscapeDataString(_client.ClientId);
            }

            string json = await GetStringAsync(url, ct);
            if (string.IsNullOrWhiteSpace(json))
                return null;

            using (var document = System.Text.Json.JsonDocument.Parse(json))
            {
                if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
                    return null;

                System.Text.Json.JsonElement element;
                if (!document.RootElement.TryGetProperty("url", out element))
                    return null;

                return element.ValueKind == System.Text.Json.JsonValueKind.String
                    ? element.GetString()
                    : null;
            }
        }

        /// <summary>Обычная загрузка одним запросом (progressive).</summary>
        private async Task DownloadFileAsync(
            string url,
            string destinationPath,
            IProgress<double> progress,
            CancellationToken ct)
        {
            using (var response = await SendAsync(url, ct))
            {
                response.EnsureSuccessStatusCode();

                long total = response.Content.Headers.ContentLength.HasValue
                    ? response.Content.Headers.ContentLength.Value
                    : 0;

                using (var source = await response.Content.ReadAsStreamAsync())
                using (var destination = File.Create(destinationPath))
                {
                    await CopyAsync(source, destination, total, progress, ct);
                }
            }
        }

        /// <summary>
        /// Собирает HLS-поток в один файл: сегменты mp4/ts просто склеиваются,
        /// для fMP4 первым идёт init-сегмент из #EXT-X-MAP.
        /// </summary>
        private async Task DownloadHlsAsync(
            string playlistUrl,
            string destinationPath,
            IProgress<double> progress,
            IProgress<string> output,
            CancellationToken ct)
        {
            var segments = new List<Uri>();
            Uri current = new Uri(playlistUrl);

            // Мастер-плейлист может ссылаться на дочерний — проходим до 3 уровней.
            for (int depth = 0; depth < 3; depth++)
            {
                using (var response = await SendAsync(current.ToString(), ct))
                {
                    response.EnsureSuccessStatusCode();
                    string body = await response.Content.ReadAsStringAsync();

                    if (body.IndexOf("#EXTM3U", StringComparison.Ordinal) < 0)
                        throw new InvalidOperationException("SoundCloud вернул некорректный HLS-плейлист.");

                    segments.Clear();
                    Uri variant = null;

                    foreach (string rawLine in body.Split('\n'))
                    {
                        string line = rawLine.Trim();
                        if (line.Length == 0)
                            continue;

                        // Зашифрованные сегменты собрать нельзя.
                        if (line.StartsWith("#EXT-X-KEY:", StringComparison.Ordinal) &&
                            line.IndexOf("METHOD=NONE", StringComparison.OrdinalIgnoreCase) < 0)
                        {
                            throw new InvalidOperationException(
                                "Поток SoundCloud зашифрован — скачивание невозможно.");
                        }

                        if (line.StartsWith("#EXT-X-MAP:", StringComparison.Ordinal))
                        {
                            Uri mapUrl = ExtractQuotedUri(line, current);
                            if (mapUrl != null)
                                segments.Add(mapUrl); // init-сегмент fMP4 идёт первым
                            continue;
                        }

                        if (line[0] == '#')
                            continue;

                        Uri absolute;
                        if (!Uri.TryCreate(current, line, out absolute))
                            continue;

                        // Мастер-плейлист перечисляет варианты качества, а не сегменты.
                        if (line.IndexOf(".m3u8", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            if (variant == null)
                                variant = absolute;
                            continue;
                        }

                        segments.Add(absolute);
                    }

                    if (variant != null)
                    {
                        current = variant;
                        continue;
                    }

                    break;
                }
            }

            if (segments.Count == 0)
                throw new InvalidOperationException("HLS-плейлист SoundCloud не содержит сегментов.");

            Report(output, "SoundCloud: сборка HLS из " + segments.Count + " фрагментов...");

            using (var destination = File.Create(destinationPath))
            {
                for (int i = 0; i < segments.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();

                    using (var response = await SendAsync(segments[i].ToString(), ct))
                    {
                        response.EnsureSuccessStatusCode();
                        using (var stream = await response.Content.ReadAsStreamAsync())
                            await stream.CopyToAsync(destination, 81920, ct);
                    }

                    if (progress != null)
                        progress.Report((i + 1.0) / segments.Count);
                }
            }
        }

        /// <summary>Достаёт URI="..." из строки плейлиста (#EXT-X-MAP, #EXT-X-KEY).</summary>
        private static Uri ExtractQuotedUri(string line, Uri baseUri)
        {
            int start = line.IndexOf("URI=\"", StringComparison.Ordinal);
            if (start < 0)
                return null;

            start += 5;
            int end = line.IndexOf('"', start);
            if (end < 0)
                return null;

            Uri result;
            return Uri.TryCreate(baseUri, line.Substring(start, end - start), out result)
                ? result
                : null;
        }

        private static async Task CopyAsync(
            Stream source,
            Stream destination,
            long totalLength,
            IProgress<double> progress,
            CancellationToken ct)
        {
            var buffer = new byte[81920];
            long read = 0;

            while (true)
            {
                int count = await source.ReadAsync(buffer, 0, buffer.Length, ct);
                if (count <= 0)
                    break;

                await destination.WriteAsync(buffer, 0, count, ct);
                read += count;

                if (progress != null && totalLength > 0)
                    progress.Report(Math.Min(1.0, (double)read / totalLength));
            }

            if (progress != null)
                progress.Report(1);
        }

        // ------------------------------------------------------------------- HTTP

        private static HttpClient _http;

        /// <summary>
        /// Свой HttpClient: у библиотечного нет таймаута на скачивание большого файла,
        /// а нам нужен ещё и User-Agent, иначе SoundCloud отдаёт 403.
        /// </summary>
        private static HttpClient Http
        {
            get
            {
                if (_http == null)
                {
                    var handler = new HttpClientHandler
                    {
                        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
                    };

                    var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(10) };
                    client.DefaultRequestHeaders.TryAddWithoutValidation(
                        "User-Agent",
                        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
                        "(KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
                    client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "*/*");
                    _http = client;
                }

                return _http;
            }
        }

        private static async Task<HttpResponseMessage> SendAsync(string url, CancellationToken ct)
        {
            return await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        }

        private static async Task<string> GetStringAsync(string url, CancellationToken ct)
        {
            using (var response = await SendAsync(url, ct))
            {
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadAsStringAsync();
            }
        }

        /// <summary>
        /// Библиотека сообщает долю 0..1, а UI ждёт <see cref="DownloadProgress"/>.
        /// Пока размер неизвестен (HLS), доля может быть NaN — такие значения отбрасываем.
        /// </summary>
        private static IProgress<double> ProgressAdapter(IProgress<DownloadProgress> progress)
        {
            if (progress == null)
                return null;

            return new Progress<double>(fraction =>
            {
                // NaN/Infinity бывают, когда Content-Length неизвестен.
                if (double.IsNaN(fraction) || double.IsInfinity(fraction))
                    return;

                double value = Math.Max(0, Math.Min(1, fraction));
                progress.Report(new DownloadProgress(
                    DownloadState.Downloading,
                    (float)value,
                    null,
                    null,
                    null,
                    0,
                    null));
            });
        }

        private static void SetProgress(
            IProgress<DownloadProgress> progress, int index, string title)
        {
            if (progress == null)
                return;

            progress.Report(new DownloadProgress(
                DownloadState.Downloading, 0f, null, null, null, index, title));
        }

        /// <summary>Переносит готовый файл в папку плейлиста, не затирая существующие.</summary>
        private static string MoveToFolder(string filePath, string folder, string desiredName)
        {
            Directory.CreateDirectory(folder);

            string name = SafeName(desiredName);
            if (string.IsNullOrWhiteSpace(name))
                name = Path.GetFileNameWithoutExtension(filePath);

            string ext = Path.GetExtension(filePath);
            string target = Path.Combine(folder, name + ext);

            int n = 1;
            while (File.Exists(target))
            {
                target = Path.Combine(folder, string.Format("{0} ({1}){2}", name, n, ext));
                n++;
            }

            try
            {
                File.Move(filePath, target);
            }
            catch (IOException)
            {
                // Разные диски (temp и files могут оказаться на разных томах) — копируем.
                File.Copy(filePath, target, false);
                TryDelete(filePath);
            }

            return target;
        }

        /// <summary>Создаёт папку плейлиста, не затирая уже существующую.</summary>
        private static string CreateFolder(string filesDir, string title)
        {
            Directory.CreateDirectory(filesDir);

            string safe = SafeName(title);
            if (string.IsNullOrWhiteSpace(safe))
                safe = "SoundCloud";

            string folder = Path.Combine(filesDir, safe);
            int n = 2;
            while (Directory.Exists(folder) && Directory.GetFileSystemEntries(folder).Length > 0)
            {
                folder = Path.Combine(filesDir, safe + " (" + n + ")");
                n++;
            }

            Directory.CreateDirectory(folder);
            return folder;
        }

        /// <summary>
        /// Переименовывает готовый файл в «название трека», убирая служебный id из имени.
        /// Если файла с таким именем в папке ещё нет — используем его, иначе добавляем
        /// номер «(1)», «(2)»: перезаписывать чужие файлы нельзя.
        /// </summary>
        private static string NormalizeFileName(string path, string title)
        {
            string clean = SafeName(title);
            if (string.IsNullOrWhiteSpace(clean))
                return path;

            string ext = Path.GetExtension(path);
            string folder = Path.GetDirectoryName(path);
            string target = Path.Combine(folder ?? string.Empty, clean + ext);

            if (string.Equals(target, path, StringComparison.OrdinalIgnoreCase))
                return path;

            int n = 1;
            while (File.Exists(target))
            {
                target = Path.Combine(folder ?? string.Empty,
                    string.Format("{0} ({1}){2}", clean, n, ext));
                n++;
            }

            try
            {
                File.Move(path, target);
                return target;
            }
            catch
            {
                // Переименовать не удалось — оставляем как есть, имя не критично.
                return path;
            }
        }

        private static string SafeName(string name)
        {
            return DownloadedVideo.SanitizeFileName(name ?? string.Empty);
        }

        private static string FirstLine(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return "(пусто)";

            int nl = text.IndexOfAny(new[] { '\r', '\n' });
            return (nl > 0 ? text.Substring(0, nl) : text).Trim();
        }

        private static void TryDelete(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;

            try { File.Delete(path); } catch { }
        }

        private void Report(IProgress<string> output, string message)
        {
            if (string.IsNullOrWhiteSpace(message))
                return;

            if (output != null)
            {
                output.Report(message);
                return;
            }

            // Без IProgress<string> сообщения уходят в общий лог окна.
            if (_log != null)
                _log(message);
        }
    }
}
