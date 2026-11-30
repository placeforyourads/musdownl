using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using YoutubeDLSharp;
using YoutubeDLSharp.Metadata;
using YoutubeDLSharp.Options;

namespace musdownl
{
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            Trace("Main start");
            // yt-dlp и YouTube требуют современный TLS
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;

            // yt-dlp — это Python-приложение. Когда stdout перенаправлен, Python на русской
            // Windows печатает в ANSI (cp1251), а YoutubeDLSharp читает вывод как UTF-8:
            // путь к файлу с кириллическим именем приходит искажённым, File.Exists() его
            // не находит, и теги записать некуда. Принудительный UTF-8 в дочернем процессе
            // выравнивает кодировки. Ставим до запуска yt-dlp — переменные наследуются.
            Environment.SetEnvironmentVariable("PYTHONIOENCODING", "utf-8");
            Environment.SetEnvironmentVariable("PYTHONUTF8", "1");

            try
            {
                // Инициализация путей и показ реальной причины, если что-то не так.
                AppPaths.Initialize();
                Trace("paths: " + AppPaths.Root);

                // Библиотеки встроены в exe в Resources\Binaries.zip и распаковываются
                // в папку lib при первом запуске. Делаем это ДО любого обращения к типам
                // YoutubeDLSharp/SoundCloudExplode: иначе CLR начнёт искать эти сборки
                // раньше, чем появится загрузчик, и приложение упадёт с FileNotFoundException.
                bool libsOk = EmbeddedBinaries.EnsureLibraries(AppPaths.LibDir);
                Trace("libs: " + libsOk);

                // Запуск интерфейса вынесен в отдельный метод: в самом Main не должно быть
                // ни одного типа из внешних библиотек, иначе они понадобятся ещё до распаковки.
                RunUi();
                Trace("ui finished");
            }
            catch (Exception ex)
            {
                Trace("fatal: " + ex);
                ReportStartupFailure(ex);
            }
        }

        /// <summary>
        /// Диагностическая трассировка запуска. Пишется рядом с exe только если
        /// задана переменная окружения MUSDOWNL_TRACE=1 — в обычной работе
        /// никаких служебных файлов не появляется.
        /// </summary>
        internal static void Trace(string message)
        {
            if (Environment.GetEnvironmentVariable("MUSDOWNL_TRACE") != "1")
                return;

            try
            {
                string path = Path.Combine(
                    AppDomain.CurrentDomain.BaseDirectory, "startup-trace.log");
                File.AppendAllText(path, DateTime.Now.ToString("HH:mm:ss.fff") + "  " + message + Environment.NewLine);
            }
            catch
            {
            }
        }

        /// <summary>
        /// Запускает интерфейс. Отдельный метод с запретом встраивания: его тело —
        /// первое место, где нужны YoutubeDLSharp и остальные библиотеки, а к этому
        /// моменту они уже распакованы и загрузчик подключён.
        /// </summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void RunUi()
        {
            Trace("RunUi enter");

            // Любая необработанная ошибка должна попасть в файл, иначе WinForms
            // просто закрывает процесс без единого сообщения.
            AppDomain.CurrentDomain.UnhandledException += (s, e) =>
                WriteStartupError(e.ExceptionObject as Exception);
            Application.ThreadException += (s, e) =>
                WriteStartupError(e.Exception);

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            var form = new MainForm();
            Application.Run(form);
        }

        /// <summary>
        /// Показывает и записывает причину падения при запуске. Отдельный метод без
        /// внешних зависимостей, чтобы его можно было вызвать даже при битой распаковке.
        /// </summary>
        private static void ReportStartupFailure(Exception ex)
        {
            WriteStartupError(ex);

            try
            {
                MessageBox.Show("Не удалось запустить приложение.\n\n" + ex,
                                "Ошибка запуска",
                                MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            catch
            {
                // Даже MessageBox может быть недоступен — тогда просто выходим.
            }
        }

        /// <summary>Пишет сведения об ошибке рядом с exe — без окна и без QUIET-режима.</summary>
        private static void WriteStartupError(Exception ex)
        {
            if (ex == null)
                return;

            try
            {
                string root = AppPaths.Root ?? AppDomain.CurrentDomain.BaseDirectory;
                string logPath = Path.Combine(root, "startup-error.log");
                File.AppendAllText(logPath, DateTime.Now + Environment.NewLine + ex + Environment.NewLine + Environment.NewLine);
            }
            catch
            {
                // Лог — не повод падать ещё раз.
            }
        }
    }

    /// <summary>
    /// Рабочие папки приложения. Всё держим рядом с exe: там запись разрешена всегда.
    /// Если и это недоступно — уходим в %LOCALAPPDATA%, и лишь в последнюю очередь в %TEMP%.
    /// </summary>
    internal static class AppPaths
    {
        public static string Root { get; private set; }
        public static string FilesDir { get; private set; }
        public static string BinDir { get; private set; }
        public static string TempDir { get; private set; }

        /// <summary>Сюда распаковываются управляемые библиотеки (DLL) из exe.</summary>
        public static string LibDir { get; private set; }
        public static string InitWarning { get; private set; }

        public static void Initialize()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string tempPath = Path.GetTempPath();

            var candidates = new[]
            {
                baseDir,
                string.IsNullOrWhiteSpace(localAppData) ? null : Path.Combine(localAppData, "musdownl"),
                string.IsNullOrWhiteSpace(tempPath) ? null : Path.Combine(tempPath, "musdownl")
            };

            foreach (string candidate in candidates)
            {
                if (string.IsNullOrWhiteSpace(candidate))
                    continue;

                if (!IsWritable(candidate, out string error))
                {
                    InitWarning = (InitWarning ?? string.Empty)
                        + "Нет доступа на запись: " + candidate + " (" + error + ")" + Environment.NewLine;
                    continue;
                }

                Root = candidate;
                break;
            }

            if (Root == null)
            {
                // Совсем плохо: остаёмся на каталоге приложения, ошибки покажем в логе окна.
                Root = baseDir;
                InitWarning = (InitWarning ?? string.Empty)
                    + "Не найдено ни одной папки с правом записи. Используется " + baseDir + Environment.NewLine;
            }

            FilesDir = Path.Combine(Root, "files");
            BinDir = Path.Combine(Root, "bin");
            TempDir = Path.Combine(Root, "temp");
            LibDir = Path.Combine(Root, "lib");

            foreach (string dir in new[] { FilesDir, BinDir, TempDir, LibDir })
            {
                try
                {
                    Directory.CreateDirectory(dir);
                }
                catch (Exception ex)
                {
                    InitWarning = (InitWarning ?? string.Empty)
                        + "Не удалось создать " + dir + ": " + ex.Message + Environment.NewLine;
                }
            }

            // Ключевой момент: yt-dlp и ffmpeg наследуют TMP/TEMP от нашего процесса.
            // Подменяем их на нашу папку, иначе они лезут в системный %TEMP% и падают.
            TrySetEnvironment("TMP", TempDir);
            TrySetEnvironment("TEMP", TempDir);
            TrySetEnvironment("TMPDIR", TempDir);
        }

        private static void TrySetEnvironment(string name, string value)
        {
            try
            {
                Environment.SetEnvironmentVariable(name, value);
            }
            catch (Exception ex)
            {
                InitWarning = (InitWarning ?? string.Empty)
                    + "Не удалось задать " + name + ": " + ex.Message + Environment.NewLine;
            }
        }

        /// <summary>Создаёт папку и реально проверяет запись/удаление файла.</summary>
        public static bool IsWritable(string directory, out string error)
        {
            error = null;

            try
            {
                Directory.CreateDirectory(directory);

                string probe = Path.Combine(directory, ".write_test_" + Guid.NewGuid().ToString("N"));
                File.WriteAllText(probe, "ok");
                File.Delete(probe);

                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }
    }

    /// <summary>
    /// Скачанный файл как объект: путь + метаданные yt-dlp.
    /// Объект можно передать дальше по коду или сохранить в \files.
    /// </summary>
    public sealed class DownloadedVideo
    {
        // Храним путь в переносимом виде (относительно корня программы),
        // а абсолютный выдаём только тем, кто реально работает с файлом.
        private string _storedFilePath;

        /// <summary>Абсолютный путь к файлу (для файловых операций).</summary>
        public string FilePath
        {
            get { return StorePath.ToAbsolute(_storedFilePath); }
            private set { _storedFilePath = StorePath.ToStored(value); }
        }

        /// <summary>
        /// Путь в переносимом виде — относительно корня программы (например,
        /// <c>files/Название.mp3</c>). Именно его пишем в лог и сохраняем наружу.
        /// </summary>
        public string RelativePath
        {
            get { return _storedFilePath; }
        }

        public VideoData Metadata { get; private set; }

        public string Title
        {
            get
            {
                if (Metadata != null && !string.IsNullOrWhiteSpace(Metadata.Title))
                    return Metadata.Title;
                return Path.GetFileNameWithoutExtension(FilePath);
            }
        }

        public bool IsAudio
        {
            get
            {
                string ext = Path.GetExtension(FilePath).ToLowerInvariant();
                return ext == ".mp3" || ext == ".m4a" || ext == ".aac" || ext == ".flac"
                    || ext == ".opus" || ext == ".ogg" || ext == ".wav" || ext == ".wma";
            }
        }

        public DownloadedVideo(string filePath, VideoData metadata)
        {
            if (string.IsNullOrWhiteSpace(filePath))
                throw new ArgumentException("Путь к скачанному файлу пуст.", nameof(filePath));

            FilePath = filePath;
            Metadata = metadata;
        }

        /// <summary>
        /// Теги, собранные из метаданных yt-dlp, в виде обычных данных.
        /// Их можно сериализовать в JSON и передать дальше по коду.
        /// </summary>
        public AudioTagData Tags
        {
            get
            {
                return AudioTags.FromMetadata(Metadata, Title);
            }
        }

        /// <summary>Теги в виде JSON-строки.</summary>
        public string TagsJson
        {
            get
            {
                return AudioTags.ToJson(Tags);
            }
        }

        /// <summary>
        /// Переносит файл в указанную папку (имя не меняется, конфликты нумеруются)
        /// и обновляет <see cref="FilePath"/>. Возвращает этот же объект.
        /// </summary>
        public DownloadedVideo MoveTo(string folder)
        {
            if (string.IsNullOrWhiteSpace(folder))
                throw new ArgumentException("Не указана папка для сохранения.", nameof(folder));

            Directory.CreateDirectory(folder);

            string targetDir = Path.GetFullPath(folder);
            string currentDir = Path.GetDirectoryName(Path.GetFullPath(FilePath));

            if (string.Equals(currentDir, targetDir, StringComparison.OrdinalIgnoreCase))
                return this;

            string target = BuildTargetPath(targetDir);

            try
            {
                File.Move(FilePath, target);
            }
            catch (IOException)
            {
                // Разные тома — перенос невозможен, копируем и удаляем исходник.
                File.Copy(FilePath, target, false);
                try { File.Delete(FilePath); } catch { }
            }

            FilePath = target;
            return this;
        }

        /// <summary>
        /// Копирует файл в указанную папку.
        /// Для аудио дополнительно прописывает теги через <see cref="AudioTags"/>.
        /// </summary>
        public string SaveTo(string folder, string coverPath = null, bool applyTags = true)
        {
            if (string.IsNullOrWhiteSpace(folder))
                throw new ArgumentException("Не указана папка для сохранения.", nameof(folder));

            Directory.CreateDirectory(folder);

            string target = BuildTargetPath(folder);
            File.Copy(FilePath, target, true);

            if (applyTags && IsAudio)
            {
                try
                {
                    AudioTags.Apply(target, Tags, coverPath);
                }
                catch (Exception ex)
                {
                    // Теги не критичны: файл уже сохранён.
                    System.Diagnostics.Debug.WriteLine("Tags: " + ex);
                }
            }

            return target;
        }

        private string BuildTargetPath(string folder)
        {
            string safeTitle = SanitizeFileName(Title);
            string ext = Path.GetExtension(FilePath);
            string candidate = Path.Combine(folder, safeTitle + ext);
            int n = 1;
            while (File.Exists(candidate))
            {
                candidate = Path.Combine(folder, string.Format("{0} ({1}){2}", safeTitle, n, ext));
                n++;
            }
            return candidate;
        }

        /// <summary>Безопасное имя файла/папки: без id в скобках и без запрещённых символов.</summary>
        public static string SanitizeFileName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return "video";

            // Убираем только последнюю группу в квадратных скобках — там id ролика.
            name = RemoveLastBracketedPart(name);

            char[] invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(name.Length);
            foreach (char c in name)
                sb.Append(invalid.Contains(c) ? '_' : c);

            string result = sb.ToString().Trim().TrimEnd('.');
            if (result.Length == 0)
                result = "video";
            if (result.Length > 120)
                result = result.Substring(0, 120).Trim();
            return result;
        }

        /// <summary>
        /// Удаляет последнюю группу вида [ ... ] (id ролика) и схлопывает лишние пробелы.
        /// Если скобок нет — возвращает строку без изменений.
        /// </summary>
        private static string RemoveLastBracketedPart(string value)
        {
            int close = value.LastIndexOf(']');
            if (close < 0)
                return value;

            int open = value.LastIndexOf('[', close);
            if (open < 0)
                return value;

            string cleaned = value.Remove(open, close - open + 1);
            cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, @"\s{2,}", " ");
            return cleaned.Trim();
        }
    }

    public sealed class MainForm : Form
    {
        // Папки берём из AppPaths: они уже проверены на запись при старте.
        private static string FilesDir { get { return AppPaths.FilesDir; } }
        private static string BinDir { get { return AppPaths.BinDir; } }
        private static string TempDir { get { return AppPaths.TempDir; } }

        private readonly TextBox _txtUrl = new TextBox();
        private readonly Button _btnDownload = new Button();
        private readonly ComboBox _cmbPlatform = new ComboBox();
        private readonly ComboBox _cmbMode = new ComboBox();
        private readonly ComboBox _cmbQuality = new ComboBox();
        private readonly ComboBox _cmbFormat = new ComboBox();
        private Label _lblQuality = new Label();
        private Label _lblFormat = new Label();
        private readonly ProgressBar _progress = new ProgressBar();
        private readonly Label _lblStatus = new Label();
        private readonly TextBox _txtLog = new TextBox();
        private readonly DownloadStatusList _statusList = new DownloadStatusList();

        private readonly YoutubeDL _ytdl = new YoutubeDL();
        private OptionSet _cacheOptions;
        private CancellationTokenSource _cts;
        private DownloadedVideo _lastVideo;

        /// <summary>
        /// Название файла, который качается сейчас: из метаданных загрузчика,
        /// из прогресса yt-dlp или из названия плейлиста. Нужно, чтобы при ошибке
        /// в списке статусов было видно название, а не заглушка «Скачивание...».
        /// </summary>
        private string _currentTitle;
        private bool _busy;

        public MainForm()
        {
            Text = "musdownl — скачивание и теги аудио/видео";
            Width = 860;
            Height = 560;
            MinimumSize = new Size(640, 420);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Segoe UI", 9F);

            BuildLayout();

            // Папки уже созданы и проверены в AppPaths.Initialize() до запуска формы.
            if (!string.IsNullOrEmpty(AppPaths.InitWarning))
                Log(AppPaths.InitWarning.TrimEnd());

            _ytdl.OutputFolder = TempDir;
            // Без [%(id)s]: id не нужен в имени файла, название всегда непустое.
            _ytdl.OutputFileTemplate = "%(title)s.%(ext)s";
            // Не RestrictFilenames: он выбрасывает вообще всё не-ASCII, и русские названия
            // превращаются в пустую строку. WindowsFilenames чистит только запрещённые
            // в Windows символы, сохраняя кириллицу и прочий Unicode.
            _ytdl.RestrictFilenames = false;
            _ytdl.OverwriteFiles = true;
            _ytdl.IgnoreDownloadErrors = false;

            // Логируем жизненный цикл формы: без этого «мгновенный выход» не отличить
            // от ошибки инициализации.
            Shown += (s, e) => Program.Trace("form shown");
            FormClosed += (s, e) => Program.Trace("form closed: " + e.CloseReason);

            // yt-dlp по умолчанию кэширует во временную папку ОС — уводим кэш к себе.
            _cacheOptions = new OptionSet
            {
                CacheDir = Path.Combine(Path.GetFullPath(Path.Combine(TempDir, "..")), "cache", "yt-dlp-cache")
            };

            Load += MainForm_Load;
            FormClosing += MainForm_FormClosing;
        }

        private void BuildLayout()
        {
            var root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 6,
                Padding = new Padding(10)
            };
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));     // URL
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));     // кнопки
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));     // прогресс
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));     // статус
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); // лог
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));     // подсказка

            // --- строка ввода ссылки ---
            var inputPanel = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 1,
                AutoSize = true,
                Margin = new Padding(0, 0, 0, 8)
            };
            inputPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            inputPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

            inputPanel.Controls.Add(new Label
            {
                Text = "Ссылка:",
                AutoSize = true,
                Anchor = AnchorStyles.Left,
                Margin = new Padding(0, 7, 8, 0)
            }, 0, 0);

            _txtUrl.Dock = DockStyle.Fill;
            _txtUrl.Margin = new Padding(0, 4, 0, 0);
            _txtUrl.AttachPlaceholder("https://www.youtube.com/watch?v=...");
            inputPanel.Controls.Add(_txtUrl, 1, 0);

            // --- кнопки и выбор режима ---
            var buttonPanel = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                AutoSize = true,
                WrapContents = true,
                Margin = new Padding(0, 0, 0, 8)
            };

            _btnDownload.Text = "Скачать видео";
            _btnDownload.AutoSize = true;
            _btnDownload.Padding = new Padding(12, 4, 12, 4);
            _btnDownload.Click += BtnDownload_Click;
            buttonPanel.Controls.Add(_btnDownload);

            // Платформа: откуда качаем.
            buttonPanel.Controls.Add(MakeCaption("Платформа:"));
            _cmbPlatform.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbPlatform.Width = 120;
            _cmbPlatform.Margin = new Padding(4, 4, 12, 0);
            _cmbPlatform.Items.AddRange(new object[] { "YouTube", "SoundCloud" });
            _cmbPlatform.SelectedIndex = 0;
            buttonPanel.Controls.Add(_cmbPlatform);

            // Режим: видео или аудио.
            buttonPanel.Controls.Add(MakeCaption("Режим:"));
            _cmbMode.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbMode.Width = 150;
            _cmbMode.Margin = new Padding(4, 4, 12, 0);
            _cmbMode.Items.AddRange(new object[] { "Видео", "Аудио" });
            _cmbMode.SelectedIndex = 0;
            _cmbMode.SelectedIndexChanged += CmbMode_SelectedIndexChanged;
            buttonPanel.Controls.Add(_cmbMode);

            // Качество видео: 1080/720/480/360.
            _lblQuality = MakeCaption("Качество:");
            buttonPanel.Controls.Add(_lblQuality);
            _cmbQuality.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbQuality.Width = 110;
            _cmbQuality.Margin = new Padding(4, 4, 12, 0);
            _cmbQuality.Items.AddRange(new object[] { "1080p", "720p", "480p", "360p" });
            _cmbQuality.SelectedIndex = 0;
            buttonPanel.Controls.Add(_cmbQuality);

            // Формат аудио: mp3/m4a/wav/flac.
            _lblFormat = MakeCaption("Формат:");
            _lblFormat.Visible = false;
            buttonPanel.Controls.Add(_lblFormat);
            _cmbFormat.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbFormat.Width = 90;
            _cmbFormat.Margin = new Padding(4, 4, 12, 0);
            _cmbFormat.Items.AddRange(new object[] { ".mp3", ".m4a", ".wav", ".flac" });
            _cmbFormat.SelectedIndex = 0;
            _cmbFormat.Visible = false;
            buttonPanel.Controls.Add(_cmbFormat);

            // --- прогресс ---
            _progress.Dock = DockStyle.Fill;
            _progress.Height = 18;
            _progress.Margin = new Padding(0, 0, 0, 6);

            // --- статус ---
            _lblStatus.Text = "Готово.";
            _lblStatus.AutoSize = true;
            _lblStatus.Margin = new Padding(0, 0, 0, 6);

            // --- лог и статусы: индикатор слева, консоль справа ---
            _txtLog.Dock = DockStyle.Fill;
            _txtLog.Multiline = true;
            _txtLog.ReadOnly = true;
            _txtLog.ScrollBars = ScrollBars.Vertical;
            _txtLog.BackColor = Color.White;
            _txtLog.Font = new Font("Consolas", 9F);
            _txtLog.Margin = new Padding(0);

            _statusList.Dock = DockStyle.Fill;
            _statusList.Margin = new Padding(0);

            // SplitContainer даёт пользователю возможность менять ширину панелей.
            var split = new SplitContainer
            {
                Dock = DockStyle.Fill,
                Orientation = Orientation.Vertical,
                // Фиксированная ширина индикатора: он узкий по своей природе.
                FixedPanel = FixedPanel.Panel1,
                SplitterWidth = 6,
                Margin = new Padding(0, 0, 0, 6)
            };

            // Панель 1 — статусы, панель 2 — лог.
            split.Panel1.Controls.Add(_statusList);
            split.Panel2.Controls.Add(_txtLog);

            // Panel1MinSize/Panel2MinSize нельзя задавать здесь: SplitContainer ещё
            // не имеет ширины (она появится при раскладке), и WinForms бросает
            // InvalidOperationException прямо в конструкторе формы. Ставим их
            // в том же отложенном обработчике, что и SplitterDistance.

            // --- подсказка ---
            var hint = new Label
            {
                AutoSize = true,
                ForeColor = Color.DimGray,
                Text = "Файлы сохраняются в " + FilesDir + " (плейлисты — в отдельную папку)",
                Margin = new Padding(0)
            };

            root.Controls.Add(inputPanel, 0, 0);
            root.Controls.Add(buttonPanel, 0, 1);
            root.Controls.Add(_progress, 0, 2);
            root.Controls.Add(_lblStatus, 0, 3);
            root.Controls.Add(split, 0, 4);
            root.Controls.Add(hint, 0, 5);

            Controls.Add(root);

            // SplitterDistance задаётся только после получения реальной ширины,
            // иначе WinForms бросает InvalidOperationException на маленькой форме.
            split.HandleCreated += (s, e) => SetSplitterDistance(split, 230);
            Load += (s, e) => SetSplitterDistance(split, 230);

            // Подписываемся в конце: обработчик платформы трогает поля режима и формата,
            // а они создаются ниже по коду.
            _cmbPlatform.SelectedIndexChanged += CmbPlatform_SelectedIndexChanged;
        }

        /// <summary>
        /// Безопасно задаёт минимальные размеры панелей и ширину панели статусов:
        /// SplitContainer нельзя настраивать до того, как контейнер получил размеры.
        /// </summary>
        private static void SetSplitterDistance(SplitContainer split, int distance)
        {
            try
            {
                if (split.Width <= 0)
                    return;

                // Сначала минимумы — они влияют на допустимый SplitterDistance.
                int panel1Min = 120;
                int panel2Min = 200;
                if (split.Width - panel1Min - split.SplitterWidth < panel2Min)
                    return;

                if (split.Panel1MinSize != panel1Min)
                    split.Panel1MinSize = panel1Min;
                if (split.Panel2MinSize != panel2Min)
                    split.Panel2MinSize = panel2Min;

                int max = split.Width - split.Panel2MinSize - split.SplitterWidth;
                if (max <= split.Panel1MinSize)
                    return;

                int value = Math.Min(Math.Max(distance, split.Panel1MinSize), max);
                if (split.SplitterDistance != value)
                    split.SplitterDistance = value;
            }
            catch (InvalidOperationException)
            {
                // Форма ещё не показана — попробуем на следующем событии.
            }
            catch (ArgumentOutOfRangeException)
            {
            }
        }

        private async void MainForm_Load(object sender, EventArgs e)
        {
            Program.Trace("Load enter");
            await EnsureBinariesAsync();
            await CheckServicesAsync();
            Program.Trace("Load done");
        }

        /// <summary>
        /// Проверяет доступность сервисов при запуске. Если что-то недоступно,
        /// показывает предупреждение: «ОК» закрывает программу, «Продолжить» —
        /// только окно. Сеть может тормозить, поэтому проверка идёт в фоне.
        /// </summary>
        private async Task CheckServicesAsync()
        {
            try
            {
                List<ServiceStatus> statuses =
                    await Task.Run(() => ServiceAvailability.CheckAllAsync(Log));

                List<ServiceStatus> unavailable = statuses
                    .Where(s => !s.Available)
                    .ToList();

                if (unavailable.Count == 0)
                    return;

                using (var dialog = new ServiceUnavailableForm(unavailable))
                {
                    // «ОК» — выйти из программы, «Продолжить» — просто закрыть окно.
                    if (dialog.ShowDialog(this) == DialogResult.OK)
                        Close();
                }
            }
            catch (Exception ex)
            {
                // Проверка доступности не должна мешать работе программы.
                Log("Проверка доступности сервисов не удалась: " + ex.Message);
            }
        }

        /// <summary>
        /// Готовит yt-dlp и ffmpeg: они встроены в exe и распаковываются в <see cref="BinDir"/>
        /// при первом запуске. Скачивание не используется.
        /// </summary>
        private async Task EnsureBinariesAsync()
        {
            string ytdlp = null;
            string ffmpeg = null;

            try
            {
                SetBusy(true, "Подготовка yt-dlp и ffmpeg...");

                // Распаковка тяжёлая (десятки мегабайт) — уводим с UI-потока.
                bool ok = await Task.Run(() => EmbeddedBinaries.EnsureBinaries(BinDir, Log));

                ytdlp = ResolveTool(Utils.YtDlpBinaryName);
                ffmpeg = ResolveTool(Utils.FfmpegBinaryName);

                // Крайний случай: ресурса нет или распаковка не удалась — пробуем докачать.
                if (!ok || ytdlp == null || ffmpeg == null)
                {
                    Log("Встроенные бинарники недоступны — пробую скачать...");
                    SetStatus("Скачивание yt-dlp и ffmpeg...");

                    await Utils.DownloadBinaries(skipExisting: true,
                                                 directoryPath: BinDir,
                                                 downloadJSRuntime: false);

                    ytdlp = ResolveTool(Utils.YtDlpBinaryName);
                    ffmpeg = ResolveTool(Utils.FfmpegBinaryName);
                }

                _ytdl.YoutubeDLPath = ytdlp;
                _ytdl.FFmpegPath = ffmpeg;

                Log("yt-dlp: " + StorePath.ToStored(ytdlp ?? "НЕ НАЙДЕН"));
                Log("ffmpeg: " + StorePath.ToStored(ffmpeg ?? "НЕ НАЙДЕН"));

                SetStatus(ytdlp != null && ffmpeg != null
                    ? "Готово. Вставьте ссылку и нажмите «Скачать видео»."
                    : "Не удалось подготовить yt-dlp/ffmpeg. Проверьте интернет и перезапустите.");

                // SoundCloud не требует yt-dlp, но без ffmpeg нельзя конвертировать формат.
                if (IsSoundCloud() && ffmpeg == null)
                    Log("Внимание: без ffmpeg треки SoundCloud сохранятся в исходном формате.");
            }
            catch (Exception ex)
            {
                Log("Ошибка подготовки yt-dlp/ffmpeg: " + ex.Message);
                SetStatus("Ошибка подготовки yt-dlp/ffmpeg.");
            }
            finally
            {
                SetBusy(false, null);
            }
        }

        private static string ResolveTool(string binaryName)
        {
            string local = Path.Combine(BinDir, binaryName);
            if (File.Exists(local))
                return local;

            try
            {
                string fromPath = Utils.GetFullPath(binaryName);
                if (!string.IsNullOrWhiteSpace(fromPath) && File.Exists(fromPath))
                    return fromPath;
            }
            catch
            {
                // нет в PATH
            }

            return null;
        }

        // ---------------------------------------------------------------- скачать

        private async void BtnDownload_Click(object sender, EventArgs e)
        {
            await DownloadAsync();
        }

        /// <summary>
        /// Качает файл по ссылке из поля ввода и кладёт результат в <see cref="_lastVideo"/>.
        /// Возвращает true, если файл получен.
        /// </summary>
        private async Task<bool> DownloadAsync()
        {
            string url = GetUrl();
            if (url == null)
                return false;

            // Название нового файла ещё неизвестно — не тащим его с прошлой загрузки.
            _currentTitle = null;

            if (IsSoundCloud())
                return await DownloadSoundCloudAsync(url);

            if (_ytdl.YoutubeDLPath == null || _ytdl.FFmpegPath == null)
            {
                MessageBox.Show(this, "yt-dlp/ffmpeg ещё не готовы. Дождитесь завершения подготовки.",
                                "Не готово", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }

            bool audioMode = IsAudioMode();

            // Для одиночного файла запрещаем yt-dlp разворачивать list= в плейлист:
            // иначе ссылка watch?v=...&list=... утянет весь список.
            OptionSet singleOptions = BuildSingleOptions();

            IMediaDownloader downloader = audioMode
                ? (IMediaDownloader)new YoutubeAudioDownloader(_ytdl, TempDir, SelectedAudioFormat(), singleOptions)
                : new YoutubeVideoDownloader(_ytdl, SelectedMaxHeight(), singleOptions);

            var playlistDownloader = new YoutubePlaylistDownloader(
                _ytdl, TempDir, FilesDir, audioMode, SelectedMaxHeight(), SelectedAudioFormat(),
                _cacheOptions, _statusList);

            _cts = new CancellationTokenSource();
            bool success = false;

            // Строка статуса для одиночного файла: заводим сразу, чтобы было видно процесс.
            int statusId = 0;

            try
            {
                SetBusy(true, "Получение информации о видео...");
                Log(string.Empty);
                Log("=== " + url + " ===");
                Log(audioMode
                    ? "Режим: аудио (" + _cmbFormat.SelectedItem + ") + теги"
                    : "Режим: видео (" + _cmbQuality.SelectedItem + ", MP4)");

                var progress = new Progress<DownloadProgress>(OnProgressChanged);
                var output = new Progress<string>(line =>
                {
                    if (!string.IsNullOrWhiteSpace(line))
                        Log(line);
                });

                // Сначала пробуем плейлист: он сам сообщит, если ссылка одиночная.
                DownloadedPlaylist playlist = null;
                if (PlaylistSupport.LooksLikePlaylist(url))
                {
                    // Строка статуса и для плейлиста: если разбор ссылки упадёт
                    // (альбом/EP, удалённый список), ошибка должна быть видна в списке.
                    statusId = _statusList.Add("Плейлист: получение списка...");

                    try
                    {
                        playlist = await playlistDownloader.TryDownloadAsync(url, _cts.Token, progress, output);
                    }
                    catch (Exception) when (statusId != 0)
                    {
                        // Заглушку меняем на понятное название: трек из прогресса,
                        // иначе название плейлиста, иначе хотя бы сама ссылка.
                        string known = !string.IsNullOrWhiteSpace(_currentTitle)
                            ? _currentTitle
                            : playlistDownloader.LastTitle;

                        if (string.IsNullOrWhiteSpace(known) && !_cts.IsCancellationRequested)
                            known = await playlistDownloader.TryGetSingleTitleAsync(url, _cts.Token);

                        if (string.IsNullOrWhiteSpace(known))
                            known = ShortLabel(url);

                        _statusList.Fail(statusId, known, "не скачано");
                        statusId = 0;
                        throw;
                    }

                    if (playlist == null)
                    {
                        // Это всё-таки одиночное видео — пробную строку убираем.
                        _statusList.Remove(statusId);
                        statusId = 0;
                    }
                }

                if (playlist != null)
                {
                    success = playlist.Tracks.Count > 0;
                    _lastVideo = playlist.Tracks.Count > 0 ? playlist.Tracks[playlist.Tracks.Count - 1] : null;

                    if (!success)
                    {
                        // Список разобрался, но ни один трек не скачался.
                        _statusList.Fail(statusId, playlist.Title, "не скачано");
                        statusId = 0;
                        Log("ОШИБКА: в плейлисте не удалось скачать ни одного трека.");
                        SetStatus("Плейлист пуст или недоступен.");
                        _progress.Value = 0;
                        return false;
                    }

                    _statusList.Success(statusId, playlist.Title);
                    statusId = 0;

                    Log(string.Format("Готово: {0} из {1} треков в {2}",
                        playlist.Tracks.Count, playlist.TotalEntries,
                        StorePath.ToStored(playlist.FolderPath)));
                    SetStatus(string.Format("Плейлист «{0}»: {1} треков", playlist.Title, playlist.Tracks.Count));
                    _progress.Value = 0;
                    return success;
                }

                // Ссылка одиночная — заводим для неё строку статуса.
                statusId = _statusList.Add("Скачивание...");

                try
                {
                    DownloadedVideo video = await downloader.DownloadAsync(url, _cts.Token, progress, output);

                    // Одиночный файл тоже кладём в files — туда же, куда и плейлисты.
                    video.MoveTo(FilesDir);

                    _lastVideo = video;
                    success = true;

                    _statusList.Success(statusId, video.Title);
                    statusId = 0;

                    Log("Скачано: " + video.RelativePath);
                    SetStatus("Видео получено: " + video.Title);
                    _progress.Value = 0;
                }
                catch (OperationCanceledException) when (statusId != 0)
                {
                    // Отмена — не ошибка: помечаем отдельно и пропускаем наверх,
                    // чтобы внешний обработчик поставил статус «Отменено».
                    _statusList.Fail(statusId, downloader.LastTitle ?? _currentTitle, "отменено");
                    statusId = 0;
                    throw;
                }
                catch (Exception) when (statusId != 0)
                {
                    // Название знает загрузчик (метаданные) или прогресс yt-dlp.
                    // Без этого в списке осталась бы заглушка «Скачивание...».
                    string known = !string.IsNullOrWhiteSpace(downloader.LastTitle)
                        ? downloader.LastTitle
                        : _currentTitle;

                    if (string.IsNullOrWhiteSpace(known) && !_cts.IsCancellationRequested)
                        known = await VideoTitleResolver.TryResolveAsync(url, _cts.Token);

                    if (string.IsNullOrWhiteSpace(known))
                        known = ShortLabel(url);

                    _statusList.Fail(statusId, known, "ошибка");
                    statusId = 0;

                    throw;
                }
            }
            catch (OperationCanceledException)
            {
                SetStatus("Отменено.");
                if (statusId != 0)
                {
                    _statusList.Fail(statusId, _currentTitle, "отменено");
                    statusId = 0;
                }
            }
            catch (Exception ex)
            {
                Log("ОШИБКА: " + ex.Message);
                SetStatus("Ошибка скачивания.");
                if (statusId != 0)
                {
                    _statusList.Fail(statusId, _currentTitle, "ошибка");
                    statusId = 0;
                }
            }
            finally
            {
                SetBusy(false, null);

                if (_cts != null)
                {
                    _cts.Dispose();
                    _cts = null;
                }
            }

            return success;
        }

        /// <summary>Скачивание с SoundCloud: одиночный трек или плейлист/альбом.</summary>
        private async Task<bool> DownloadSoundCloudAsync(string url)
        {
            _cts = new CancellationTokenSource();
            bool success = false;
            int statusId = 0;

            // Объявлен снаружи try: в catch нужно спросить у него известное название.
            SoundCloudAudioDownloader downloader = null;

            try
            {
                SetBusy(true, "SoundCloud: получение информации...");
                Log(string.Empty);
                Log("=== " + url + " ===");
                Log("Платформа: SoundCloud, режим: аудио (" + _cmbFormat.SelectedItem + ") + теги");

                var progress = new Progress<DownloadProgress>(OnProgressChanged);
                var output = new Progress<string>(line =>
                {
                    if (!string.IsNullOrWhiteSpace(line))
                        Log(line);
                });

                downloader = new SoundCloudAudioDownloader(
                    TempDir, SelectedAudioFormat(), _ytdl.FFmpegPath, Log, _statusList, FilesDir);

                // Плейлисты/альбомы SoundCloud живут по адресу /user/sets/name.
                if (PlaylistSupport.LooksLikePlaylist(url))
                {
                    Log("Ссылка похожа на плейлист — качаю все треки в отдельную папку.");

                    // Строка статуса на случай, если разбор ссылки упадёт.
                    statusId = _statusList.Add("Плейлист: получение списка...");

                    DownloadedPlaylist playlist;
                    try
                    {
                        playlist = await downloader.DownloadPlaylistAsync(
                            url, FilesDir, _cts.Token, progress, output);
                    }
                    catch (Exception) when (statusId != 0)
                    {
                        // Название плейлиста берём у загрузчика, иначе осталась бы заглушка.
                        string known = !string.IsNullOrWhiteSpace(downloader.LastTitle)
                            ? downloader.LastTitle
                            : _currentTitle;

                        if (string.IsNullOrWhiteSpace(known) && !_cts.IsCancellationRequested)
                            known = await VideoTitleResolver.TryResolveAsync(url, _cts.Token);

                        if (string.IsNullOrWhiteSpace(known))
                            known = ShortLabel(url);

                        _statusList.Fail(statusId, known, "не скачано");
                        statusId = 0;
                        throw;
                    }

                    success = playlist != null && playlist.Tracks.Count > 0;
                    _lastVideo = success ? playlist.Tracks[playlist.Tracks.Count - 1] : null;

                    if (!success)
                    {
                        _statusList.Fail(statusId,
                            playlist != null ? playlist.Title
                                             : (!string.IsNullOrWhiteSpace(downloader.LastTitle)
                                                 ? downloader.LastTitle
                                                 : _currentTitle), "не скачано");
                        statusId = 0;
                        Log("ОШИБКА: в плейлисте не удалось скачать ни одного трека.");
                        SetStatus("Плейлист SoundCloud пуст или недоступен.");
                        return false;
                    }

                    _statusList.Success(statusId, playlist.Title);
                    statusId = 0;

                    Log(string.Format("Готово: {0} из {1} треков в {2}",
                        playlist.Tracks.Count, playlist.TotalEntries,
                        StorePath.ToStored(playlist.FolderPath)));
                    SetStatus(string.Format("Плейлист «{0}»: {1} треков",
                        playlist.Title, playlist.Tracks.Count));
                    _progress.Value = 0;
                    return true;
                }

                // Одиночный трек — своя строка статуса.
                statusId = _statusList.Add("Скачивание...");

                try
                {
                    DownloadedVideo video = await downloader.DownloadAsync(url, _cts.Token, progress, output);

                    _lastVideo = video;
                    success = true;

                    _statusList.Success(statusId, video.Title);
                    statusId = 0;

                    Log("Скачано: " + video.RelativePath);
                    SetStatus("Аудио получено: " + video.Title);
                    _progress.Value = 0;
                }
                catch (Exception) when (statusId != 0)
                {
                    // Название трека знает загрузчик; прогресс SoundCloud его не даёт.
                    string known = !string.IsNullOrWhiteSpace(downloader.LastTitle)
                        ? downloader.LastTitle
                        : _currentTitle;

                    if (string.IsNullOrWhiteSpace(known))
                        known = ShortLabel(url);

                    _statusList.Fail(statusId, known, "ошибка");
                    statusId = 0;
                    throw;
                }
            }
            catch (OperationCanceledException)
            {
                SetStatus("Отменено.");
                if (statusId != 0)
                {
                    string known = downloader != null && !string.IsNullOrWhiteSpace(downloader.LastTitle)
                        ? downloader.LastTitle
                        : _currentTitle;

                    _statusList.Fail(statusId, known, "отменено");
                    statusId = 0;
                }
            }
            catch (Exception ex)
            {
                Log("ОШИБКА: " + ex.Message);
                SetStatus("Ошибка скачивания.");
                if (statusId != 0)
                {
                    string known = downloader != null && !string.IsNullOrWhiteSpace(downloader.LastTitle)
                        ? downloader.LastTitle
                        : _currentTitle;

                    if (string.IsNullOrWhiteSpace(known))
                        known = ShortLabel(url);

                    _statusList.Fail(statusId, known, "ошибка");
                    statusId = 0;
                }
            }
            finally
            {
                SetBusy(false, null);

                if (_cts != null)
                {
                    _cts.Dispose();
                    _cts = null;
                }
            }

            return success;
        }

        /// <summary>Опции для скачивания одиночного файла: кэш + запрет разворота плейлиста.</summary>
        private OptionSet BuildSingleOptions()
        {
            var options = new OptionSet { NoPlaylist = true, WindowsFilenames = true };

            if (_cacheOptions != null && !string.IsNullOrWhiteSpace(_cacheOptions.CacheDir))
                options.CacheDir = _cacheOptions.CacheDir;

            return options;
        }

        /// <summary>Читает и валидирует ссылку из поля ввода. Возвращает null, если ссылка не годится.</summary>
        private string GetUrl()
        {
            // серый текст — это заглушка, а не введённая ссылка
            string url = _txtUrl.ForeColor == Color.Gray ? string.Empty : _txtUrl.Text.Trim();

            if (string.IsNullOrWhiteSpace(url))
            {
                MessageBox.Show(this, "Вставьте ссылку на видео.", "Ссылка не указана",
                                MessageBoxButtons.OK, MessageBoxIcon.Information);
                _txtUrl.Focus();
                return null;
            }

            if (!Uri.IsWellFormedUriString(url, UriKind.Absolute))
            {
                MessageBox.Show(this, "Ссылка выглядит некорректной.", "Ошибка",
                                MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return null;
            }

            return url;
        }

        private void OnProgressChanged(DownloadProgress p)
        {
            // Data — название файла, который yt-dlp качает прямо сейчас.
            // Запоминаем: если загрузка сорвётся, в статусе будет название, а не заглушка.
            if (!string.IsNullOrWhiteSpace(p.Data))
                _currentTitle = p.Data;

            int value = (int)Math.Round(Math.Max(0, Math.Min(1, p.Progress)) * 100);
            if (value >= _progress.Minimum && value <= _progress.Maximum)
                _progress.Value = value;

            string state = p.State == DownloadState.Downloading ? "Скачивание"
                         : p.State == DownloadState.PostProcessing ? "Обработка"
                         : p.State.ToString();

            SetStatus(string.Format("{0}: {1}%  {2}  ETA {3}",
                state, value, p.DownloadSpeed ?? "", p.ETA ?? ""));
        }

        // ---------------------------------------------------------------- служебное

        private void SetBusy(bool busy, string status)
        {
            _busy = busy;
            _txtUrl.Enabled = !busy;
            _btnDownload.Enabled = !busy;
            _cmbPlatform.Enabled = !busy;
            // SoundCloud умеет только аудио — режим для него заблокирован.
            _cmbMode.Enabled = !busy && !IsSoundCloud();
            _cmbQuality.Enabled = !busy;
            _cmbFormat.Enabled = !busy;

            if (!string.IsNullOrEmpty(status))
                SetStatus(status);
        }

        /// <summary>Подпись рядом с выпадающим списком.</summary>
        private static Label MakeCaption(string text)
        {
            return new Label
            {
                Text = text,
                AutoSize = true,
                Margin = new Padding(0, 8, 0, 0)
            };
        }

        /// <summary>
        /// Короткая подпись для списка статусов: ссылка без схемы и лишнего хвоста.
        /// Нужна, когда название трека получить не удалось.
        /// </summary>
        private static string ShortLabel(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
                return null;

            string text = url.Trim();

            int scheme = text.IndexOf("://", StringComparison.Ordinal);
            if (scheme >= 0)
                text = text.Substring(scheme + 3);

            if (text.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
                text = text.Substring(4);

            return text.Length > 0 ? text : null;
        }

        /// <summary>Выбран ли аудиорежим.</summary>
        private bool IsAudioMode()
        {
            return _cmbMode.SelectedIndex == 1;
        }

        /// <summary>Выбрана ли платформа SoundCloud (индекс 1).</summary>
        private bool IsSoundCloud()
        {
            return _cmbPlatform.SelectedIndex == 1;
        }

        /// <summary>Выбранная максимальная высота видео (1080/720/480/360).</summary>
        private int SelectedMaxHeight()
        {
            switch (_cmbQuality.SelectedIndex)
            {
                case 0: return 1080;
                case 1: return 720;
                case 2: return 480;
                case 3: return 360;
                default: return 1080;
            }
        }

        /// <summary>Выбранный формат аудио.</summary>
        private AudioConversionFormat SelectedAudioFormat()
        {
            switch (_cmbFormat.SelectedIndex)
            {
                case 1: return AudioConversionFormat.M4a;
                case 2: return AudioConversionFormat.Wav;
                case 3: return AudioConversionFormat.Flac;
                default: return AudioConversionFormat.Mp3;
            }
        }

        /// <summary>Показывает настройки, относящиеся к выбранному режиму.</summary>
        private void CmbMode_SelectedIndexChanged(object sender, EventArgs e)
        {
            bool audio = IsAudioMode();

            _lblQuality.Visible = !audio;
            _cmbQuality.Visible = !audio;
            _lblFormat.Visible = audio;
            _cmbFormat.Visible = audio;

            _btnDownload.Text = audio ? "Скачать аудио" : "Скачать видео";
        }

        /// <summary>
        /// SoundCloud отдаёт только аудио, поэтому при его выборе режим фиксируется
        /// на «Аудио», а поле ссылки получает соответствующую подсказку.
        /// </summary>
        private void CmbPlatform_SelectedIndexChanged(object sender, EventArgs e)
        {
            bool soundCloud = IsSoundCloud();

            if (soundCloud)
            {
                _cmbMode.SelectedIndex = 1;
                _cmbMode.Enabled = false;
                _txtUrl.SetPlaceholder("https://soundcloud.com/artist/track");
            }
            else
            {
                _cmbMode.Enabled = _busy ? false : true;
                _txtUrl.SetPlaceholder("https://www.youtube.com/watch?v=...");
            }

            // Подпись режима обновляем принудительно: SelectedIndex уже мог быть 1.
            CmbMode_SelectedIndexChanged(null, EventArgs.Empty);
        }

        private void SetStatus(string text)
        {
            _lblStatus.Text = text ?? string.Empty;
        }

        private void Log(string line)
        {
            // Пишут и из фонового потока (распаковка бинарников) — маршалим в UI-поток.
            if (InvokeRequired)
            {
                try
                {
                    BeginInvoke(new Action<string>(Log), line);
                }
                catch (InvalidOperationException)
                {
                    // Окно уже закрывается.
                }
                return;
            }

            if (_txtLog.TextLength > 200000)
                _txtLog.Clear();

            _txtLog.AppendText(line + Environment.NewLine);
        }

        private void MainForm_FormClosing(object sender, FormClosingEventArgs e)
        {
            if (_busy)
            {
                DialogResult answer = MessageBox.Show(this,
                    "Идёт скачивание/сохранение. Прервать и закрыть?",
                    "Подтверждение", MessageBoxButtons.YesNo, MessageBoxIcon.Question);

                if (answer != DialogResult.Yes)
                {
                    e.Cancel = true;
                    return;
                }

                if (_cts != null)
                    _cts.Cancel();
            }
        }
    }

    internal static class UiExtensions
    {
        // Текущее состояние заглушки для каждого поля: какое сообщение показано и видно ли оно.
        private sealed class PlaceholderState
        {
            public string Text;
            public bool Showing;
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TextBox, PlaceholderState>
            Placeholders = new System.Runtime.CompilerServices.ConditionalWeakTable<TextBox, PlaceholderState>();

        /// <summary>
        /// PlaceholderText появился только в .NET 5+ WinForms.
        /// Для .NET Framework 4.7.2 делаем простую имитацию через серый текст.
        /// </summary>
        public static void AttachPlaceholder(this TextBox box, string placeholder)
        {
            var state = new PlaceholderState { Text = placeholder, Showing = true };
            Placeholders.Add(box, state);

            box.Text = placeholder;
            box.ForeColor = Color.Gray;

            box.GotFocus += (s, e) =>
            {
                if (!state.Showing)
                    return;
                state.Showing = false;
                box.Text = string.Empty;
                box.ForeColor = Color.Black;
            };

            box.LostFocus += (s, e) =>
            {
                if (string.IsNullOrEmpty(box.Text))
                    ApplyPlaceholder(box, state);
            };

            box.Enter += (s, e) =>
            {
                if (state.Showing)
                {
                    state.Showing = false;
                    box.Text = string.Empty;
                    box.ForeColor = Color.Black;
                }
            };
        }

        /// <summary>
        /// Меняет текст заглушки (например, при смене платформы).
        /// Если пользователь ещё ничего не ввёл — подменяет и видимый текст.
        /// </summary>
        public static void SetPlaceholder(this TextBox box, string placeholder)
        {
            PlaceholderState state;
            if (!Placeholders.TryGetValue(box, out state))
            {
                box.AttachPlaceholder(placeholder);
                return;
            }

            state.Text = placeholder;

            if (state.Showing)
                ApplyPlaceholder(box, state);
        }

        private static void ApplyPlaceholder(TextBox box, PlaceholderState state)
        {
            state.Showing = true;
            box.Text = state.Text;
            box.ForeColor = Color.Gray;
        }
    }
}

