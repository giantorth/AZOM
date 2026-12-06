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
                    Enum.TryParse(A(1), out MappingRejection why);
                    return A(0) + ": " + Rejection(why, A(2));
                default: return p.ToString();
            }
        }

        internal static string Problems(IEnumerable<ShareProblem> problems)
            => string.Join(Environment.NewLine, problems.OrderBy(p => p.IsError ? 0 : 1).Select(Problem));

        internal static string Rejection(MappingRejection why, string detail)
        {
            switch (why)
            {
                case MappingRejection.UnknownChannel: return Strings.Share_Reason_UnknownChannel;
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
        {
            if (d == null || !d.HasCanvas) return "—";
            var parts = new List<string>();
            parts.Add(d.Targets.Count > 0
                ? string.Join(", ", d.Targets.Select(DashboardDisplayInfo.DisplayName)) + " · " + d.CanvasText
                : string.Format(Strings.Share_DisplayAny, d.CanvasText));
            var also = d.AlsoFits;
            if (d.Targets.Count > 0 && also.Count > 0)
                parts.Add(string.Format(Strings.Share_AlsoFits, string.Join(", ", also.Select(DashboardDisplayInfo.DisplayName))));
            return string.Join(" · ", parts);
        }

        /// <summary>The connected display's name and how the dashboard fits it; "—" when
        /// nothing is connected.</summary>
        internal static string Fit(DashboardDisplayInfo? d, string? connected)
        {
            if (string.IsNullOrEmpty(connected)) return "—";
            string name = DashboardDisplayInfo.DisplayName(connected!);
            var fit = d?.FitFor(connected) ?? DisplayFit.Unknown;
            switch (fit)
            {
                case DisplayFit.Exact: return name + " · " + Strings.Share_FitExact;
                case DisplayFit.Compatible: return name + " · " + Strings.Share_FitCompatible;
                case DisplayFit.Incompatible: return name + " · " + Strings.Share_FitIncompatible;
                default: return name;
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
