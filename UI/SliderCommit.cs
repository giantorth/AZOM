using System;
using System.Windows.Controls;

namespace Azom.UI
{
    /// <summary>
    /// The body every settings-slider handler shares: drop the event while a refresh
    /// holds the surface's suppressor, round the value, paint its value box, commit it
    /// to the data model and device, then queue a settings save. The commit lambda
    /// names the data field and the device command.
    /// </summary>
    internal sealed class SliderCommit
    {
        private readonly EventSuppressor _suppressor;
        private readonly Action _save;

        public SliderCommit(EventSuppressor suppressor, Action save)
        {
            _suppressor = suppressor;
            _save = save;
        }

        public void Int(double newValue, TextBox label, string suffix, Action<int> commit)
        {
            if (_suppressor.Suppressed) return;
            int v = (int)Math.Round(newValue);
            label.Text = $"{v}{suffix}";
            commit(v);
            _save();
        }

        /// <summary>A hidden data-store slider behind a curve or EQ editor: no value box.</summary>
        public void Int(double newValue, Action<int> commit) => Data(newValue, 0, v => commit((int)v));

        /// <summary>A data-store slider kept to <paramref name="decimals"/> places.</summary>
        public void Data(double newValue, int decimals, Action<double> commit)
        {
            if (_suppressor.Suppressed) return;
            commit(Math.Round(newValue, decimals));
            _save();
        }

        /// <summary>One of a min/max pair: clamped against the sibling bound, bouncing the
        /// slider back without re-firing its handler.</summary>
        public void MinMax(double newValue, Slider self, int otherBound, bool isMin, TextBox label, Action<int> commit)
        {
            if (_suppressor.Suppressed) return;
            int v = (int)Math.Round(newValue);
            if (isMin ? v > otherBound : v < otherBound)
            {
                v = otherBound;
                using (_suppressor.Begin()) self.Value = v;
            }
            label.Text = $"{v}%";
            commit(v);
            _save();
        }
    }
}
