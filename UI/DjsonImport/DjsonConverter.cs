using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Azom.Diagnostics;
using Newtonsoft.Json.Linq;

namespace Azom.UI.DjsonImport
{
    /// <summary>Outcome of one conversion.</summary>
    public sealed class ConversionResult
    {
        public bool Ok { get; set; }
        /// <summary>Why the conversion could not run at all. Empty on success — a
        /// successful conversion can still have dropped content, which is in the report.</summary>
        public string Error { get; set; } = "";
        /// <summary>The written <c>.mzdash</c>, once <see cref="Ok"/>.</summary>
        public string MzdashPath { get; set; } = "";
        public ConversionReport Report { get; set; } = new ConversionReport();
    }

    /// <summary>
    /// Runs the SimHub <c>.djson</c> → MOZA <c>.mzdash</c> pipeline.
    ///
    /// <para>Construct once and reuse: the channel reverse index and the font table are
    /// parsed from embedded resources in the constructor, which is worth doing once when
    /// converting a whole folder.</para>
    ///
    /// <para>Deliberately free of WPF and of any live-wheel dependency, so it can be driven
    /// from a test over the whole stock template corpus.</para>
    /// </summary>
    public sealed class DjsonConverter
    {
        private readonly ChannelResolver _channels;
        private readonly FontMap _fonts;

        public DjsonConverter(ChannelResolver channels)
        {
            _channels = channels;
            _fonts = new FontMap();
        }

        /// <summary>Target canvas. Defaults to the 780x248 of the W17/W18/W20 wheel
        /// displays; use <see cref="TargetDisplay"/> to take it from the connected
        /// hardware instead, which matters because the sizes differ a lot (CM2 is
        /// 1280x720, FSR V2 847x480, VGS 480x480).</summary>
        public int CanvasWidth { get; set; } = CanvasFitter.WheelWidth;
        public int CanvasHeight { get; set; } = CanvasFitter.WheelHeight;

        /// <summary>Fill the canvas, distorting a source of another shape, rather than
        /// keeping its aspect ratio with empty gutters.</summary>
        public bool StretchToFill { get; set; }

        /// <summary>Set the canvas from a display's reported <c>productType</c>
        /// (<c>"W17 Display"</c>, <c>"S09 Display"</c>, …). Returns false and leaves the
        /// canvas alone when the type isn't in <c>Data/DjsonDisplayMap.json</c>.</summary>
        public bool TargetDisplay(string? productType)
        {
            var canvas = DisplayCanvasMap.Resolve(productType, out bool known);
            if (!known)
            {
                _displayNote = string.IsNullOrWhiteSpace(productType)
                    ? $"no display connected — sized for the default {CanvasWidth}x{CanvasHeight}"
                    : $"'{productType}' is not a known display — sized for the default {CanvasWidth}x{CanvasHeight}";
                return false;
            }
            CanvasWidth = canvas.Width;
            CanvasHeight = canvas.Height;
            _displayNote = string.IsNullOrEmpty(canvas.Note)
                ? productType ?? "" : $"{canvas.Note} ({productType})";
            return true;
        }

        private string _displayNote = "";

        /// <summary>
        /// Decide which paged widgets get every page inlined: fewest pages first, while the
        /// running total stays under <see cref="MaxNodes"/>. A 4-page fuel module is cheap
        /// and high-payoff and gets in; a 29-page settings card placed 25 times would on its
        /// own push the dashboard past anything the wheel has been seen to load, and is
        /// held at its static page instead. Each decision is written to the report.
        /// </summary>
        private HashSet<string> ChoosePageExpansions(int current,
            Dictionary<string, PageExpansionCandidate> candidates, ConversionReport report,
            Func<HashSet<string>, int> measure)
        {
            var admitted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // The estimate only orders the attempts; every admission is measured.
            foreach (var c in candidates.Values.OrderBy(c => c.Pages).ThenBy(c => c.ExtraNodes))
            {
                admitted.Add(c.File);
                int actual = measure(admitted);
                if (actual <= MaxNodes) current = actual;
                else admitted.Remove(c.File);
                report.Notes.Add($"paged widget '{c.File}' ({c.Pages} pages): " + (actual <= MaxNodes
                    ? $"expanded — dashboard now {actual} nodes"
                    : $"held at one page — expanding it brings the dashboard to {actual} nodes, budget {MaxNodes}"));
            }
            if (candidates.Count > 0)
                report.Notes.Add($"node budget {MaxNodes}: {admitted.Count} of {candidates.Count} paged widgets expanded, {current} nodes");
            return admitted;
        }

