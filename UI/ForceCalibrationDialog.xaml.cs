using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Azom.Devices.MBooster;
using Phase = Azom.Devices.MBooster.LoadCellCalibration.Stage;
using Issue = Azom.Devices.MBooster.LoadCellCalibration.Issue;
using static Azom.Devices.MBooster.LoadCellCalibration;

namespace Azom.UI
{
    // One window keeps the instructions visible even on a scrolled SimHub device page.
    public partial class ForceCalibrationDialog : Window
    {
        internal event Action? Retry, Accept, More;
        private static bool _english = true;
        private LoadCellCalibration? _fit;
        private double _brake, _threshold;
        private string? _ru, _en;
        private static readonly Brush Bright = Colour(62, 227, 236);
        private static readonly Brush Go = Colour(100, 231, 173);
        private static readonly Brush Attention = Colour(255, 198, 104);
        private static readonly Brush Dim = Colour(66, 75, 87);
        private static readonly Brush Normal = Colour(220, 228, 234);

        private static Brush Colour(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }

        public ForceCalibrationDialog()
        {
            InitializeComponent();
            for (int i = 0; i < LoadCellCalibration.Sections; i++)
            {
                UpBands.Children.Add(Band());
                DownBands.Children.Add(Band());
            }
            Waiting();
        }

        private static Border Band() => new Border { Height = 9, CornerRadius = new CornerRadius(2),
            Background = Dim, Margin = new Thickness(2, 0, 2, 0) };
        private static string L(string ru, string en) => _english ? en : ru;
        private static string Kg(double value) => value.ToString("F1") + L(" кг", " kg");
        private void ChangeLanguage(object sender, RoutedEventArgs e) { _english = !_english; Paint(); }
        private void CancelClick(object sender, RoutedEventArgs e) => Close();
        private void RestartClick(object sender, RoutedEventArgs e) => Retry?.Invoke();
        private void CommitClick(object sender, RoutedEventArgs e)
        {
            if (_fit?.Phase == Phase.More) More?.Invoke();
            else if (_fit?.Phase == Phase.Result) Accept?.Invoke();
        }

        internal void Waiting()
        {
            _ru = _en = null;
            _fit = null;
            Paint();
        }

        internal void Stop(string ru, string en)
        {
            _ru = ru;
            _en = en;
            Paint();
        }

        internal void UpdateReading(LoadCellCalibration fit, double brake, double threshold)
        {
            _fit = fit;
            _brake = brake;
            _threshold = threshold;
            _ru = _en = null;
            Paint();
        }

