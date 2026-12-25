using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Azom.Resources;

namespace Azom.UI
{
    /// <summary>
    /// Single-button calibration flow: send start, count an instruction down,
    /// then send stop after <see cref="Seconds"/>. One run per target on the UI
    /// thread, shared by every surface showing that target (the Pedals tab is on
    /// the plugin pane and on a device page): a start from a second surface joins
    /// the run instead of sending another cal-start. An Unload does not stop a
    /// run — every cal-start must be paired with its cal-stop, and the timer
    /// ends itself within <see cref="Seconds"/>.
    /// </summary>
    internal static class CalibrationCountdown
    {
        private const int Seconds = 5;

        private sealed class Run
        {
            internal readonly string Format;
            internal readonly List<(Button Button, TextBlock Status)> Views = new List<(Button, TextBlock)>();
            internal int Remaining = Seconds;

            internal Run(string format) { Format = format; }
        }

        // Per thread: a run's timer ticks on the dispatcher that started it.
        [ThreadStatic] private static Dictionary<string, Run>? t_runs;
        private static Dictionary<string, Run> Runs => t_runs ??= new Dictionary<string, Run>(StringComparer.Ordinal);

        internal static void Start(string target, Button button, TextBlock status,
            string instructionFormat, Action sendStart, Action sendStop)
        {
            var runs = Runs;
            if (runs.TryGetValue(target, out var running))
            {
                Join(running, button, status);
                return;
            }

            sendStart();
            var run = new Run(instructionFormat);
            runs[target] = run;
            Join(run, button, status);

            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            timer.Tick += (s, _) =>
            {
                if (--run.Remaining > 0)
                {
                    foreach (var v in run.Views) v.Status.Text = string.Format(run.Format, run.Remaining);
                    return;
                }
                ((DispatcherTimer)s!).Stop();
                runs.Remove(target);
                sendStop();
                foreach (var v in run.Views)
                {
                    v.Status.Text = Strings.Status_Done;
                    v.Button.IsEnabled = true;
                }
            };
            timer.Start();
        }

        private static void Join(Run run, Button button, TextBlock status)
        {
            foreach (var v in run.Views)
                if (ReferenceEquals(v.Button, button)) return;
            run.Views.Add((button, status));
            button.IsEnabled = false;
            status.Text = string.Format(run.Format, run.Remaining);
            status.Visibility = Visibility.Visible;
        }
    }
}
