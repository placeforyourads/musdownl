using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using YoutubeDLSharp.Metadata;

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

            // Автор: у YouTube это канал/загрузивший.
            data.Artist = FirstNonEmpty(metadata.Artist, metadata.Uploader,
                                        metadata.Channel, metadata.Creator);

            data.AlbumArtist = FirstNonEmpty(metadata.AlbumArtist, metadata.Channel);
            data.Album = metadata.Album;
            data.Composer = metadata.Composer;
            data.Grouping = FirstNonEmpty(metadata.Channel, metadata.Uploader);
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

                    if (!string.IsNullOrWhiteSpace(data.Artist))
                        tag.Performers = new[] { data.Artist };

                    if (!string.IsNullOrWhiteSpace(data.AlbumArtist))
                        tag.AlbumArtists = new[] { data.AlbumArtist };

                    if (!string.IsNullOrWhiteSpace(data.Album))
                        tag.Album = data.Album;

                    if (!string.IsNullOrWhiteSpace(data.Composer))
                        tag.Composers = new[] { data.Composer };

                    if (!string.IsNullOrWhiteSpace(data.Copyright))
                        tag.Copyright = data.Copyright;

                    if (!string.IsNullOrWhiteSpace(data.Grouping))
                        tag.Grouping = data.Grouping;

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

