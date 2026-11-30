using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace musdownl
{
    /// <summary>Результат проверки одного сервиса.</summary>
    internal sealed class ServiceStatus
    {
        public string Name { get; set; }
        public string Url { get; set; }
        public bool Available { get; set; }
        public string Error { get; set; }
    }

    /// <summary>
    /// Проверяет при запуске, доступны ли сервисы, с которыми работает программа.
    /// Блокировка провайдером выглядит как обрыв/таймаут соединения, поэтому
    /// недоступностью считаем именно сетевую ошибку, а любой ответ сервера
    /// (даже 403) — признаком того, что сервис отвечает.
    /// </summary>
    internal static class ServiceAvailability
    {
        private const int TimeoutSeconds = 10;

        private static readonly ServiceTarget[] Targets =
        {
            new ServiceTarget("YouTube", "https://www.youtube.com/"),
            new ServiceTarget("SoundCloud", "https://soundcloud.com/")
        };

        private sealed class ServiceTarget
        {
            public ServiceTarget(string name, string url)
            {
                Name = name;
                Url = url;
            }

            public string Name { get; private set; }
            public string Url { get; private set; }
        }

        /// <summary>
        /// Проверяет все сервисы параллельно. Исключений не бросает: любая
        /// неожиданная ошибка считается недоступностью сервиса.
        /// </summary>
        public static async Task<List<ServiceStatus>> CheckAllAsync(Action<string> log = null)
        {
            Task<ServiceStatus>[] tasks = Targets.Select(t => CheckAsync(t)).ToArray();
            ServiceStatus[] results = await Task.WhenAll(tasks);

            if (log != null)
            {
                foreach (ServiceStatus status in results)
                {
                    log(status.Available
                        ? "Сервис доступен: " + status.Name
                        : "Сервис НЕДОСТУПЕН: " + status.Name + " (" + status.Error + ")");
                }
            }

            return results.ToList();
        }

        private static async Task<ServiceStatus> CheckAsync(ServiceTarget target)
        {
            var status = new ServiceStatus { Name = target.Name, Url = target.Url };

            try
            {
                // Отдельный HttpClient на проверку: не держим соединения и куки,
                // чтобы не влиять на последующую работу программы.
                using (var handler = new HttpClientHandler
                {
                    AllowAutoRedirect = true,
                    UseCookies = false,
                    AutomaticDecompression = System.Net.DecompressionMethods.GZip
                                             | System.Net.DecompressionMethods.Deflate
                })
                using (var client = new HttpClient(handler)
                {
                    Timeout = TimeSpan.FromSeconds(TimeoutSeconds)
                })
                {
                    client.DefaultRequestHeaders.UserAgent.ParseAdd(
                        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) musdownl");

                    // GET с ResponseHeadersRead: тело ответа не читаем, нам нужен
                    // только сам факт ответа сервера.
                    using (HttpResponseMessage response = await client.GetAsync(
                        target.Url, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
                    {
                        status.Available = true;
                    }
                }
            }
            catch (TaskCanceledException)
            {
                // HttpClient кидает это же исключение по своему таймауту.
                status.Available = false;
                status.Error = "превышено время ожидания";
            }
            catch (Exception ex)
            {
                status.Available = false;
                status.Error = ex.Message;
            }

            return status;
        }
    }

    /// <summary>
    /// Предупреждение о недоступных сервисах. «ОК» закрывает программу,
    /// «Продолжить» — только это окно, чтобы можно было работать с тем,
    /// что доступно.
    /// </summary>
    internal sealed class ServiceUnavailableForm : Form
    {
        public ServiceUnavailableForm(IEnumerable<ServiceStatus> unavailable)
        {
            Text = "Сервис недоступен";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;
            ClientSize = new Size(520, 200);
            Font = new Font("Segoe UI", 9F);

            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 2,
                Padding = new Padding(16)
            };
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            var message = new Label
            {
                Dock = DockStyle.Fill,
                AutoSize = false,
                TextAlign = ContentAlignment.MiddleLeft,
                Text = BuildMessage(unavailable)
            };

            var buttons = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.RightToLeft,
                AutoSize = true,
                AutoSizeMode = AutoSizeMode.GrowAndShrink,
                Margin = new Padding(0, 12, 0, 0)
            };

            var btnContinue = new Button
            {
                Text = "Продолжить",
                AutoSize = true,
                MinimumSize = new Size(110, 30),
                DialogResult = DialogResult.Cancel
            };

            var btnOk = new Button
            {
                Text = "ОК",
                AutoSize = true,
                MinimumSize = new Size(110, 30),
                DialogResult = DialogResult.OK
            };

            buttons.Controls.Add(btnContinue);
            buttons.Controls.Add(btnOk);

            layout.Controls.Add(message, 0, 0);
            layout.Controls.Add(buttons, 0, 1);
            Controls.Add(layout);

            AcceptButton = btnOk;
            CancelButton = btnContinue;
        }

        private static string BuildMessage(IEnumerable<ServiceStatus> unavailable)
        {
            List<string> lines = unavailable
                .Where(s => s != null)
                .Select(s => "Сервис " + s.Name + " временно недоступен. " +
                             "Попробуйте включить ВПН и перезапустить приложение.")
                .ToList();

            if (lines.Count == 0)
                return "Сервисы недоступны.";

            return string.Join(Environment.NewLine + Environment.NewLine, lines);
        }
    }
}
