using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using YoutubeDLSharp.Metadata;

// Псевдоним: SoundCloud-трек не должен путаться с другими типами Track.
using SoundCloudTrack = SoundCloudExplode.Tracks.Track;

// Псевдонимы: TagLib.File конфликтует с System.IO.File
using TagLibFile = TagLib.File;
using TagLibIPicture = TagLib.IPicture;
using TagLibPicture = TagLib.Picture;
using TagLibPictureType = TagLib.PictureType;

namespace musdownl
{
    /// <summary>
    /// Теги трека как обычные данные: только поля, которые реально пишутся в файл.
    /// Объект сериализуется в JSON и может передаваться между файлами/модулями,
    /// не таща за собой <see cref="VideoData"/> целиком.
    /// </summary>
    public sealed class AudioTagData
    {
        [JsonProperty("title")]
        public string Title { get; set; }

        [JsonProperty("artist")]
        public string Artist { get; set; }

        [JsonProperty("albumArtist")]
        public string AlbumArtist { get; set; }

        [JsonProperty("album")]
        public string Album { get; set; }

        [JsonProperty("composer")]
        public string Composer { get; set; }

        [JsonProperty("genres")]
        public List<string> Genres { get; set; }

        [JsonProperty("track")]
        public uint? Track { get; set; }

        [JsonProperty("disc")]
        public uint? Disc { get; set; }

        [JsonProperty("year")]
        public uint? Year { get; set; }

        [JsonProperty("comment")]
        public string Comment { get; set; }

        [JsonProperty("copyright")]
        public string Copyright { get; set; }

        [JsonProperty("grouping")]
        public string Grouping { get; set; }

        public AudioTagData()
        {
            Genres = new List<string>();
        }

        [JsonIgnore]
        public bool IsEmpty
        {
            get
            {
                return string.IsNullOrWhiteSpace(Title)
                    && string.IsNullOrWhiteSpace(Artist)
                    && string.IsNullOrWhiteSpace(AlbumArtist)
                    && string.IsNullOrWhiteSpace(Album)
                    && string.IsNullOrWhiteSpace(Composer)
                    && string.IsNullOrWhiteSpace(Comment)
                    && string.IsNullOrWhiteSpace(Copyright)
                    && string.IsNullOrWhiteSpace(Grouping)
                    && (Genres == null || Genres.Count == 0)
                    && !Track.HasValue
                    && !Disc.HasValue
                    && !Year.HasValue;
            }
        }
    }

    /// <summary>
    /// Вся работа с метаданными аудиофайлов:
    /// сборка тегов из ответа yt-dlp, (де)сериализация в JSON и запись через TagLib#.
    /// </summary>
    public static class AudioTags
    {
        private const int MaxCommentLength = 4000;

        // ------------------------------------------------------------ сборка данных

