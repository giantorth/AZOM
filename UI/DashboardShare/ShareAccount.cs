using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;

namespace Azom.UI.DashboardShare
{
    /// <summary>One dashboard this PC submitted, and where it last stood.</summary>
    internal sealed class ShareSubmission
    {
        public string Sid { get; set; } = "";
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        /// <summary>What the library calls it here, when it was published under another name.</summary>
        public string? LocalName { get; set; }
        public DateTime Submitted { get; set; }
        public string State { get; set; } = "";
        public int? Version { get; set; }
        public string? Reason { get; set; }
        public string? Duplicate { get; set; }
        /// <summary>The validator's findings, as code + args (localized when shown).</summary>
        public List<ShareProblemRecord> Problems { get; set; } = new List<ShareProblemRecord>();

        /// <summary>Nothing more will happen to it on the service's side. Published isn't: it can
        /// be withdrawn. A validator refusal (no reason) isn't: the maintainer can revalidate it.</summary>
        [JsonIgnore]
        public bool Final => State == "withdrawn" || (State == "rejected" && !string.IsNullOrEmpty(Reason));
    }

    internal sealed class ShareProblemRecord
    {
        public string Code { get; set; } = "";
        public string[] Args { get; set; } = Array.Empty<string>();
    }

    /// <summary>
    /// The owner tokens for dashboards published from this PC, its submission history, and
    /// the dashboards it likes.
    ///
    /// <para>Kept in its own file, not the settings: the settings ride along in every bug
    /// report, and an owner token is the only proof of ownership the catalog accepts.
    /// Tokens are DPAPI-protected for the current Windows user.</para>
    /// </summary>
    internal static class ShareAccount
    {
        private static readonly object s_gate = new object();
        private static readonly byte[] s_entropy = Encoding.UTF8.GetBytes("AZOM dashboard owner token");
        private const int MaxSubmissions = 50;

        private sealed class Doc
        {
            /// <summary>Dashboard id → DPAPI-protected token, base64.</summary>
            public Dictionary<string, string> Owned { get; set; } = new Dictionary<string, string>();
            public List<ShareSubmission> Submissions { get; set; } = new List<ShareSubmission>();
            /// <summary>DPAPI-protected random token the likes are counted under, base64.</summary>
            public string? Voter { get; set; }
            public List<string> Liked { get; set; } = new List<string>();
        }

        private static string FilePath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            AzomPlugin.LocalDataFolder, "share-account.json");

        internal static string? TokenFor(string id)
        {
            lock (s_gate)
            {
                if (!Load().Owned.TryGetValue(id, out var sealedToken)) return null;
                try
                {
                    return Unseal(sealedToken);
                }
                catch (Exception ex)
                {
                    // Another Windows user, or a profile restored elsewhere: unusable here.
                    MozaLog.Warn($"[AZOM] Share: owner token for {id} cannot be read: {ex.Message}");
                    return null;
                }
            }
        }

        private static string Seal(string token) => Convert.ToBase64String(
            ProtectedData.Protect(Encoding.UTF8.GetBytes(token), s_entropy, DataProtectionScope.CurrentUser));

        private static string Unseal(string sealedToken) => Encoding.UTF8.GetString(
            ProtectedData.Unprotect(Convert.FromBase64String(sealedToken), s_entropy, DataProtectionScope.CurrentUser));

        internal static bool Owns(string id) => TokenFor(id) != null;

        internal static void Remember(string id, string token)
        {
            lock (s_gate)
            {
                var doc = Load();
                doc.Owned[id] = Seal(token);
                Save(doc);
            }
        }

        /// <summary>The token this PC likes with, created on first use.</summary>
        internal static string VoterToken()
        {
            lock (s_gate)
            {
                var doc = Load();
                if (!string.IsNullOrEmpty(doc.Voter))
                {
                    try { return Unseal(doc.Voter!); }
                    catch (Exception ex) { MozaLog.Warn($"[AZOM] Share: voter token cannot be read, starting a new one: {ex.Message}"); }
                }
                var bytes = new byte[32];
                using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
                string token = ShareBundleFormat.Hex(bytes);
                doc.Voter = Seal(token);
                // Likes given under a lost token can't be taken back from here.
                doc.Liked.Clear();
                Save(doc);
                return token;
            }
        }