        private void Paint()
        {
            Title = L("mBooster — Калибровка тормоза", "mBooster — Brake calibration");
            Heading.Text = L("КАЛИБРОВКА ТОРМОЗА", "BRAKE CALIBRATION");
            LanguageButton.Content = L("EN", "RU");
            CancelButton.Content = L("Отмена", "Cancel");
            RetryButton.Content = L("Заново", "Restart");
            UpName.Text = L("Нажатие", "Press");
            DownName.Text = L("Отпускание", "Release");
            GoalText.Text = L($"На каждом этапе нужно хотя бы {Required} замеров в {RequiredSections} из {Sections} участков шкалы.",
                $"Collect at least {Required} samples across {RequiredSections} of {Sections} sections in each direction.");
            var f = _fit;
            bool failed = _ru != null || f?.Phase == Phase.Failed;
            bool review = failed || f?.Phase == Phase.More || f?.Phase == Phase.Result;
            Measurements.Visibility = f == null && failed ? Visibility.Collapsed : Visibility.Visible;
            LivePanel.Visibility = review ? Visibility.Collapsed : Visibility.Visible;
            ReviewPanel.Visibility = review ? Visibility.Visible : Visibility.Collapsed;
            RetryButton.Visibility = review ? Visibility.Visible : Visibility.Collapsed;
            CommitButton.Visibility = review && !failed ? Visibility.Visible : Visibility.Collapsed;
            ReviewTitle.Foreground = f?.Phase == Phase.Result && !failed ? Go : Attention;
            SetCounts(UpBands, UpValue, f?.Press, false);
            SetCounts(DownBands, DownValue, f?.Release, true);
            int total = f?.Readings ?? 0, used = f?.Samples ?? 0;
            TotalText.Text = L($"Всего показаний датчика  {total}     ·     В рабочем диапазоне  {used}",
                $"Sensor readings  {total}     ·     In range  {used}");
            if (failed)
            {
                ActionTitle.Text = L("Замер остановлен", "Measurement stopped");
                ActionText.Text = L("Настройки не изменились. Устрани причину и начни заново.",
                    "Settings are unchanged. Fix the issue below and restart.");
                if (_ru != null)
                {
                    ReviewTitle.Text = L("Проверь подключение и настройки", "Check the connection and settings");
                    ReviewText.Text = L(_ru, _en!);
                }
                else ExplainFailure(f!);
                return;
            }
            if (f?.Phase == Phase.Result)
            {
                string factor = (f.Factor / 10000m).ToString("F4", System.Globalization.CultureInfo.InvariantCulture);
                ActionTitle.Text = L("Замер завершён", "Measurement complete");
                ActionText.Text = f.Factor == 10000
                    ? L("Поправка не нужна. Можно отключить компенсацию.", "No correction is needed. You can turn compensation off.")
                    : L("Результат ещё не применён. Сохрани его, чтобы включить компенсацию.",
                        "Review the calibration factor below. Save it to enable Load Cell Compensation.");
                ReviewTitle.Text = L("Коэффициент   ", "Calibration factor   ") + factor;
                ReviewText.Text = L($"Нажатие {f.PressFactor:F4}   ·   Отпускание {f.ReleaseFactor:F4}\nПорог педали после сохранения   {_threshold * f.Factor / 10000:F2} кг",
                    $"Press {f.PressFactor:F4}   ·   Release {f.ReleaseFactor:F4}\nDevice threshold after saving   {_threshold * f.Factor / 10000:F2} kg");
                CommitButton.Content = f.Factor == 10000 ? L("Сохранить и отключить", "Save and turn off") :
                    L("Сохранить и включить", "Save and enable");
                return;
            }
            if (f?.Phase == Phase.More)
            {
                CommitButton.Content = L("Продолжить", "Continue");
                if (f.Problem == Issue.Stalled)
                {
                    ActionTitle.Text = f.DownstrokeProblem
                        ? L("Нажатие приостановлено", "Press paused")
                        : L("Отпускание приостановлено", "Release paused");
                    ActionText.Text = L("Сними ногу с тормоза и нажми «Продолжить». После отсчёта повтори нажатие и отпускание.",
                        "Take your foot off the brake and choose Continue. After the countdown, press and release again.");
                    ReviewTitle.Text = L("Движение остановилось", "No further pedal movement");
                    ReviewText.Text = L("Замеры сохранены в этом окне. Настройки не изменились. Чтобы очистить замеры, нажми «Заново».",
                        "Your samples are still here. Settings are unchanged. Choose Restart to clear the samples.");
                    return;
                }
                ActionTitle.Text = L("Нужен ещё один проход", "One more pass needed");
                ActionText.Text = L("Собранные замеры сохранены в этом окне. Нажми «Продолжить» и повтори движение.",
                    "Choose Continue to keep your samples and try another press and release.");
                var pass = f.DownstrokeProblem ? f.Press : f.Release;
                string step = f.DownstrokeProblem ? UpName.Text : DownName.Text;
                ReviewTitle.Text = step + (f.Problem == Issue.Samples
                    ? L($"  ·  {pass.Count} из {Required} замеров", $"  ·  {pass.Count} of {Required} samples")
                    : L($"  ·  {pass.Bands} из {RequiredSections} нужных участков", $"  ·  {pass.Bands} of {RequiredSections} required sections"));
                ReviewText.Text = f.Problem == Issue.Samples
                    ? L($"Двигайся медленнее в этом направлении. Следуй за зелёной зоной около {Seconds} секунд.",
                        $"Move more slowly in that direction. Follow the green band for about {Seconds} seconds.")
                    : L("Часть шкалы пропущена. Веди точку плавно через весь диапазон. Удерживать одно усилие не нужно.",
                        "Some sections were skipped. Move the white dot smoothly across the entire scale without pausing.");
                return;
            }

            LiveKg.Text = f == null ? "—" : Kg(f.CurrentKg);
            LiveBrake.Text = f == null ? "BRAKE  —" : $"BRAKE  {_brake:F1}%";
            bool rest = f == null || f.Phase == Phase.Rest;
            Scale.Visibility = rest ? Visibility.Hidden : Visibility.Visible;
            ScaleLeft.Text = rest ? "" : Kg(f!.RestKg);
            ScaleRight.Text = rest ? "" : Kg(f!.GoalKg);
            Coach.Foreground = Go;
            if (rest)
            {
                ActionTitle.Text = L("Убери ногу с тормоза", "Take your foot off the brake");
                ActionText.Text = L("Сначала измерим усилие в покое. Затем один раз плавно нажми и отпусти педаль.",
                    "Wait while the pedal measures the resting force. Then follow the prompts to press and release once.");
                Coach.Text = f == null ? L("Подключаемся к педали…", "Checking the pedal…") :
                    L("Дождись команды «Нажимай».", "Wait for the press prompt.");
                if (f?.RestOutputHigh == true)
                {
                    Coach.Foreground = Attention;
                    Coach.Text = L("BRAKE слишком высок для старта. Если нога уже снята, проверь Deadzone и Max Threshold.",
                        "BRAKE is high at rest. If your foot is off the pedal, check Deadzone and Max Threshold.");
                }
                return;
            }
            if (f!.Phase == Phase.Countdown)
            {
                bool early = f.CountdownLeft == 0;
                ActionTitle.Text = early ? L("Убери ногу с тормоза", "Take your foot off the brake") :
                    L("Приготовься    ", "Get ready    ") + f.CountdownLeft;
                ActionText.Text = L($"После отсчёта плавно нажми до {Kg(f.GoalKg)} примерно за {Seconds} секунд. Затем отпусти по команде.",
                    $"After the countdown, press gently to {Kg(f.GoalKg)} over about {Seconds} seconds. Release when prompted.");
                Coach.Foreground = early ? Attention : Go;
                Coach.Text = early ? L("Рано. Отсчёт начнётся снова, когда ты отпустишь педаль.",
                    "Too early. The countdown will restart when you release the pedal.") :
                    L("Пока не нажимай. Дождись команды «Нажимай».", "Keep your foot off the pedal until you see “Press”.");
                PlaceMarkers();
                return;
            }
            bool press = f.Phase == Phase.Press;
            ActionTitle.Text = press ? L("Нажимай до ", "Press to ") + Kg(f.GoalKg)
                : L("Теперь плавно отпускай", "Now release gently");
            ActionText.Text = press
                ? L($"Веди белую точку вправо внутри зелёной зоны примерно {Seconds} секунд. Удерживать усилие не нужно.",
                    $"Keep the white dot inside the green band as it moves right. Take about {Seconds} seconds. No need to hold.")
                : L($"Веди белую точку влево внутри зелёной зоны примерно {Seconds} секунд. В конце полностью сними ногу.",
                    $"Keep the white dot inside the green band as it moves left. Take about {Seconds} seconds, then lift your foot off the pedal.");
            if (f.ReturningToRest) Coach.Text = L("Проверяем возврат в покой…", "Checking the resting force…");
            else if (f.IdleWarning > 0)
            {
                Coach.Foreground = Attention;
                Coach.Text = press
                    ? L($"Плавно добавь усилие. Пауза через {f.IdleWarning} с.", $"Gently increase pressure. Pausing in {f.IdleWarning} s.")
                    : L($"Плавно отпусти педаль до конца. Пауза через {f.IdleWarning} с.", $"Ease off completely. Pausing in {f.IdleWarning} s.");
            }
            else if (press && !f.Moving)
                Coach.Text = L("Начинай плавно нажимать. Зелёная зона тронется вместе с тобой.",
                    "Start pressing gently. The green band will move when you do.");
            else if (!press && f.InDeadzone)
            {
                Coach.Text = L("Тормоз уже на нуле. Датчик ещё считывает усилие. Сними ногу полностью.",
                    "BRAKE is at 0%. The sensor is still measuring force. Lift your foot off the pedal.");
            }
            else if (!press && !f.Moving) Coach.Text = L("Больше не нажимай. Начинай отпускать.", "Stop pressing. Start easing off.");
            else if (f.TooFast)
            {
                Coach.Foreground = Attention;
                Coach.Text = press ? L("Нажимай медленнее. Не возвращайся назад.", "Press more slowly. Keep moving forward.")
                    : L("Отпускай медленнее. Не нажимай снова.", "Release more slowly. Do not press again.");
            }
            else if (press && f.InDeadzone) Coach.Text = L("Плавно пройди мёртвую зону. Замеры для расчёта начнутся, когда BRAKE вырастет.",
                "Ease through the deadzone. Calibration samples start when BRAKE rises.");
            else if (Math.Abs(f.Guide - f.Position) > 0.105)
            {
                bool ahead = press ? f.Position > f.Guide : f.Position < f.Guide;
                Coach.Text = ahead ? L("Чуть медленнее, без обратного движения.", "Slow down a little. Keep the same direction.") :
                    press ? L("Плавно добавь усилие.", "Gently increase pressure.") : L("Плавно ослабь усилие.", "Ease off a little.");
            }
            else Coach.Text = L("Хороший темп. Продолжай.", "Good pace. Keep going.");
            PlaceMarkers();
        }