        /// <summary>
        /// Достаёт из метаданных yt-dlp всё, что можно записать в теги по прямому назначению.
        /// Возвращает объект с данными — его можно сохранить в JSON и передать дальше.
        /// </summary>
        public static AudioTagData FromMetadata(VideoData metadata, string fallbackTitle = null)
        {
            var data = new AudioTagData();
            if (metadata == null)
            {
                data.Title = fallbackTitle;
                return data;
            }

            data.Title = FirstNonEmpty(metadata.Track, metadata.Title, fallbackTitle);

            // Автор: у YouTube это канал/загрузивший. У каналов-«тем» YouTube
            // приписывает к имени « - Topic» — это служебный хвост, а не артист.
            data.Artist = StripTopicSuffix(FirstNonEmpty(metadata.Artist, metadata.Uploader,
                                                         metadata.Channel, metadata.Creator));

            data.AlbumArtist = StripTopicSuffix(FirstNonEmpty(metadata.AlbumArtist, metadata.Channel));
            data.Album = metadata.Album;
            data.Composer = metadata.Composer;
            data.Grouping = StripTopicSuffix(FirstNonEmpty(metadata.Channel, metadata.Uploader));
            data.Copyright = metadata.License;

            if (!string.IsNullOrWhiteSpace(metadata.Genre))
            {
                data.Genres = metadata.Genre
                    .Split(new[] { ',', ';', '/' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(g => g.Trim())
                    .Where(g => g.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            else if (metadata.Categories != null && metadata.Categories.Length > 0)
            {
                data.Genres = metadata.Categories
                    .Where(c => !string.IsNullOrWhiteSpace(c))
                    .Select(c => c.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            if (metadata.TrackNumber.HasValue && metadata.TrackNumber.Value > 0)
                data.Track = (uint)metadata.TrackNumber.Value;

            if (metadata.DiscNumber.HasValue && metadata.DiscNumber.Value > 0)
                data.Disc = (uint)metadata.DiscNumber.Value;

            uint year = ResolveYear(metadata);
            if (year != 0)
                data.Year = year;

            if (!string.IsNullOrWhiteSpace(metadata.Description))
            {
                string comment = metadata.Description.Trim();
                if (comment.Length > MaxCommentLength)
                    comment = comment.Substring(0, MaxCommentLength);
                data.Comment = comment;
            }

            return data;
        }

        /// <summary>
        /// Достаёт теги из метаданных SoundCloud (SoundCloudExplode).
        /// Прямых аналогов полей yt-dlp здесь меньше: автор — пользователь трека,
        /// альбом — название плейлиста/альбома, если трек взят из него.
        /// </summary>
        public static AudioTagData FromSoundCloudMetadata(SoundCloudTrack track, string fallbackTitle = null)
        {
            var data = new AudioTagData();
            if (track == null)
            {
                data.Title = fallbackTitle;
                return data;
            }

            data.Title = FirstNonEmpty(track.Title, fallbackTitle);

            // В SoundCloud «артист» — это владелец трека; publisher_metadata.artist
            // заполнен только у релизов лейблов, поэтому он в приоритете.
            string publisherArtist = track.PublisherMetadata != null
                ? track.PublisherMetadata.Artist
                : null;

            string userName = track.User != null
                ? FirstNonEmpty(track.User.Username, track.User.FullName)
                : null;

            data.Artist = StripTopicSuffix(FirstNonEmpty(publisherArtist, userName));
            data.AlbumArtist = StripTopicSuffix(FirstNonEmpty(publisherArtist, userName));
            data.Album = FirstNonEmpty(track.PlaylistName);
            data.Grouping = StripTopicSuffix(userName);
            data.Copyright = track.License;

            // tag_list — жанры/теги через пробел в кавычках или через запятую.
            var genres = new List<string>();
            AddGenres(genres, track.Genre);
            AddGenres(genres, track.TagList);
            if (genres.Count > 0)
                data.Genres = genres;

            uint year = ParseYear(ReleaseDateText(track.ReleaseDate));
            if (year == 0 && track.CreatedAt.Year > 1)
                year = (uint)track.CreatedAt.Year;
            if (year != 0)
                data.Year = year;

            if (!string.IsNullOrWhiteSpace(track.Description))
            {
                string comment = track.Description.Trim();
                if (comment.Length > MaxCommentLength)
                    comment = comment.Substring(0, MaxCommentLength);
                data.Comment = comment;
            }

            return data;
        }

        /// <summary>Разбирает строку тегов SoundCloud (жанр или tag_list) в список.</summary>
        private static void AddGenres(List<string> target, string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return;

            string[] parts = value.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries);

            // tag_list приходит строкой вида "\"tag one\" tagtwo": кавычки и пробелы — разделители.
            foreach (string part in parts)
            {
                string[] words = part.Split(new[] { '"' }, StringSplitOptions.RemoveEmptyEntries);
                foreach (string word in words)
                {
                    string genre = word.Trim();
                    if (genre.Length == 0 || genre.Length > 60)
                        continue;
                    if (!target.Contains(genre, StringComparer.OrdinalIgnoreCase))
                        target.Add(genre);
                }
            }
        }

        /// <summary>
        /// release_date в SoundCloud приходит как object (строка или JsonElement) —
        /// аккуратно приводим к строке, не полагаясь на конкретный тип.
        /// </summary>
        private static string ReleaseDateText(object releaseDate)
        {
            if (releaseDate == null)
                return null;

            string text = releaseDate as string;
            if (!string.IsNullOrWhiteSpace(text))
                return text;

            var element = releaseDate as System.Text.Json.JsonElement?;
            if (element.HasValue && element.Value.ValueKind == System.Text.Json.JsonValueKind.String)
                return element.Value.GetString();

            return releaseDate.ToString();
        }

        /// <summary>Дата релиза трека, если её удалось разобрать. null — даты нет.</summary>
        private static DateTime? ReleaseDate(SoundCloudTrack track)
        {
            string text = ReleaseDateText(track.ReleaseDate);
            if (string.IsNullOrWhiteSpace(text))
                return null;

            DateTime parsed;
            if (DateTime.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
                                  System.Globalization.DateTimeStyles.None, out parsed))
                return parsed;

            uint year = ParseYear(text);
            if (year > 1)
                return new DateTime((int)year, 1, 1);

            return null;
        }

        /// <summary>
        /// Приводит трек SoundCloud к <see cref="VideoData"/> — общий формат результата,
        /// который уже умеет <see cref="DownloadedVideo"/> (заголовок, метаданные, теги).
        /// Заполняются только те поля, для которых есть прямой аналог.
        /// </summary>
        public static VideoData ToVideoData(SoundCloudTrack track)
        {
            if (track == null)
                return null;

            var data = new VideoData
            {
                ResultType = MetadataType.Video,
                Extractor = "soundcloud",
                ID = track.Id.ToString(),
                Title = track.Title != null ? track.Title.Trim() : null,
                Description = track.Description,
                Uploader = track.User != null ? track.User.Username : null,
                Channel = track.User != null ? FirstNonEmpty(track.User.FullName, track.User.Username) : null,
                UploaderUrl = track.User != null && track.User.PermalinkUrl != null
                    ? track.User.PermalinkUrl.ToString()
                    : null,
                WebpageUrl = track.PermalinkUrl != null ? track.PermalinkUrl.ToString() : null,
                Thumbnail = track.ArtworkUrl != null ? track.ArtworkUrl.ToString() : null,
                Genre = track.Genre,
                License = track.License,
                Album = track.PlaylistName,
                Artist = track.PublisherMetadata != null ? track.PublisherMetadata.Artist : null,
                UploadDate = ReleaseDate(track) ?? (track.CreatedAt.Year > 1 ? track.CreatedAt.LocalDateTime : (DateTime?)null),
                Duration = track.Duration
            };

            if (!string.IsNullOrWhiteSpace(track.TagList))
            {
                data.Tags = track.TagList
                    .Split(new[] { ' ', ',', ';', '"' }, StringSplitOptions.RemoveEmptyEntries)
                    .Where(t => t.Length > 0 && t.Length <= 60)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            }

            string thumbnail = track.ArtworkUrl != null ? track.ArtworkUrl.ToString() : null;
            if (!string.IsNullOrWhiteSpace(thumbnail))
            {
                data.Thumbnails = new[]
                {
                    new ThumbnailData { Url = thumbnail }
                };
            }

            return data;
        }

        // ------------------------------------------------------------------ JSON

        /// <summary>Теги в виде JSON-строки.</summary>
        public static string ToJson(AudioTagData data)
        {
            return JsonConvert.SerializeObject(data ?? new AudioTagData(), Formatting.Indented);
        }

        /// <summary>Восстанавливает теги из JSON-строки.</summary>
        public static AudioTagData FromJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
                return new AudioTagData();

            return JsonConvert.DeserializeObject<AudioTagData>(json) ?? new AudioTagData();
        }

        // ------------------------------------------------------------- запись в файл

        /// <summary>
        /// Записывает теги в аудиофайл через TagLib#.
        /// </summary>
        /// <param name="audioPath">Путь к аудиофайлу.</param>
        /// <param name="data">Данные тегов (см. <see cref="FromMetadata"/> / <see cref="FromJson"/>).</param>
        /// <param name="coverPath">Необязательный путь к картинке-обложке.</param>
        /// <param name="ffmpegPath">Необязательный путь к ffmpeg: нужен для конвертации обложки (webp и т.п.).</param>
        /// <param name="log">Необязательный приёмник диагностических сообщений.</param>
        public static void Apply(
            string audioPath,
            AudioTagData data,
            string coverPath = null,
            string ffmpegPath = null,
            Action<string> log = null)
        {
            if (string.IsNullOrWhiteSpace(audioPath))
                throw new ArgumentException("Не указан путь к аудиофайлу.", nameof(audioPath));

            if (data == null)
                data = new AudioTagData();

            // Обложка в webp не понимается частью контейнеров (M4A пишет NotAPicture),
            // а WAV/FLAC требуют осмысленный MIME — приводим к JPEG заранее.
            string preparedCover = PrepareCover(coverPath, ffmpegPath, log);

            try
            {
                using (TagLibFile file = TagLibFile.Create(audioPath))
                {
                    TagLib.Tag tag = SelectTag(file, audioPath, log);
                    if (tag == null)
                    {
                        if (log != null)
                            log("Формат не поддерживает теги: " + Path.GetExtension(audioPath));
                        return;
                    }

                    tag.Title = !string.IsNullOrWhiteSpace(data.Title)
                        ? data.Title
                        : Path.GetFileNameWithoutExtension(audioPath);

                    // Чистим ещё раз на входе: данные могли прийти из JSON или от
                    // вызывающего кода, минуя FromMetadata/FromSoundCloudMetadata.
                    string artist = StripTopicSuffix(data.Artist);
                    string albumArtist = StripTopicSuffix(data.AlbumArtist);
                    string grouping = StripTopicSuffix(data.Grouping);

                    if (!string.IsNullOrWhiteSpace(artist))
                        tag.Performers = new[] { artist };

                    if (!string.IsNullOrWhiteSpace(albumArtist))
                        tag.AlbumArtists = new[] { albumArtist };

                    if (!string.IsNullOrWhiteSpace(data.Album))
                        tag.Album = data.Album;

                    if (!string.IsNullOrWhiteSpace(data.Composer))
                        tag.Composers = new[] { data.Composer };

                    if (!string.IsNullOrWhiteSpace(data.Copyright))
                        tag.Copyright = data.Copyright;

                    if (!string.IsNullOrWhiteSpace(grouping))
                        tag.Grouping = grouping;

                    if (data.Track.HasValue && data.Track.Value > 0)
                        tag.Track = data.Track.Value;

                    if (data.Disc.HasValue && data.Disc.Value > 0)
                        tag.Disc = data.Disc.Value;

                    if (data.Year.HasValue && data.Year.Value != 0)
                        tag.Year = data.Year.Value;

                    if (data.Genres != null && data.Genres.Count > 0)
                        tag.Genres = data.Genres.Where(g => !string.IsNullOrWhiteSpace(g)).ToArray();

                    if (!string.IsNullOrWhiteSpace(data.Comment))
                        tag.Comment = data.Comment;

                    if (!string.IsNullOrWhiteSpace(preparedCover) && File.Exists(preparedCover))
                    {
                        var picture = new TagLibPicture(preparedCover)
                        {
                            Type = TagLibPictureType.FrontCover,
                            MimeType = GuessImageMime(preparedCover),
                            Description = "Cover"
                        };

                        tag.Pictures = new TagLibIPicture[] { picture };
                    }

                    file.Save();

                    Verify(audioPath, data, log);
                }
            }
            finally
            {
                // Удаляем только временную копию, оригинальную обложку не трогаем.
                if (preparedCover != null && !string.Equals(preparedCover, coverPath, StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(preparedCover); } catch { }
                }
            }
        }

        /// <summary>
        /// Выбирает тег, в который реально пойдёт запись.
        /// Для WAV (RIFF) TagLib даёт несколько тегов: ID3v2 хранит всё, RIFF INFO — только ASCII-поля,
        /// поэтому по умолчанию берём ID3v2, а если его нет — тег по умолчанию.
        /// </summary>
        private static TagLib.Tag SelectTag(TagLibFile file, string audioPath, Action<string> log)
        {
            string ext = Path.GetExtension(audioPath).ToLowerInvariant();

            if (ext == ".wav" || ext == ".wave" || ext == ".avi")
            {
                TagLib.Tag id3 = null;
                try { id3 = file.GetTag(TagLib.TagTypes.Id3v2, true); }
                catch (Exception ex) { if (log != null) log("ID3v2 для WAV недоступен: " + ex.Message); }

                if (id3 != null)
                    return id3;
            }

            return file.Tag;
        }

        /// <summary>
        /// Проверяет, что теги действительно легли в файл, и сообщает о расхождениях.
        /// Молчаливый сбой записи — главная причина «теги не записались» на WAV/FLAC.
        /// </summary>
        private static void Verify(string audioPath, AudioTagData data, Action<string> log)
        {
            if (log == null)
                return;

            try
            {
                using (TagLibFile check = TagLibFile.Create(audioPath))
                {
                    TagLib.Tag tag = check.Tag;
                    if (tag == null)
                    {
                        log("Проверка тегов: файл не отдаёт тег после записи.");
                        return;
                    }

                    var missing = new List<string>();

                    if (!string.IsNullOrWhiteSpace(data.Title) && string.IsNullOrWhiteSpace(tag.Title))
                        missing.Add("title");
                    if (!string.IsNullOrWhiteSpace(data.Artist) && tag.Performers.Length == 0)
                        missing.Add("artist");
                    if (!string.IsNullOrWhiteSpace(data.Album) && string.IsNullOrWhiteSpace(tag.Album))
                        missing.Add("album");
                    if (data.Year.HasValue && data.Year.Value != 0 && tag.Year == 0)
                        missing.Add("year");
                    if (data.Track.HasValue && data.Track.Value > 0 && tag.Track == 0)
                        missing.Add("track");

                    if (missing.Count > 0)
                        log("Проверка тегов: не сохранились поля — " + string.Join(", ", missing));
                    else
                        log("Теги записаны (" + check.TagTypesOnDisk + ").");
                }
            }
            catch (Exception ex)
            {
                log("Проверка тегов не удалась: " + ex.Message);
            }
        }

        /// <summary>
        /// Готовит обложку к встраиванию: webp и прочие форматы, которые не понимают контейнеры,
        /// конвертируются в JPEG через ffmpeg. Без ffmpeg возвращается исходный путь.
        /// </summary>
        private static string PrepareCover(string coverPath, string ffmpegPath, Action<string> log)
        {
            if (string.IsNullOrWhiteSpace(coverPath) || !File.Exists(coverPath))
                return null;

            string ext = Path.GetExtension(coverPath).ToLowerInvariant();
            bool risky = ext == ".webp" || ext == ".avif" || ext == ".heic";

            if (!risky)
                return coverPath;

            if (string.IsNullOrWhiteSpace(ffmpegPath) || !File.Exists(ffmpegPath))
            {
                if (log != null)
                    log("Обложка " + ext + " может не отобразиться: ffmpeg для конвертации не найден.");
                return coverPath;
            }

            string target = Path.Combine(
                Path.GetDirectoryName(coverPath) ?? Path.GetTempPath(),
                "cover_" + Guid.NewGuid().ToString("N") + ".jpg");

            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = ffmpegPath,
                    Arguments = "-hide_banner -loglevel error -y -i \"" + coverPath + "\" -q:v 2 \"" + target + "\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true
                };

                using (var proc = System.Diagnostics.Process.Start(psi))
                {
                    proc.StandardError.ReadToEnd();
                    proc.WaitForExit(30000);

                    if (proc.ExitCode == 0 && File.Exists(target) && new FileInfo(target).Length > 0)
                        return target;
                }

                if (log != null)
                    log("Обложку " + ext + " не удалось конвертировать в JPEG.");
            }
            catch (Exception ex)
            {
                if (log != null)
                    log("Ошибка конвертации обложки: " + ex.Message);
            }

            try { File.Delete(target); } catch { }
            return coverPath;
        }

        // --------------------------------------------------------------- обложка

        /// <summary>
        /// Скачивает картинку по ссылке во временную папку, чтобы вшить её в теги.
        /// Возвращает null, если ссылки нет или файл не похож на картинку.
        /// </summary>
        public static async Task<string> DownloadCoverAsync(
            string imageUrl,
            string tempDir,
            CancellationToken ct = default(CancellationToken))
        {
            if (string.IsNullOrWhiteSpace(imageUrl) || string.IsNullOrWhiteSpace(tempDir))
                return null;

            using (var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) })
            {
                http.DefaultRequestHeaders.UserAgent.ParseAdd(
                    "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");

                byte[] bytes;
                using (var response = await http.GetAsync(imageUrl, HttpCompletionOption.ResponseContentRead, ct))
                {
                    if (!response.IsSuccessStatusCode)
                        return null;
                    bytes = await response.Content.ReadAsByteArrayAsync();
                }

                if (bytes == null || bytes.Length < 512)
                    return null;

                // Расширение должно соответствовать реальному содержимому:
                // иначе MIME в теге не совпадёт с данными и обложка не откроется.
                string ext = GuessImageExtension(bytes);
                string path = Path.Combine(tempDir, "cover_" + Guid.NewGuid().ToString("N") + ext);

                Directory.CreateDirectory(tempDir);
                File.WriteAllBytes(path, bytes);
                return path;
            }
        }

