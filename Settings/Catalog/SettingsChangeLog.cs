using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace Azom.Settings.Catalog
{
    /// <summary>One value a change replaced. Raw, so an undo restores it exactly.</summary>
    internal sealed class ChangedValue
    {
        public string Setting = "";
        public string Scope = "";
        public Guid Profile;
        public string ProfileName = "";
        /// <summary>Null when the profile had no value of its own.</summary>
        public JToken? Before;
        public JToken? After;
    }

    internal sealed class SettingsChange
    {
        public string Id = "";
        public DateTime TimeUtc;
        /// <summary>The change this one undid, or null.</summary>
        public string? Undoes;
        public List<ChangedValue> Values = new List<ChangedValue>();
    }

    /// <summary>The last changes, for undo. Kept for as long as SimHub runs.</summary>
    internal sealed class SettingsChangeLog
    {
        private const int Capacity = 100;
        private readonly object _lock = new object();
        private readonly LinkedList<SettingsChange> _changes = new LinkedList<SettingsChange>();
        private int _next = 1;

        public SettingsChange Add(List<ChangedValue> values, string? undoes = null)
        {
            lock (_lock)
            {
                var change = new SettingsChange { Id = "c" + _next++, TimeUtc = DateTime.UtcNow, Values = values, Undoes = undoes };
                _changes.AddFirst(change);
                if (_changes.Count > Capacity) _changes.RemoveLast();
                return change;
            }
        }

        public SettingsChange? Find(string id)
        {
            lock (_lock) return _changes.FirstOrDefault(c => c.Id == id);
        }

        /// <summary>Newest first.</summary>
        public List<SettingsChange> Recent(int count)
        {
            lock (_lock) return _changes.Take(count).ToList();
        }
    }
}
