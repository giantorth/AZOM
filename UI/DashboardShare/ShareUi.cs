using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Media.Imaging;
using Azom.Resources;

namespace Azom.UI.DashboardShare
{
    /// <summary>Presentation for the share dialogs: localized text for the codes the
    /// bundle core reports, and preview images.</summary>
    internal static class ShareUi
    {
        internal static string Problem(ShareProblem p)
        {
            string A(int i) => i < p.Args.Length ? p.Args[i] : "";
            switch (p.Code)
            {
                case ShareProblemCode.NotBundle: return Strings.Share_Err_NotBundle;
                case ShareProblemCode.TooLarge: return Strings.Share_Err_TooLarge;
                case ShareProblemCode.NewerFormat: return string.Format(Strings.Share_Err_NewerFormat, A(0));
                case ShareProblemCode.BadEntry: return string.Format(Strings.Share_Err_BadEntry, A(0));
                case ShareProblemCode.BadManifest: return Strings.Share_Err_BadManifest;
                case ShareProblemCode.BadName: return Strings.Share_Err_BadName;
                case ShareProblemCode.BadField: return string.Format(Strings.Share_Err_BadField, FieldLabel(A(0)));
                case ShareProblemCode.BadLicense: return string.Format(Strings.Share_Err_BadLicense, A(0));
                case ShareProblemCode.BadMzdash: return Strings.Share_Err_BadMzdash;
                case ShareProblemCode.TooManyNodes: return string.Format(Strings.Share_Err_TooManyNodes, A(0), A(1));
                case ShareProblemCode.ImageMissing: return string.Format(Strings.Share_Err_ImageMissing, A(0));
                case ShareProblemCode.ImageExtra: return string.Format(Strings.Share_Err_ImageExtra, A(0));
                case ShareProblemCode.ImageBad: return string.Format(Strings.Share_Err_ImageBad, A(0));
                case ShareProblemCode.PreviewBad: return string.Format(Strings.Share_Err_PreviewBad, A(0));
                case ShareProblemCode.UnknownChannels: return string.Format(Strings.Share_Warn_UnknownChannels, A(0));
                case ShareProblemCode.MappingRejected:
                    // A reason this build doesn't know (an older or newer validator's) as sent.
                    return A(0) + ": " + (Enum.TryParse(A(1), out MappingRejection why) && Enum.IsDefined(typeof(MappingRejection), why)
                        ? Rejection(why, A(2)) : A(1));
                default: return p.ToString();
            }
        }

        internal static string Problems(IEnumerable<ShareProblem> problems)
            => string.Join(Environment.NewLine, problems.OrderBy(p => p.IsError ? 0 : 1).Select(Problem));

        internal static string Rejection(MappingRejection why, string detail)
        {
            switch (why)
            {
                case MappingRejection.NotUsed: return Strings.Share_Reason_NotUsed;
                case MappingRejection.Empty: return Strings.Share_Reason_Empty;
                case MappingRejection.TooLong: return string.Format(Strings.Share_Reason_TooLong, ShareFormulaPolicy.MaxLength);
                case MappingRejection.Javascript: return Strings.Share_Reason_Javascript;
                case MappingRejection.Character: return Strings.Share_Reason_Character;
                default: return string.Format(Strings.Share_Reason_Function, detail);
            }
        }

        private static string FieldLabel(string field)
        {
            switch (field)
            {
                case "author": return Strings.Label_ShareAuthor;
                case "description": return Strings.Label_ShareDescription;
                case "tags": return Strings.Label_ShareTags;
                default: return field;
            }
        }

        /// <summary>"CS Pro, Mustang GTD · 780×248 · also fits KS Pro", or "Any 780×248
        /// display" when the file names no target.</summary>
        internal static string Display(DashboardDisplayInfo? d)
            => d == null || !d.HasCanvas ? "—" : Display(d.Targets, d.AlsoFits, d.CanvasText);

        /// <summary>The same line for a catalog entry, which carries the labels precomputed.</summary>
        internal static string Display(ShareCatalogEntry e)
            => e.Width <= 0 || e.Height <= 0 ? "—"
               : Display(e.Targets, e.Fits.Where(f => !e.Targets.Contains(f, StringComparer.OrdinalIgnoreCase)).ToList(),
                         $"{e.Width}\u00D7{e.Height}");