        /// <summary>Определяет расширение картинки по первым байтам.</summary>
        private static string GuessImageExtension(byte[] bytes)
        {
            if (bytes.Length > 3 && bytes[0] == 0x89 && bytes[1] == 0x50)
                return ".png";
            if (bytes.Length > 11 && bytes[0] == 'R' && bytes[1] == 'I'
                && bytes[2] == 'F' && bytes[3] == 'F'
                && bytes[8] == 'W' && bytes[9] == 'E' && bytes[10] == 'B' && bytes[11] == 'P')
                return ".webp";
            if (bytes.Length > 2 && bytes[0] == 0xFF && bytes[1] == 0xD8)
                return ".jpg";
            if (bytes.Length > 5 && bytes[0] == 'G' && bytes[1] == 'I' && bytes[2] == 'F')
                return ".gif";
            return ".jpg";
        }

        // ----------------------------------------------------------------- служебное

        /// <summary>Год выпуска: сначала ReleaseYear, потом даты релиза и загрузки.</summary>
        private static uint ResolveYear(VideoData metadata)
        {
            uint year = ParseYear(metadata.ReleaseYear);
            if (year == 0 && metadata.ReleaseDate.HasValue)
                year = (uint)metadata.ReleaseDate.Value.Year;
            if (year == 0 && metadata.UploadDate.HasValue)
                year = (uint)metadata.UploadDate.Value.Year;
            return year;
        }