        /// <summary>Bindings the wheel evaluates every frame. Grows with page expansion
        /// alongside the node count, and is the other plausible axis for the firmware
        /// lock-up — reported so a bisect can watch both.</summary>
        private static int CountBindings(IrDashboard dashboard)
        {
            int n = 0;
            void Walk(IrNode node)
            {
                n += node.Bindings.Count;
                foreach (var c in node.Children) Walk(c);
            }
            foreach (var s in dashboard.Screens) Walk(s);
            return n;
        }

        private static int CountNodes(IrDashboard dashboard, bool layers = true)
        {
            int n = 1; // the Window
            void Walk(IrNode node)
            {
                if (layers || node.Kind != IrKind.Layer) n++;
                foreach (var c in node.Children) Walk(c);
            }
            foreach (var s in dashboard.Screens) Walk(s);
            return n;
        }

        /// <summary>Dashboard Studio's shared image pool. When set, extracted images are
        /// copied there too so the editor can render them.</summary>
        public string? StudioImageRoot { get; set; }

        /// <summary>The SimHub install directory, for images a dashboard takes from
        /// SimHub's shared library (<c>library:Icons\ABS.png</c> → <c>ImageLibrary/Icons/ABS.png</c>).
        /// In-plugin this is where SimHub is running from; the CLI derives it from the
        /// input path or takes <c>--simhub</c>.</summary>
        public string? SimHubRoot { get; set; }

        /// <summary>The connected display's <c>idealDeviceInfos</c>, taken from the wheel's
        /// own configJson. Left null when no wheel is connected — Studio's built-in literal
        /// describes one specific wheel and must never be used as a stand-in.</summary>
        public JArray? IdealDeviceInfos { get; set; }

        /// <summary>Also write the conversion report beside the dashboard.</summary>
        public bool WriteReportFile { get; set; } = true;

        /// <summary>
        /// Let properties with no MOZA channel borrow a spare one, with SimHub publishing
        /// the value. On by default: SimHub has the data for almost every property a
        /// dashboard reads, so dropping those widgets loses content for no reason.
        ///
        /// <para>The caller must apply <see cref="ConversionReport.ChannelOverrides"/> as
        /// per-dashboard channel mappings — without that the borrowed channels carry their
        /// factory meaning and the widgets read the wrong thing.</para>
        /// </summary>
        public bool AllowChannelAllocation { get; set; } = true;

        /// <summary>SimHub's properties, to tell a dashboard's settings from its telemetry and to
        /// see what it shows now.</summary>
        public IPropertySource? Properties { get; set; }

        /// <summary>Where the script folders go that channel mappings refer to. Without one,
        /// JavaScript formulas aren't carried.</summary>
        public string? ScriptRoot { get; set; }

        /// <summary>
        /// The largest dashboard a wheel has been shown to load: a converted community
        /// dashboard at 817 nodes / 3.4 MB. The same dashboard fully expanded to 8006
        /// nodes / 41 MB uploaded fine and then locked the firmware — the display froze
        /// and the wheel stopped answering its own dashboard-switch button combos until
        /// the file was deleted. The real ceiling is somewhere between; nothing narrower
        /// has been measured.
        /// </summary>
        public const int DefaultMaxNodes = 817;

        /// <summary>
        /// Ceiling on emitted nodes that page expansion may grow the dashboard to.
        ///
        /// <para>Defaults to <see cref="DefaultMaxNodes"/>, the proven size — so a
        /// sub-dashboard's pages are only expanded when the result stays within what a
        /// wheel has actually been seen to run. Raise it to probe: the report gives the
        /// measured size at which each sub-dashboard was admitted or held, so a bisect
        /// against the hardware takes a handful of uploads. The Dashboard Studio schema
        /// cap (ids below 10000) is the hard upper bound.</para>
        /// </summary>
        public int MaxNodes { get; set; } = DefaultMaxNodes;

        /// <summary>The dashboard's formulas, or null when they can't be run here.</summary>
        private DashboardFormulas? OpenFormulas(string sourceDir, JObject root, ConversionReport report)
        {
            if (Properties == null || ScriptRoot == null) return null;
            try
            {
                var formulas = CreateFormulas(sourceDir, root);
                foreach (var p in formulas.Problems) report.Notes.Add(p);
                return formulas;
            }
            catch (Exception ex) when (ex is IOException || ex is BadImageFormatException || ex is TypeLoadException || ex is MissingMemberException)
            {
                MozaLog.Warn($"[AZOM] DjsonImport: SimHub's JavaScript engine can't be used: {ex.GetType().Name}: {ex.Message}");
                report.Notes.Add("this SimHub has no JavaScript engine AZOM can use, so JavaScript formulas are handed over unchanged");
                return null;
            }
        }

