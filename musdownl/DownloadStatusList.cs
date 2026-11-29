using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace musdownl
{
    /// <summary>Состояние одного файла в списке статусов.</summary>
    public enum TrackState
    {
        /// <summary>Скачивается прямо сейчас.</summary>
        InProgress,

        /// <summary>Успешно скачан.</summary>
        Success,

        /// <summary>Не скачался.</summary>
        Failed
    }

    /// <summary>
    /// Приёмник статусов скачивания. Загрузчики сообщают о начале и конце файла,
    /// а как это показать — решает реализация (здесь — список с квадратами).
    /// </summary>
    public interface IDownloadStatus
    {
        /// <summary>Регистрирует начатый файл и возвращает его идентификатор.</summary>
        int Add(string title);

        /// <summary>Помечает файл успешно скачанным. <paramref name="title"/> уточняет название.</summary>
        void Success(int id, string title = null);

        /// <summary>Помечает файл неудачным. <paramref name="reason"/> — короткая причина.</summary>
        void Fail(int id, string title = null, string reason = null);

        /// <summary>
        /// Убирает строку из списка. Нужно для пробных записей, которые
        /// оказались не нужны (например, ссылка не была плейлистом).
        /// </summary>
        void Remove(int id);
    }

    /// <summary>
    /// Прокручиваемый список статусов файлов: слева цветной квадрат, справа название.
    /// Хранит все файлы текущего сеанса — и скачанные, и ещё качающиеся, и неудачные.
    /// </summary>
    /// <remarks>
    /// Квадраты рисуются программно, а не берутся из эмодзи 🟩🟨🟥:
    /// GDI+ в .NET Framework не умеет цветные эмодзи (COLR/CPAL) и выводит их
    /// одноцветным контуром, поэтому цвет пришлось бы терять. Рисование даёт
    /// те же зелёный/жёлтый/красный квадраты на любой версии Windows.
    /// </remarks>
    public sealed class DownloadStatusList : UserControl, IDownloadStatus
    {
        // Цвета намеренно совпадают с эмодзи-квадратами: 🟩 🟨 🟥.
        private static readonly Color SuccessColor = Color.FromArgb(0x34, 0xA8, 0x53);
        private static readonly Color InProgressColor = Color.FromArgb(0xF5, 0xC5, 0x18);
        private static readonly Color FailedColor = Color.FromArgb(0xD9, 0x30, 0x25);

        private sealed class Entry
        {
            public int Id;
            public string Title;
            public string Reason;
            public TrackState State;
        }

        private readonly ListBox _list = new ListBox();
        private readonly List<Entry> _entries = new List<Entry>();
        private int _nextId = 1;

        public DownloadStatusList()
        {
            var header = new Label
            {
                Text = "Статусы файлов",
                AutoSize = true,
                ForeColor = Color.DimGray,
                Margin = new Padding(0, 0, 0, 4)
            };

            _list.Dock = DockStyle.Fill;
            _list.DrawMode = DrawMode.OwnerDrawFixed;
            _list.ItemHeight = 22;
            _list.IntegralHeight = false;
            _list.HorizontalScrollbar = false;
            _list.BorderStyle = BorderStyle.FixedSingle;
            _list.BackColor = Color.White;
            _list.DrawItem += OnDrawItem;
            // Выделение здесь только мешает: список — это индикатор, а не выбор.
            // Проверка на -1 обязательна: ClearSelected() сам поднимает это событие,
            // и без неё получился бы бесконечный цикл.
            _list.SelectedIndexChanged += (s, e) =>
            {
                if (_list.SelectedIndex != -1)
                    _list.ClearSelected();
            };

            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 2,
                Margin = new Padding(0)
            };
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.Controls.Add(header, 0, 0);
            layout.Controls.Add(_list, 0, 1);

            Controls.Add(layout);
        }

        // ------------------------------------------------------------------ API

        public int Add(string title)
        {
            return OnUi(() =>
            {
                var entry = new Entry
                {
                    Id = _nextId++,
                    Title = Clean(title),
                    State = TrackState.InProgress
                };

                _entries.Add(entry);
                _list.Items.Add(entry);

                // Всегда показываем самый свежий файл.
                _list.TopIndex = Math.Max(0, _list.Items.Count - 1);
                _list.Invalidate();

                return entry.Id;
            });
        }

        public void Success(int id, string title = null)
        {
            Update(id, TrackState.Success, title, null);
        }

        public void Fail(int id, string title = null, string reason = null)
        {
            Update(id, TrackState.Failed, title, reason);
        }

        public void Remove(int id)
        {
            OnUi(() =>
            {
                int index = _entries.FindIndex(e => e.Id == id);
                if (index < 0)
                    return 0;

                _entries.RemoveAt(index);
                _list.Items.RemoveAt(index);
                _list.Invalidate();
                return 0;
            });
        }

        /// <summary>Очищает список (например, перед новым плейлистом).</summary>
        public void ClearItems()
        {
            OnUi(() =>
            {
                _entries.Clear();
                _list.Items.Clear();
                return 0;
            });
        }

        private void Update(int id, TrackState state, string title, string reason)
        {
            OnUi(() =>
            {
                Entry entry = _entries.Find(e => e.Id == id);
                if (entry == null)
                    return 0;

                entry.State = state;
                entry.Reason = reason;

                // Название могло быть неизвестно на старте — уточняем, когда пришло.
                if (!string.IsNullOrWhiteSpace(title))
                    entry.Title = Clean(title);

                _list.Invalidate();
                return 0;
            });
        }

        // ------------------------------------------------------------- отрисовка

        private void OnDrawItem(object sender, DrawItemEventArgs e)
        {
            if (e.Index < 0 || e.Index >= _entries.Count)
                return;

            Entry entry = _entries[e.Index];

            e.DrawBackground();

            // Graphics принадлежит ListBox — оборачивать его в using нельзя.
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;

            Color color = ColorFor(entry.State);
            int size = 13;
            int top = e.Bounds.Top + (e.Bounds.Height - size) / 2;
            var box = new Rectangle(e.Bounds.Left + 6, top, size, size);

            using (var path = RoundedRect(box, 3))
            using (var brush = new SolidBrush(color))
            using (var pen = new Pen(ControlPaint.Dark(color, 0.15f)))
            {
                g.FillPath(brush, path);
                g.DrawPath(pen, path);
            }

            int textLeft = box.Right + 8;
            var textBounds = new Rectangle(
                textLeft, e.Bounds.Top,
                Math.Max(0, e.Bounds.Right - textLeft - 4), e.Bounds.Height);

            Color textColor = entry.State == TrackState.Failed ? FailedColor : Color.Black;

            TextRenderer.DrawText(g, entry.Title,
                e.Font ?? Font, textBounds, textColor,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);

            // Подсказка о причине отказа — серым, если есть место.
            if (!string.IsNullOrWhiteSpace(entry.Reason))
            {
                int reasonLeft = textLeft + TextRenderer.MeasureText(
                    entry.Title ?? string.Empty, e.Font ?? Font).Width + 6;

                if (reasonLeft < e.Bounds.Right - 40)
                {
                    var reasonBounds = new Rectangle(
                        reasonLeft, e.Bounds.Top,
                        Math.Max(0, e.Bounds.Right - reasonLeft - 4), e.Bounds.Height);

                    TextRenderer.DrawText(g, entry.Reason,
                        e.Font ?? Font, reasonBounds, Color.DimGray,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                }
            }
        }

        private static Color ColorFor(TrackState state)
        {
            switch (state)
            {
                case TrackState.Success: return SuccessColor;
                case TrackState.Failed: return FailedColor;
                default: return InProgressColor;
            }
        }

        private static GraphicsPath RoundedRect(Rectangle bounds, int radius)
        {
            int d = radius * 2;
            var path = new GraphicsPath();

            if (d >= bounds.Width || d >= bounds.Height)
            {
                path.AddRectangle(bounds);
                return path;
            }

            path.AddArc(bounds.Left, bounds.Top, d, d, 180, 90);
            path.AddArc(bounds.Right - d, bounds.Top, d, d, 270, 90);
            path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
            path.AddArc(bounds.Left, bounds.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        // ---------------------------------------------------------------- утилиты

        private static string Clean(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return "(без названия)";

            string text = value.Trim();
            return text.Length > 300 ? text.Substring(0, 300) + "…" : text;
        }

        /// <summary>
        /// Выполняет действие в UI-потоке: статусы приходят и из фоновых задач.
        /// </summary>
        private T OnUi<T>(Func<T> action)
        {
            if (IsDisposed || Disposing)
                return default(T);

            if (!InvokeRequired)
                return action();

            try
            {
                return (T)Invoke(action);
            }
            catch (InvalidOperationException)
            {
                // Окно закрывается (сюда же входит ObjectDisposedException) — обновлять нечего.
                return default(T);
            }
        }
    }
}
