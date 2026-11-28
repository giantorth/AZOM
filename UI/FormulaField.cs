using System;
using System.Collections.Generic;
using System.ComponentModel;
using SimHub.Plugins.OutputPlugins.Dash.TemplatingCommon;

namespace MozaPlugin.UI
{
    /// <summary>
    /// Bindable formula field for SettingsControl's <c>FormulaFieldTemplate</c>:
    /// a stored formula (bare SimHub property path, NCalc, or <c>js:</c>
    /// JavaScript) edited through the same dual-mode surface as the telemetry
    /// channel-mapper's ChannelMappingRow — pencil = inline searchable property
    /// list, ƒₓ = SimHub's own formula dialog (BindingEditor). Subclasses say
    /// where the formula is stored.
    /// </summary>
    internal abstract class FormulaFieldBase : INotifyPropertyChanged
    {
        /// <summary>The persisted formula ("" = none).</summary>
        protected abstract string StoredFormula { get; set; }

        /// <summary>Persist after <see cref="StoredFormula"/> changed.</summary>
        protected abstract void OnFormulaChanged();

        /// <summary>What an empty formula stands for, shown in its place (""
        /// = nothing). The editors open on it.</summary>
        public virtual string DefaultFormula => "";

        private string _label = "";
        /// <summary>The field's label, left of the formula.</summary>
        public string Label
        {
            get => _label;
            set
            {
                if (_label == value) return;
                _label = value ?? "";
                Raise(nameof(Label));
            }
        }

        /// <summary>Tooltip over the field row; null = none.</summary>
        public string? ToolTip { get; set; }

        /// <summary>Title the ƒₓ dialog shows for the field.</summary>
        public virtual string FormulaTitle => Label;

        /// <summary>Shared SimHub formula engine (<c>MozaPlugin.ChannelFormulaEngine</c>);
        /// null if engine construction failed, and ƒₓ then does nothing.</summary>
        public NCalcEngineBase? Engine { get; set; }

        /// <summary>Snapshot of every SimHub property name for the simple editor,
        /// whose ListBox binds <see cref="FilteredProperties"/>.</summary>
        public IReadOnlyList<string> AllProperties { get; set; } = Array.Empty<string>();

        /// <summary>The stored formula. The ƒₓ dialog edits it through
        /// <see cref="FormulaEditing.EditAsync"/>, opening on <see cref="DisplayFormula"/>.</summary>
        public string Formula
        {
            get => StoredFormula;
            set
            {
                var v = (value ?? "").Trim();
                if (StoredFormula == v) return;
                StoredFormula = v;
                Raise(nameof(Formula));
                Raise(nameof(DisplayFormula));
                OnFormulaChanged();
            }
        }

        /// <summary>The formula, or <see cref="DefaultFormula"/> when empty.</summary>
        public string DisplayFormula => Formula.Length == 0 ? DefaultFormula : Formula;

        /// <summary>Re-read <see cref="StoredFormula"/> after it changed underneath
        /// (a reseed onto other settings).</summary>
        public void Reload()
        {
            if (IsEditing) CancelEdit();
            Raise(nameof(Formula));
            Raise(nameof(DisplayFormula));
        }

        // ── Simple editor: inline searchable property list (pencil) ────────

        private const int MaxFilteredResults = 500;

        private IReadOnlyList<string> _filteredProperties = Array.Empty<string>();
        /// <summary>Live filtered subset of <see cref="AllProperties"/>.</summary>
        public IReadOnlyList<string> FilteredProperties
        {
            get => _filteredProperties;
            private set
            {
                _filteredProperties = value ?? Array.Empty<string>();
                Raise(nameof(FilteredProperties));
            }
        }

        private bool _isEditing;
        /// <summary>Drives the inline simple editor's visibility.</summary>
        public bool IsEditing
        {
            get => _isEditing;
            private set
            {
                if (_isEditing == value) return;
                _isEditing = value;
                Raise(nameof(IsEditing));
            }
        }

        private string _editFilter = "";
        /// <summary>Filter text in the simple editor: substring, ignore case,
        /// capped at <see cref="MaxFilteredResults"/>; empty = full list.</summary>
        public string EditFilter
        {
            get => _editFilter;
            set
            {
                var v = value ?? "";
                if (_editFilter == v) return;
                _editFilter = v;
                Raise(nameof(EditFilter));
                UpdateFilteredProperties();
            }
        }

        private string _pendingProperty = "";
        /// <summary>The simple editor's selection, applied on <see cref="CommitEdit"/>.</summary>
        public string PendingProperty
        {
            get => _pendingProperty;
            set
            {
                var v = value ?? "";
                if (_pendingProperty == v) return;
                _pendingProperty = v;
                Raise(nameof(PendingProperty));
            }
        }

        /// <summary>Open the simple editor on the full list, the shown formula selected.</summary>
        public void BeginEdit()
        {
            _editFilter = "";
            Raise(nameof(EditFilter));
            PendingProperty = DisplayFormula;
            UpdateFilteredProperties();
            IsEditing = true;
        }

        /// <summary>Apply the picked property and collapse the editor.</summary>
        public void CommitEdit()
        {
            Formula = PendingProperty;
            IsEditing = false;
        }

        /// <summary>Discard the selection and collapse the editor.</summary>
        public void CancelEdit()
        {
            PendingProperty = DisplayFormula;
            IsEditing = false;
        }

        private void UpdateFilteredProperties()
        {
            string query = _editFilter;
            var src = AllProperties;
            if (src == null || src.Count == 0)
            {
                FilteredProperties = Array.Empty<string>();
                return;
            }

            bool noFilter = string.IsNullOrEmpty(query);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list = new List<string>(Math.Min(src.Count, MaxFilteredResults));
            for (int i = 0; i < src.Count; i++)
            {
                var p = src[i];
                if (string.IsNullOrEmpty(p)) continue;
                if (!noFilter && p.IndexOf(query, StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (!seen.Add(p)) continue;
                list.Add(p);
                if (list.Count >= MaxFilteredResults) break;
            }
            FilteredProperties = list;
        }

        public event PropertyChangedEventHandler? PropertyChanged;
        protected void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    /// <summary>A <see cref="FormulaFieldBase"/> stored through delegates.</summary>
    internal sealed class FormulaField : FormulaFieldBase
    {
        private readonly Func<string> _get;
        private readonly Action<string> _set;
        private readonly string _default;

        /// <param name="get">The stored formula ("" = none).</param>
        /// <param name="set">Store and persist it.</param>
        /// <param name="defaultFormula">What an empty formula stands for.</param>
        public FormulaField(Func<string> get, Action<string> set, string defaultFormula = "")
        {
            _get = get ?? throw new ArgumentNullException(nameof(get));
            _set = set ?? throw new ArgumentNullException(nameof(set));
            _default = defaultFormula ?? "";
        }

        public override string DefaultFormula => _default;

        protected override string StoredFormula
        {
            get => _get() ?? "";
            set => _set(value);
        }

        // _set persists.
        protected override void OnFormulaChanged() { }
    }
}