        // On its own, so the engine is only looked for in here.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private DashboardFormulas CreateFormulas(string sourceDir, JObject root) => new DashboardFormulas(sourceDir, SimHubRoot, Properties!, root);

        /// <summary>
        /// Convert one dashboard into <c>&lt;outputRoot&gt;/&lt;name&gt;/&lt;name&gt;.mzdash</c>,
        /// with its images under that folder's <c>Resource/MD5/</c>.
        ///
        /// <para>Accepts either a bare <c>.djson</c> or a <c>.simhubdash</c> bundle; the
        /// bundle is expanded to a temporary folder and converted from there, so widget
        /// includes and <c>.ressources</c> archives resolve as siblings exactly as they
        /// would in a SimHub install.</para>
        /// </summary>
        public ConversionResult Convert(string sourcePath, string outputRoot)
        {
            if (!SimhubDashBundle.IsBundle(sourcePath)) return ConvertDjson(sourcePath, outputRoot);

            var bundleResult = new ConversionResult();
            SimhubDashBundle? bundle = null;
            try
            {
                bundle = SimhubDashBundle.Open(sourcePath, bundleResult.Report);
            }
            catch (Exception ex)
            {
                bundleResult.Error = $"could not open bundle: {ex.Message}";
                MozaLog.Warn($"[AZOM] DjsonImport: bundle '{Path.GetFileName(sourcePath)}' failed: {ex}");
                return bundleResult;
            }

            using (bundle)
            {
                var result = ConvertDjson(bundle.MainDjsonPath, outputRoot);
                // Carry the bundle's own notes across and report the real source, not the
                // temporary folder the conversion actually read.
                result.Report.Notes.InsertRange(0, bundleResult.Report.Notes);
                result.Report.SourcePath = sourcePath;
                return result;
            }
        }