        private void SetCounts(Panel row, TextBlock value, LoadCellCalibration.Pass? pass, bool reverse)
        {
            int mask = pass?.Mask ?? 0;
            bool ready = pass?.Enough ?? false;
            for (int i = 0; i < row.Children.Count; i++)
            {
                int bit = reverse ? row.Children.Count - 1 - i : i;
                ((Border)row.Children[i]).Background = (mask & (1 << bit)) == 0 ? Dim : ready ? Go : Bright;
            }
            int n = pass?.Count ?? 0, bands = pass?.Bands ?? 0;
            value.Foreground = ready ? Go : Normal;
            string unit = L("зам.", n == 1 ? "sample" : "samples");
            value.Text = (ready ? "✓  " : "") + $"{n} {unit}  ·  {bands}/{Sections}";
        }

        private void TrackSizeChanged(object sender, SizeChangedEventArgs e) => PlaceMarkers();
        private void PlaceMarkers()
        {
            var f = _fit;
            if (f == null || f.GoalKg <= f.RestKg) return;
            double width = Track.ActualWidth;
            Canvas.SetLeft(CursorDot, f.Position * width - 9);
            double left = Math.Max(0, f.Guide - 0.10);
            Canvas.SetLeft(Pacer, left * width);
            Pacer.Width = Math.Max(0, (Math.Min(1, f.Guide + 0.10) - left) * width);
            Deadzone.Width = width * Math.Max(0, Math.Min(1, (f.DeadzoneKg - f.RestKg) / (f.GoalKg - f.RestKg)));
        }