        private static string Display(IReadOnlyList<string> targets, IReadOnlyList<string> alsoFits, string canvas)
        {
            var parts = new List<string>();
            parts.Add(targets.Count > 0
                ? string.Join(", ", targets.Select(DashboardDisplayInfo.DisplayName)) + " \u00B7 " + canvas
                : string.Format(Strings.Share_DisplayAny, canvas));
            if (targets.Count > 0 && alsoFits.Count > 0)
                parts.Add(string.Format(Strings.Share_AlsoFits, string.Join(", ", alsoFits.Select(DashboardDisplayInfo.DisplayName))));
            return string.Join(" \u00B7 ", parts);
        }

        /// <summary>The connected display's name and how the dashboard fits it; "—" when
        /// nothing is connected.</summary>
        internal static string Fit(DashboardDisplayInfo? d, string? connected)
            => Fit(connected, d?.FitFor(connected) ?? DisplayFit.Unknown);

        internal static string Fit(string? connected, DisplayFit fit)
        {
            if (string.IsNullOrEmpty(connected)) return "—";
            string name = DashboardDisplayInfo.DisplayName(connected!);
            switch (fit)
            {
                case DisplayFit.Exact: return name + " \u00B7 " + Strings.Share_FitExact;
                case DisplayFit.Compatible: return name + " \u00B7 " + Strings.Share_FitCompatible;
                case DisplayFit.Incompatible: return name + " \u00B7 " + Strings.Share_FitIncompatible;
                default: return name;
            }
        }

        /// <summary>Why a call to the share service failed, for a status line.</summary>
        internal static string CallError<T>(ShareCallResult<T> r)
        {
            switch (r.Error)
            {
                case ShareCallError.Network:
                case ShareCallError.EdgeBlocked: return Strings.Share_Net_Unreachable;
                case ShareCallError.RateLimited: return Strings.Share_Net_RateLimited;
                case ShareCallError.TooLarge: return Strings.Share_Err_TooLarge;
                case ShareCallError.Forbidden: return Strings.Share_Net_Forbidden;
                case ShareCallError.BadContent: return Strings.Share_Net_BadDownload;
                default: return string.Format(Strings.Share_Net_Server, r.Status);
            }
        }

        /// <summary>A submission's state, as its owner reads it.</summary>
        internal static string State(string state)
        {
            switch (state)
            {
                case "validating": return Strings.Share_State_Validating;
                case "review": return Strings.Share_State_Review;
                case "publishing": return Strings.Share_State_Publishing;
                case "published": return Strings.Share_State_Published;
                case "withdrawing": return Strings.Share_State_Withdrawing;
                case "withdrawn": return Strings.Share_State_Withdrawn;
                case "rejected": return Strings.Share_State_Rejected;
                case "failed": return Strings.Share_State_Failed;
                default: return state;
            }
        }

        /// <summary>Why a submission was refused, or what it became: the maintainer's
        /// reason, the validator's findings, or the copy it duplicates.</summary>
        internal static string SubmissionDetail(ShareSubmission s)
        {
            if (s.State == "published" && s.Version.HasValue) return string.Format(Strings.Share_PublishedVersion, s.Version.Value);
            if (s.State != "rejected") return "";
            if (!string.IsNullOrEmpty(s.Reason)) return s.Reason!;
            if (s.Problems.Count > 0)
                return string.Join("; ", s.Problems.Select(p => Enum.TryParse(p.Code, out ShareProblemCode code)
                    ? Problem(new ShareProblem(code, p.Args)) : p.Code));
            switch (s.Duplicate)
            {
                case "published": return Strings.Share_Dup_Published;
                case "pending": return Strings.Share_Dup_Pending;
                case "factory": return Strings.Share_Dup_Factory;
                case "unchanged": return Strings.Share_Dup_Unchanged;
                default: return "";
            }
        }

        internal static string Contents(int nodes, int images, int previews)
            => string.Format(Strings.Share_Contents, nodes, images, previews);
    
        /// <summary>A preview PNG as an image source, or null when it won't decode.</summary>
        internal static BitmapSource? Preview(byte[]? png)
        {
            if (png == null) return null;
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = new MemoryStream(png);
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            }
            catch (Exception ex)
            {
                MozaLog.Debug($"[AZOM] Share: preview not shown: {ex.Message}");
                return null;
            }
        }
    }
}