        private ConversionResult ConvertDjson(string djsonPath, string outputRoot)
        {
            var result = new ConversionResult();
            var report = result.Report;

            if (!File.Exists(djsonPath))
            {
                result.Error = $"'{djsonPath}' does not exist";
                return result;
            }

            string sourceDir = Path.GetDirectoryName(djsonPath) ?? ".";
            string rawName = Path.GetFileNameWithoutExtension(djsonPath);
            string name = MzdashWriter.SafeName(rawName);

            report.DashboardName = name;
            report.SourcePath = djsonPath;
            report.CanvasWidth = CanvasWidth;
            report.CanvasHeight = CanvasHeight;
            if (_displayNote.Length > 0) report.Notes.Add($"target display: {_displayNote}");
            if (!string.Equals(name, rawName, StringComparison.Ordinal))
                report.Notes.Add($"name '{rawName}' sanitised to '{name}' for the wheel's file paths");

            var (root, error) = DjsonReader.Load(djsonPath);
            if (root == null)
            {
                result.Error = $"could not parse: {error}";
                return result;
            }

            report.SourceWidth = DjsonReader.Num(root, "BaseWidth", 0);
            report.SourceHeight = DjsonReader.Num(root, "BaseHeight", 0);

            string outputDir = Path.Combine(outputRoot, name);

            try
            {
                using var images = ResourceExtractor.Extract(djsonPath, outputDir, StudioImageRoot, report, SimHubRoot);
                images.AddEmbedded(root);
                // Twice the size on screen keeps thin lines clean.
                if (report.SourceWidth > 0 && report.SourceHeight > 0)
                    images.PixelScale = 2 * Math.Min(CanvasWidth / report.SourceWidth, CanvasHeight / report.SourceHeight);
                var widgets = new WidgetSource(sourceDir);

                _channels.Formulas = OpenFormulas(sourceDir, root, report);

                // One pass over the dashboard, down to what can show on this canvas.
                (IrDashboard Dashboard, DjsonToIr Mapper, DashboardCarrier? Carrier) Pass(ConversionReport into, ISet<string>? expanded, ISet<string>? skipped)
                {
                    var carrier = AllowChannelAllocation ? new DashboardCarrier() : null;
                    _channels.Carrier = carrier;
                    var mapper = new DjsonToIr(new BindingTranslator(_channels, new NCalcToJs(_channels), images, into), _fonts, into, images, widgets)
                        { ExpandedWidgets = expanded, SkippedOverlays = skipped };
                    var made = mapper.Convert(root, name);
                    IrFlattener.Apply(made, carrier);
                    CanvasFitter.Fit(made, CanvasWidth, CanvasHeight, report.SourceWidth, report.SourceHeight, into, StretchToFill);
                    CanvasFitter.FillWithMaps(made);
                    int outside = report.SourceWidth > 0 ? IrFlattener.RemoveOffCanvas(made, CanvasWidth, CanvasHeight) : 0;
                    if (outside > 0) into.Notes.Add($"{outside} element(s) outside the canvas left out");
                    return (made, mapper, carrier);
                }
                int Elements(IrDashboard d) => CountNodes(d, layers: false);

                // First without what can be done without, then with as much of it as the node
                // budget takes, each addition measured: a paged widget in another only becomes
                // real once that one expands.
                var probe = Pass(new ConversionReport(), null, null);
                var skipped = new HashSet<string>(StringComparer.Ordinal);
                int size = Elements(probe.Dashboard);
                foreach (var overlay in probe.Mapper.Overlays.OrderByDescending(o => o.Value))
                {
                    if (size <= MaxNodes) break;
                    skipped.Add(overlay.Key);
                    size = Elements(Pass(new ConversionReport(), null, skipped).Dashboard);
                    report.Notes.Add($"overlay page '{overlay.Key}' ({overlay.Value} nodes on all pages) left out: with it the dashboard is over the budget of {MaxNodes} nodes");
                }

                var expanded = ChoosePageExpansions(size, probe.Mapper.PagedWidgets, report,
                    set => Elements(Pass(new ConversionReport(), set, skipped).Dashboard));

                // Earlier passes drew images this one may not need; only what it references goes
                // into the bundle.
                images.ResetReferences();
                var (dashboard, _, carrier) = Pass(report, expanded, skipped);
                if (CountNodes(dashboard) > MaxNodes / 2) IrFlattener.RemoveLayers(dashboard);
                images.KeepReferenced(dashboard);
                dashboard.ImageResources.AddRange(images.Resources);
                report.ScreenCount = dashboard.Screens.Count;

                if (dashboard.Screens.Count == 0)
                {
                    result.Error = "no convertible screens";
                    return result;
                }

                if (carrier != null)
                {
                    const string placeholder = "scripts";
                    var without = carrier.Assign(dashboard, _channels.Catalog, report.ChannelOverrides, placeholder, _channels.Formulas != null && ScriptRoot != null);
                    if (without.Count > 0)
                    {
                        report.Notes.Insert(0, $"every spare channel is in use — {without.Count} value(s) keep their fixed look:");
                        report.Notes.InsertRange(1, without.Take(40).Select(v => "  " + v.Label));
                    }
                    if (_channels.Formulas != null && ScriptRoot != null)
                        report.ScriptFolder = carrier.WriteScripts(ScriptRoot, placeholder, _channels.Formulas, report.ChannelOverrides, name) ?? "";
                }
                foreach (var url in DashboardCarrier.ChannelsOf(dashboard)) report.Channels.Add(url);
                report.NodeCount = CountNodes(dashboard);
                report.BindingCount = CountBindings(dashboard);
                if (report.NodeCount > MaxNodes)
                    report.Notes.Insert(0, $"{report.NodeCount} nodes are over the budget of {MaxNodes}");

                var writer = new MzdashWriter();
                var document = writer.Build(
                    dashboard, CanvasWidth, CanvasHeight, IdealDeviceInfos);
                if (writer.OverflowedNodes > 0)
                {
                    report.Notes.Add($"{writer.OverflowedNodes} node(s) dropped — a dashboard "
                                   + $"may hold at most {MzdashWriter.MaxElementId} elements");
                }

                string mzdashPath = Path.Combine(outputDir, name + ".mzdash");
                MzdashWriter.Save(document, mzdashPath);

                if (WriteReportFile)
                {
                    try { File.WriteAllText(Path.Combine(outputDir, name + ".conversion.txt"), report.ToText()); }
                    catch (Exception ex) { report.Notes.Add($"report file not written: {ex.Message}"); }
                }

                result.Ok = true;
                result.MzdashPath = mzdashPath;
                MozaLog.Info($"[AZOM] DjsonImport: converted '{rawName}' -> {mzdashPath} ({report.Summary()})");
            }
            catch (Exception ex)
            {
                result.Error = ex.Message;
                MozaLog.Warn($"[AZOM] DjsonImport: '{rawName}' failed: {ex}");
            }

            return result;
        }
    }
}