        internal static HashSet<string> Liked()
        {
            lock (s_gate) return new HashSet<string>(Load().Liked, StringComparer.Ordinal);
        }

        internal static void SetLiked(string id, bool liked)
        {
            lock (s_gate)
            {
                var doc = Load();
                doc.Liked.RemoveAll(x => x == id);
                if (liked) doc.Liked.Add(id);
                Save(doc);
            }
        }

        internal static IReadOnlyList<ShareSubmission> Submissions()
        {
            lock (s_gate) return Load().Submissions.OrderByDescending(s => s.Submitted).ToList();
        }

        /// <summary>What the list shows: per dashboard the latest submission, and the version
        /// still published when that's an earlier one.</summary>
        internal static IReadOnlyList<ShareSubmission> CurrentSubmissions()
            => Submissions().GroupBy(s => s.Id).SelectMany(g =>
            {
                var latest = g.First();
                var live = g.FirstOrDefault(s => s.State == "published" || s.State == "withdrawing");
                return live == null || live == latest ? new[] { latest } : new[] { latest, live };
            }).ToList();

        /// <summary>Move every published version to <paramref name="state"/>: withdrawing once a
        /// withdrawal is accepted, withdrawn once the dashboard is gone.</summary>
        internal static void MarkWithdrawn(string id, string state)
        {
            lock (s_gate)
            {
                var doc = Load();
                foreach (var s in doc.Submissions.Where(s => s.Id == id && (s.State == "published" || s.State == "withdrawing")))
                    s.State = state;
                Save(doc);
            }
        }

        internal static void AddSubmission(ShareSubmission submission)
        {
            lock (s_gate)
            {
                var doc = Load();
                doc.Submissions.RemoveAll(s => s.Sid == submission.Sid);
                doc.Submissions.Add(submission);
                doc.Submissions = doc.Submissions.OrderByDescending(s => s.Submitted).Take(MaxSubmissions).ToList();
                Save(doc);
            }
        }

        internal static void Update(SubmissionStatus status)
        {
            lock (s_gate)
            {
                var doc = Load();
                var s = doc.Submissions.FirstOrDefault(x => x.Sid == status.Sid);
                if (s == null) return;
                s.State = status.State;
                s.Version = status.Version;
                s.Reason = status.Reason;
                s.Duplicate = status.Duplicate;
                s.Problems = status.Problems.Select(p => new ShareProblemRecord { Code = p.Code.ToString(), Args = p.Args }).ToList();
                Save(doc);
            }
        }

        /// <summary>
        /// The catalog id a new export should update rather than duplicate: the id the
        /// dashboard was installed from (its sidecar), else the latest submission of a
        /// dashboard with the same name — and only if this PC holds that id's token.
        /// </summary>
        internal static string? UpdateTargetFor(string name, string? sidecarId)
        {
            if (!string.IsNullOrEmpty(sidecarId) && Owns(sidecarId!)) return sidecarId;
            foreach (var s in Submissions())
                if (string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase) && Owns(s.Id)) return s.Id;
            return null;
        }

        private static Doc Load()
        {
            try
            {
                if (!File.Exists(FilePath)) return new Doc();
                return JsonConvert.DeserializeObject<Doc>(File.ReadAllText(FilePath)) ?? new Doc();
            }
            catch (Exception ex)
            {
                // Owner tokens can't be re-issued: set the damaged file aside rather than
                // let the next save overwrite it.
                string aside = FilePath + ".unreadable-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss");
                try { File.Move(FilePath, aside); } catch { /* left in place; next save still overwrites */ }
                MozaLog.Warn($"[AZOM] Share: {FilePath} unreadable ({ex.Message}); moved to {aside}");
                return new Doc();
            }
        }

        private static void Save(Doc doc)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonConvert.SerializeObject(doc, Formatting.Indented));
            if (File.Exists(FilePath)) File.Replace(tmp, FilePath, null);
            else File.Move(tmp, FilePath);
        }
    }
}