        private static string FirstNonEmpty(params string[] values)
        {
            foreach (string value in values)
            {
                if (!string.IsNullOrWhiteSpace(value))
                    return value.Trim();
            }
            return null;
        }

        /// <summary>
        /// Суффикс, который YouTube автоматически приписывает каналам-«темам»:
        /// «Исполнитель - Topic». Это служебная пометка самого YouTube, а не часть
        /// имени артиста, поэтому в теги она попадать не должна.
        /// </summary>
        private const string TopicSuffix = "- Topic";

        /// <summary>
        /// Убирает хвост «- Topic» из имени исполнителя, если он есть.
        /// Именно поэтому функция приватная: это внутренняя деталь сборки тегов,
        /// а не отдельная операция, которую нужно вызывать снаружи.
        ///
        /// Примеры: «Кино - Topic» → «Кино», «Skrillex - Topic» → «Skrillex».
        /// Строка, где «- Topic» не является хвостом, не трогается.
        /// </summary>
        private static string StripTopicSuffix(string artist)
        {
            if (string.IsNullOrWhiteSpace(artist))
                return artist;

            string value = artist.Trim();
            if (!value.EndsWith(TopicSuffix, StringComparison.OrdinalIgnoreCase))
                return value;

            string cleaned = value
                .Substring(0, value.Length - TopicSuffix.Length)
                .Trim()
                // Иногда перед суффиксом остаётся разделитель: «Кино — - Topic».
                .TrimEnd('-', '–', '—', ':', '|')
                .Trim();

            // Если от имени ничего не осталось, исходное значение полезнее пустоты.
            return cleaned.Length > 0 ? cleaned : value;
        }

        private static uint ParseYear(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return 0;

            string digits = new string(value.Where(char.IsDigit).Take(4).ToArray());
            uint year;
            return uint.TryParse(digits, out year) ? year : 0;
        }

        private static string GuessImageMime(string path)
        {
            switch (Path.GetExtension(path).ToLowerInvariant())
            {
                case ".png": return "image/png";
                case ".gif": return "image/gif";
                case ".webp": return "image/webp";
                default: return "image/jpeg";
            }
        }
    }
}