        private void ExplainFailure(LoadCellCalibration f)
        {
            string phase = f.DownstrokeProblem ? UpName.Text : DownName.Text;
            switch (f.Problem)
            {
                case Issue.RestTimeout:
                    ReviewTitle.Text = L("Не удалось определить усилие в покое", "Could not confirm the resting force");
                    ReviewText.Text = L("Полностью сними ногу с тормоза и нажми «Заново». Если BRAKE остаётся высоким, проверь Deadzone и Max Threshold.",
                        "Lift your foot off the brake and choose Restart. If BRAKE stays high, check Deadzone and Max Threshold.");
                    break;
                case Issue.Mismatch:
                    ReviewTitle.Text = L($"Нажатие {f.PressFactor:F4}   ·   Отпускание {f.ReleaseFactor:F4}",
                        $"Press {f.PressFactor:F4}   ·   Release {f.ReleaseFactor:F4}");
                    ReviewText.Text = L($"Разница {f.Detail:F4} превышает 0,035. Пройди оба этапа с одинаковой скоростью. Отключи эффекты педали.",
                        $"Difference {f.Detail:F4} exceeds 0.035. Match the pace in both directions. Turn off pedal effects.");
                    break;
                case Issue.Scatter:
                case Issue.Offset:
                    ReviewTitle.Text = phase + (f.Problem == Issue.Offset
                        ? L($"  ·  сдвиг {f.Detail:F1} п.п.", $"  ·  offset {f.Detail:F1} pp")
                        : L($"  ·  разброс {f.Detail:F1} п.п.", $"  ·  scatter {f.Detail:F1} pp"));
                    ReviewText.Text = L("Показания силы и BRAKE расходятся. Выбери Linear в Sim Input Mapping, отключи эффекты и повтори без рывков.",
                        "Force and BRAKE do not track consistently. Select Linear in Sim Input Mapping, turn off effects and repeat smoothly.");
                    break;
                case Issue.Coverage:
                    ReviewTitle.Text = phase + L($"  ·  после фильтрации осталось участков {f.Detail:F0} из {Sections}",
                        $"  ·  {f.Detail:F0} of {Sections} sections after filtering");
                    ReviewText.Text = L($"Для расчёта нужны {RequiredSections} участков. Пройди шкалу плавно, без резких скачков.",
                        $"{RequiredSections} sections are required. Sweep the entire range without sudden jumps.");
                    break;
                case Issue.Scale:
                    ReviewTitle.Text = L($"Коэффициент {f.Detail:F4} вне диапазона", $"Factor {f.Detail:F4} is outside the range");
                    ReviewText.Text = L("Проверь Sensor Ratio 100%, выбери Linear в Sim Input Mapping и повтори.",
                        "Check Sensor Ratio is 100%, select Linear in Sim Input Mapping and retry.");
                    break;
                case Issue.Gap:
                case Issue.Sensor:
                    ReviewTitle.Text = L("Прервалась передача данных", "Sensor readings interrupted");
                    ReviewText.Text = L("Проверь подключение. Оставь SimHub открытым до конца замера.",
                        "Check the connection. Keep SimHub open throughout calibration.");
                    break;
                default:
                    ReviewTitle.Text = L("Мало рабочего хода после мёртвой зоны", "Not enough range after the deadzone");
                    ReviewText.Text = L("Попробуй Max Threshold 15–30 кг и проверь Deadzone. Перед стартом убери ногу с тормоза.",
                        "Try Max Threshold 15–30 kg and check Deadzone. Start with your foot off the pedal.");
                    break;
            }
        }
    }
}
