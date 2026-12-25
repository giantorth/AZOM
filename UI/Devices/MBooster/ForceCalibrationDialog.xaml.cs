using System;
using System.Windows;
using Azom.Resources;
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
        private string? _error;
        private LoadCellCalibration? _fit;
        private double _brake, _threshold;
        private readonly Brush Bright, Go, Attention, Dim, Normal;

        public ForceCalibrationDialog()
        {
            InitializeComponent();
            Bright = (Brush)FindResource("CyanBrush");
            Go = (Brush)FindResource("GreenBrush");
            Attention = (Brush)FindResource("AmberBrush");
            Dim = (Brush)FindResource("BorderBrightBrush");
            Normal = (Brush)FindResource("TextDimBrush");
            for (int i = 0; i < LoadCellCalibration.Sections; i++)
            {
                UpBands.Children.Add(Band());
                DownBands.Children.Add(Band());
            }
            Title = $"mBooster — {Strings.Option_Brake} · {Strings.Section_Calibration}";
            Heading.Title = $"{Strings.Option_Brake} · {Strings.Section_Calibration}";
            CancelButton.Content = Strings.Button_Cancel;
            RetryButton.Content = Strings.LoadCell_Restart;
            UpName.Text = Strings.Option_BiteTriggerPress;
            DownName.Text = Strings.Option_BiteTriggerRelease;
            GoalText.Text = string.Format(Strings.LoadCell_Goal, Required, RequiredSections, Sections);
            Waiting();
        }

        private Border Band() => new Border { Height = 9, CornerRadius = new CornerRadius(2),
            Background = Dim, Margin = new Thickness(2, 0, 2, 0) };
        private static string Kg(double value) => $"{value:F1} kg";
        private void CancelClick(object sender, RoutedEventArgs e) => Close();
        private void RestartClick(object sender, RoutedEventArgs e) => Retry?.Invoke();
        private void CommitClick(object sender, RoutedEventArgs e)
        {
            if (_fit?.Phase == Phase.More) More?.Invoke();
            else if (_fit?.Phase == Phase.Result) Accept?.Invoke();
        }

        internal void Waiting()
        {
            _error = null;
            _fit = null;
            Paint();
        }

        internal void Stop(string message)
        {
            _error = message;
            Paint();
        }

        internal void UpdateReading(LoadCellCalibration fit, double brake, double threshold)
        {
            _fit = fit;
            _brake = brake;
            _threshold = threshold;
            _error = null;
            Paint();
        }

        private void Paint()
        {
            var f = _fit;
            bool failed = _error != null || f?.Phase == Phase.Failed;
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
            TotalText.Text = string.Format(Strings.LoadCell_Totals, total, used);
            if (failed)
            {
                ActionTitle.Text = Strings.LoadCell_Stopped;
                ActionText.Text = Strings.LoadCell_Rest;
                ReviewTitle.Text = _error == null && f != null ? FailureDetail(f) : Strings.Option_Brake;
                ReviewText.Text = _error ?? FailureHint(f!.Problem);
                return;
            }
            if (f?.Phase == Phase.Result)
            {
                bool enable = f.Factor != 10000;
                string state = enable ? Strings.Option_On : Strings.Option_Off;
                ActionTitle.Text = Strings.Status_Done;
                ActionText.Text = $"{Strings.LoadCell_Compensation} · {state}";
                ReviewTitle.Text = $"{Strings.LoadCell_Factor}   {f.Factor / 10000m:F4}";
                ReviewText.Text = $"{UpName.Text} {f.PressFactor:F4}   ·   {DownName.Text} {f.ReleaseFactor:F4}\n" +
                    $"{Strings.LoadCell_Effective}   {_threshold * f.Factor / 10000:F2} kg";
                CommitButton.Content = $"{Strings.Label_Save} · {state}";
                return;
            }
            if (f?.Phase == Phase.More)
            {
                CommitButton.Content = Strings.LoadCell_Continue;
                ActionTitle.Text = f.Problem == Issue.Stalled ? Strings.LoadCell_Paused : Strings.LoadCell_More;
                ActionText.Text = Strings.LoadCell_Keep;
                var pass = f.DownstrokeProblem ? f.Press : f.Release;
                var phase = f.DownstrokeProblem ? UpName.Text : DownName.Text;
                ReviewTitle.Text = phase + " · " + (f.Problem == Issue.Samples
                    ? $"{Strings.LoadCell_Samples} {pass.Count}/{Required}"
                    : $"{Strings.LoadCell_Sections} {pass.Bands}/{RequiredSections}");
                ReviewText.Text = string.Format(Strings.LoadCell_Follow, Seconds);
                return;
            }

            LiveKg.Text = f == null ? "—" : Kg(f.CurrentKg);
            LiveBrake.Text = Strings.Label_Brake + (f == null ? "  —" : $"  {_brake:F1}%");
            bool rest = f == null || f.Phase == Phase.Rest;
            Scale.Visibility = rest ? Visibility.Hidden : Visibility.Visible;
            ScaleLeft.Text = rest ? "" : Kg(f!.RestKg);
            ScaleRight.Text = rest ? "" : Kg(f!.GoalKg);
            Coach.Foreground = Go;
            if (rest)
            {
                ActionTitle.Text = Strings.LoadCell_Rest;
                ActionText.Text = Strings.LoadCell_Wait;
                Coach.Foreground = f?.RestOutputHigh == true ? Attention : Go;
                Coach.Text = f?.RestOutputHigh == true ? Strings.LoadCell_RestHigh : Strings.LoadCell_Checking;
                return;
            }
            string goal = string.Format(Strings.LoadCell_Press, Kg(f!.GoalKg));
            string pace = string.Format(Strings.LoadCell_Follow, Seconds);
            if (f.Phase == Phase.Countdown)
            {
                ActionTitle.Text = Strings.LoadCell_Rest + (f.CountdownLeft > 0 ? $"    {f.CountdownLeft}" : "");
                ActionText.Text = string.Format(Strings.LoadCell_Target, Kg(f.GoalKg), Seconds);
                Coach.Text = Strings.LoadCell_Wait;
                PlaceMarkers();
                return;
            }
            bool press = f.Phase == Phase.Press;
            ActionTitle.Text = press ? goal : Strings.LoadCell_Release;
            ActionText.Text = pace;
            if (f.ReturningToRest) Coach.Text = Strings.LoadCell_Rest;
            else if (f.IdleWarning > 0)
            {
                Coach.Foreground = Attention;
                Coach.Text = ActionTitle.Text + " · " + string.Format(Strings.LoadCell_Pause, f.IdleWarning);
            }
            else if (!press && f.InDeadzone) Coach.Text = Strings.LoadCell_Rest;
            else if (f.TooFast)
            {
                Coach.Foreground = Attention;
                Coach.Text = Strings.LoadCell_Slow;
            }
            else if (press && f.InDeadzone) Coach.Text = Strings.LoadCell_Deadzone;
            else if (!f.Moving || Math.Abs(f.Guide - f.Position) > 0.105)
            {
                bool ahead = press ? f.Position > f.Guide : f.Position < f.Guide;
                Coach.Text = ahead ? Strings.LoadCell_Slow : ActionTitle.Text;
            }
            else Coach.Text = Strings.LoadCell_Good;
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
            value.Text = (ready ? "✓  " : "") + $"{Strings.LoadCell_Samples} {n}  ·  {bands}/{Sections}";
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

        private string FailureDetail(LoadCellCalibration f)
        {
            string phase = f.DownstrokeProblem ? UpName.Text : DownName.Text;
            switch (f.Problem)
            {
                case Issue.Mismatch:
                    return $"{UpName.Text} {f.PressFactor:F4}   ·   {DownName.Text} {f.ReleaseFactor:F4}";
                case Issue.Coverage:
                    return $"{phase} · {Strings.LoadCell_Sections} {f.Detail:F0}/{RequiredSections}";
                case Issue.Scale:
                    return $"{Strings.LoadCell_Factor} {f.Detail:F4}";
                case Issue.Scatter:
                case Issue.Offset:
                    return $"{phase} · Δ {f.Detail:F1}%";
                default: return Strings.Option_Brake;
            }
        }

        private static string FailureHint(Issue issue) => issue switch
        {
            Issue.RestTimeout => Strings.LoadCell_RestHigh,
            Issue.Mismatch => Strings.LoadCell_Mismatch,
            Issue.Scatter or Issue.Offset or Issue.Scale => Strings.LoadCell_Linear,
            Issue.Coverage or Issue.Samples => string.Format(Strings.LoadCell_Follow, Seconds),
            Issue.Sensor or Issue.Gap => Strings.LoadCell_Signal,
            _ => Strings.LoadCell_Range
        };
    }
}
