using System;
using System.Collections.Generic;
using System.Linq;
using SimHub.Plugins.ProfilesCommon;

namespace Azom.Settings
{
    /// <summary>Pairs profiles across two lists when settings move between them.</summary>
    internal static class ProfileTwins
    {
        /// <summary>
        /// Pair each included source with its twin in <paramref name="targets"/>: the
        /// same ProfileId, else the one still-unpaired target with the same name. A
        /// source with neither gets <paramref name="newTwin"/>, added to the targets.
        /// </summary>
        internal static List<KeyValuePair<TFrom, TTo>> Pair<TFrom, TTo>(
            IEnumerable<TFrom> sources, IList<TTo> targets,
            Func<TFrom, bool> include, Func<TFrom, TTo> newTwin, out int added)
            where TFrom : class, IProfile
            where TTo : class, IProfile
        {
            var pairs = new List<KeyValuePair<TFrom, TTo>>();
            var unmatched = targets.Where(t => t != null).ToList();
            var byName = new List<TFrom>();
            foreach (var src in sources)
            {
                if (src == null || !include(src)) continue;
                int i = unmatched.FindIndex(t => t.ProfileId == src.ProfileId);
                if (i < 0) { byName.Add(src); continue; }
                pairs.Add(new KeyValuePair<TFrom, TTo>(src, unmatched[i]));
                unmatched.RemoveAt(i);
            }

            added = 0;
            foreach (var src in byName)
            {
                var named = unmatched.Where(t => string.Equals(t.Name, src.Name, StringComparison.OrdinalIgnoreCase)).ToList();
                TTo twin;
                if (named.Count == 1)
                {
                    twin = named[0];
                    unmatched.Remove(twin);
                }
                else
                {
                    twin = newTwin(src);
                    targets.Add(twin);
                    added++;
                }
                pairs.Add(new KeyValuePair<TFrom, TTo>(src, twin));
            }
            return pairs;
        }
    }
}
