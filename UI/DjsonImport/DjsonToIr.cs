using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace Azom.UI.DjsonImport
{
    /// <summary>A widget whose page is chosen by a bound selector, and what inlining
    /// every page as its own layer would add to the output.</summary>
    public sealed class PageExpansionCandidate
    {
        public string File { get; set; } = "";
        public int Pages { get; set; }
        /// <summary>Nodes added beyond the single static page, summed over instances.
        /// Widgets nested inside those pages are counted as one item each, so this
        /// undercounts a little — enough for budgeting, not for the id cap.</summary>
        public int ExtraNodes { get; set; }
    }

    /// <summary>
    /// Maps SimHub's item tree onto the format-neutral <see cref="IrNode"/> tree.
    ///
    /// <para>Layer children carry <b>absolute</b> screen coordinates in <c>.djson</c> — a
    /// layer's own Left/Top is just the bounding box of its children, not an origin. That
    /// matches mzdash, whose <c>Layer.qml</c> has no geometry at all, so coordinates pass
    /// through untouched and only <c>Repetitions</c> needs an offset applied.</para>
    /// </summary>
    public sealed class DjsonToIr
    {
        private readonly BindingTranslator _bindings;
        private readonly FontMap _fonts;
        private readonly ConversionReport _report;
        private readonly ImageSet _images;
        private readonly WidgetSource _widgets;

        /// <summary>Guards against a widget cycle (A includes B includes A), which would
        /// otherwise recurse until the stack gives out.</summary>
        private readonly HashSet<string> _widgetStack =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private static readonly System.Text.RegularExpressions.Regex s_returned =
            new System.Text.RegularExpressions.Regex(@"return\s*\(?\s*(\d{1,3})\b(?!\.)", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        private const int MaxRepetitions = 64;
        // For a count only known while driving.
        private const int MaxLiveRepetitions = 12;

        private double _canvasWidth, _canvasHeight;

        /// <summary>Widget files whose bound page selector may expand into one layer per
        /// page. Null expands none — the probe pass runs that way to price each candidate,
        /// then the converter picks a set against its node budget and passes it in.</summary>
        public ISet<string>? ExpandedWidgets { get; set; }

        /// <summary>Every paged widget met during the walk, keyed by file, with what
        /// expanding it would cost. The converter reads this after the probe pass.</summary>
        public Dictionary<string, PageExpansionCandidate> PagedWidgets { get; } =
            new Dictionary<string, PageExpansionCandidate>(StringComparer.OrdinalIgnoreCase);

        // Widget roots already priced by this pass, by file name.
        private readonly Dictionary<string, JObject?> _widgetRoots =
            new Dictionary<string, JObject?>(StringComparer.OrdinalIgnoreCase);

        public DjsonToIr(BindingTranslator bindings, FontMap fonts, ConversionReport report,
                         ImageSet images, WidgetSource widgets)
        {
            _bindings = bindings;
            _fonts = fonts;
            _report = report;
            _images = images;
            _widgets = widgets;
        }

        /// <summary>Item types this converter does not emit, and why.</summary>
        private static readonly Dictionary<string, string> Unsupported =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["ETSMap"] = "the wheel's map widget is fed from the track-geometry channels, not per-frame geometry",
                ["LeaderBoardItem"] = "multi-opponent data has no wheel channel",
                ["ComponentItem"] = "SimHub-only composite component",
                ["RelayCommand"] = "an input command, not a visual element",
            };

        // ── Entry points ──────────────────────────────────────────────────────

        /// <summary>Convert the document's pages. Those that SimHub lays over others are drawn
        /// into the pages they appear on.</summary>
        public IrDashboard Convert(JObject root, string dashboardName)
        {
            var dash = new IrDashboard { Name = dashboardName };
            _canvasWidth = DjsonReader.Num(root, "BaseWidth");
            _bindings.CanvasUnitsFine = _canvasWidth >= 400;
            _canvasHeight = DjsonReader.Num(root, "BaseHeight");

            var all = new List<JObject>(DjsonReader.Items(root["Screens"]));
            bool Is(JObject s, string kind) => DjsonReader.Bool(s, kind);
            // One with nothing but layers has them as its pages.
            var pages = Pages(root);
            var overlays = all.FindAll(s => Is(s, "IsOverlayLayer") && !pages.Contains(s));

            int inGame = -1;
            foreach (var screen in pages)
            {
                string name = DjsonReader.Str(screen, "Name", "Screen");
                _bindings.Context = (_bindings.Formulas?.Root ?? FormulaContext.None).OnScreen(name);
                var enabled = _bindings.Now(new JObject { ["Formula"] = screen["ScreenEnabledExpression"]?.DeepClone() });
                if (enabled != null && enabled.Ok && enabled.Constant && !BindingTranslator.IsTrue(enabled.Value))
                {
                    _report.Notes.Add($"page '{name}' left out: it is switched off in the dashboard's settings");
                    continue;
                }

                var node = new IrNode
                {
                    Kind = IrKind.Screen,
                    Name = name,
                    Background = ColorOf(screen, "BackgroundColor", "#FF000000"),
                    InGame = Is(screen, "InGameScreen"),
                };
                // The page a driver expects on track. SimHub dashboards commonly put an
                // idle/splash screen first, so opening on page 0 shows the wrong thing.
                if (inGame < 0 && node.InGame) inGame = dash.Screens.Count;

                // A layer behind the page brings the color.
                if (AddLayerScreen(node, all, screen, "BackgroundLayerScreenId") is JObject behind)
                    node.Background = ColorOf(behind, "BackgroundColor", "#FF000000");
                foreach (var item in DjsonReader.Items(screen["Items"]))
                    AddConverted(node.Children, item);
                AddLayerScreen(node, all, screen, "ForegroundLayerScreenId");
                if (DjsonReader.Bool(screen, "AllowOverlays", true))
                    foreach (var overlay in overlays) AddOverlay(node, overlay);
                dash.Screens.Add(node);
            }

            if (inGame > 0)
            {
                dash.DefaultScreen = inGame;
                _report.Notes.Add(
                    $"opens on page {inGame + 1} ('{dash.Screens[inGame].Name}') — "
                    + "the source's in-game screen");
            }

            if (dash.Screens.Count == 0)
                _report.Notes.Add("no screens found — the file may use an unrecognised layout");

            return dash;
        }

        private JObject? AddLayerScreen(IrNode page, List<JObject> all, JObject screen, string link)
        {
            string id = DjsonReader.Str(screen, link);
            if (id.Length == 0) return null;
            var layer = all.Find(s => s != screen && string.Equals(DjsonReader.Str(s, "ScreenId"), id, StringComparison.OrdinalIgnoreCase));
            foreach (var item in DjsonReader.Items(layer?["Items"])) AddConverted(page.Children, item);
            return layer;
        }

        /// <summary>Overlay pages left out for the node budget, by name.</summary>
        public ISet<string>? SkippedOverlays { get; set; }

        /// <summary>Overlay pages that could show, with the elements they add to all pages.</summary>
        public Dictionary<string, int> Overlays { get; } = new Dictionary<string, int>(StringComparer.Ordinal);

        /// <summary>A page SimHub puts over the current one while its trigger is true.</summary>
        private void AddOverlay(IrNode page, JObject overlay)
        {
            string name = DjsonReader.Str(overlay, "Name", "Overlay");
            var layer = new IrNode { Kind = IrKind.Layer, Name = name };
            var formula = DjsonReader.Obj(overlay, "OverlayTriggerExpression");
            // SimHub shows one without a trigger always.
            if (DjsonReader.Str(formula, "Expression").Trim().Length > 0)
            {
                var trigger = new JObject { ["Formula"] = formula!.DeepClone() };
                layer.Visible = false;
                _bindings.Apply(new JObject { ["Bindings"] = new JObject { ["Visible"] = trigger } }, layer, "Layer");
                if (!layer.Visible) return;
            }
            if (SkippedOverlays != null && SkippedOverlays.Contains(name)) return;

            foreach (var item in DjsonReader.Items(overlay["Items"])) AddConverted(layer.Children, item);
            Overlays.TryGetValue(name, out int n);
            Overlays[name] = n + Count(layer);
            page.Children.Add(layer);
        }

        private static int Count(IrNode node)
        {
            int n = node.Kind == IrKind.Layer ? 0 : 1;
            foreach (var c in node.Children) n += Count(c);
            return n;
        }

        private void AddConverted(List<IrNode> into, JObject item)
        {
            foreach (var n in ConvertItem(Resolved(item)))
                into.Add(n);
        }

        /// <summary>Convert one source item. Returns zero nodes when dropped, and more than
        /// one for the substitutions that expand (a button, a repeated layer).</summary>
        private IEnumerable<IrNode> ConvertItem(JObject item)
        {
            string shortType = DjsonReader.ShortTypeName(item);
            string name = DjsonReader.Str(item, "Name", shortType);

            if (shortType.Length == 0) yield break;

            if (Unsupported.TryGetValue(shortType, out var why))
            {
                _report.Record(shortType, ItemOutcome.Dropped, why);
                yield break;
            }
            if (BindingTranslator.IsUnsupportedBuiltIn(shortType, out var builtInWhy))
            {
                _report.Record(shortType, ItemOutcome.Dropped, builtInWhy);
                yield break;
            }

            switch (shortType)
            {
                case "Layer":
                    foreach (var n in ConvertLayer(item, name)) yield return n;
                    yield break;

                case "GroupItem":
                    foreach (var n in ConvertGroup(item, name)) yield return n;
                    yield break;

                case "SVGItem":
                    foreach (var n in ConvertSvg(item, name)) yield return n;
                    yield break;

                case "ToggleImageItem":
                    foreach (var n in ConvertToggleImage(item, name)) yield return n;
                    yield break;

                case "WidgetItem":
                    foreach (var n in ConvertWidget(item, name)) yield return n;
                    yield break;

                case "ShiftLightItem":
                    foreach (var n in ConvertShiftLight(item, name)) yield return n;
                    yield break;

                case "ButtonItem":
                    foreach (var n in ConvertButton(item, name)) yield return n;
                    yield break;
            }

            IrNode? node = shortType switch
            {
                "RectangleItem" => Rectangle(item),
                "EllipseItem" => Ellipse(item),
                "ImageItem" => Image(item, name),
                "GradientItem" or "LinearShadeItem" => Gradient(item),
                "LinearGaugeItem" or "ProgressBarItem" or "VerticalLinearGaugeItem"
                    => LinearGauge(item, shortType),
                "CircularGaugeItem" => CircularGauge(item),
                "DialGaugeItem" => DialGauge(item),
                "GaugeNeedleItem" => Needle(item),
                "MapItem" or "GeneratedMapItem" or "GeneratedStaticMapItem" => Map(item),
                "RadarItem" => new IrNode { Kind = IrKind.Radar, Background = ColorOf(item, "BackgroundColor", "#00000000") },
                _ => null,
            };

            // Everything else that renders text — a plain TextItem or any of the ~30
            // BuiltIn readouts, which are ordinary text items with an implied source.
            if (node == null)
            {
                if (!DjsonReader.Bool(item, "IsTextItem") && !shortType.EndsWith("Text", StringComparison.Ordinal)
                    && !shortType.EndsWith("Time", StringComparison.Ordinal)
                    && !string.Equals(shortType, "TextItem", StringComparison.Ordinal))
                {
                    _report.Record(shortType, ItemOutcome.Dropped, "unrecognised item type");
                    yield break;
                }
                node = Text(item);
            }

            node.Name = name;
            ApplyCommon(item, node);

            bool sourceOk = _bindings.Apply(item, node, shortType);
            if (!sourceOk)
            {
                _report.Record(shortType, ItemOutcome.Dropped,
                    "its telemetry source has no MOZA channel");
                yield break;
            }
            if (node.Text != null)
            {
                foreach (var b in node.Bindings)
                    if (b.Target == "text.fontSize") b.Scale *= node.Text.WidthCorrection;
            }

            _report.Record(shortType, OutcomeFor(shortType));
            yield return node;
        }

        private static ItemOutcome OutcomeFor(string shortType) => shortType switch
        {
            "DialGaugeItem" or "GaugeNeedleItem" or "ProgressBarItem"
                or "LinearShadeItem" or "GradientItem" => ItemOutcome.Substituted,
            _ => ItemOutcome.Converted,
        };

        // ── Containers ────────────────────────────────────────────────────────

        private IEnumerable<IrNode> ConvertLayer(JObject item, string name)
        {
            // The layer's children once more per repetition, moved on by a fixed offset — how
            // SimHub builds leaderboard rows and segmented RPM bars. The file has the copies
            // after the first; a binding gives them all.
            int reps = Math.Max(0, DjsonReader.Int(item, "Repetitions")) + 1;
            double dx = DjsonReader.Num(item, "RepeatLeftOffset");
            double dy = DjsonReader.Num(item, "RepeatTopOffset");
            var spec = DjsonReader.Obj(DjsonReader.Obj(item, "Bindings"), "Repetitions");
            string liveCount = "";
            if (_bindings.Now(spec) is FormulaValue count && count.Ok)
            {
                int now = Math.Max(1, (int)Math.Min(1000, BindingTranslator.ToNumber(count.Value)));
                if (count.Constant) reps = now;
                else
                {
                    liveCount = DashboardFormulas.Body(DjsonReader.Obj(spec, "Formula"));
                    int most = MaxLiveRepetitions;
                    if (dx != 0) most = Math.Min(most, (int)Math.Ceiling(_canvasWidth / Math.Abs(dx)));
                    if (dy != 0) most = Math.Min(most, (int)Math.Ceiling(_canvasHeight / Math.Abs(dy)));
                    reps = Math.Max(Math.Max(reps, now), Math.Max(1, most));
                }
            }

            if (reps > MaxRepetitions)
            {
                _report.Notes.Add(
                    $"layer '{name}' repeats {reps}x — capped at {MaxRepetitions}");
                reps = MaxRepetitions;
            }

            var outside = _bindings.Context;
            for (int i = 0; i < reps; i++)
            {
                var layer = new IrNode
                {
                    Kind = IrKind.Layer,
                    Name = reps > 1 ? $"{name} {i + 1}" : name,
                    Visible = DjsonReader.Bool(item, "Visible", true),
                };
                layer.Effect.Opacity = Opacity(item);
                // A layer's own Visible/Opacity bindings gate the whole subtree — this is
                // how a dashboard stacks alternate panels in one slot and picks one live.
                _bindings.Apply(item, layer, "Layer");
                if (!layer.Visible) break;

                if (liveCount.Length > 0 && i > 0)
                {
                    string body = $"return Number((function(){{\n{liveCount}\n}})()) >= {i + 1};";
                    var needed = _bindings.Formulas!.Needed(body, outside);
                    layer.Conditions.Add(new IrCondition { Formula = new PlacedFormula(body, needed), Reads = _bindings.Now(spec)!.Live });
                }

                if (reps > 1 || spec != null) _bindings.Context = outside.InRepeat(i + 1);
                foreach (var child in DjsonReader.Items(item["Childrens"]))
                    AddConverted(layer.Children, child);
                _bindings.Context = outside;

                if (i > 0) Translate(layer, dx * i, dy * i);

                // A layer that converted to nothing is noise in the output tree.
                if (layer.Children.Count > 0) yield return layer;
            }

            _report.Record("Layer",
                reps > 1 ? ItemOutcome.Substituted : ItemOutcome.Converted,
                reps > 1 ? $"expanded {reps} repetitions to concrete copies" : "");
        }

        private static void Translate(IrNode node, double dx, double dy)
        {
            node.X += dx;
            node.Y += dy;
            foreach (var b in node.Bindings)
            {
                if (b.Target == "general.x") b.Offset += dx;
                else if (b.Target == "general.y") b.Offset += dy;
            }
            foreach (var c in node.Children) Translate(c, dx, dy);
        }

        /// <summary>A group's children are positioned relative to the group, unlike a
        /// layer's, and it can have a box of its own. Becomes a layer with the children moved
        /// to absolute coordinates and the box, if visible, drawn first.</summary>
        private IEnumerable<IrNode> ConvertGroup(JObject item, string name)
        {
            var layer = new IrNode
            {
                Kind = IrKind.Layer,
                Name = name,
                Visible = DjsonReader.Bool(item, "Visible", true),
            };
            layer.Effect.Opacity = Opacity(item);
            _bindings.Apply(item, layer, "GroupItem");
            if (!layer.Visible) yield break;

            var box = Rectangle(item);
            box.Name = name + " box";
            ApplyCommon(item, box);
            box.X = box.Y = 0;
            box.Visible = true;            // the layer carries these
            box.Effect.Opacity = 100;
            bool bordered = IsVisible(box.Border.Color)
                && (box.Border.Top > 0 || box.Border.Bottom > 0 || box.Border.Left > 0 || box.Border.Right > 0);
            if (IsVisible(box.Background) || bordered) layer.Children.Add(box);

            foreach (var child in DjsonReader.Items(item["Childrens"]))
                AddConverted(layer.Children, child);
            Place(item, layer);

            if (DjsonReader.Num(item, "Rotation") != 0)
                _report.Notes.Add($"group '{name}' is rotated as a whole — its children keep their own angles");

            _report.Record("GroupItem", ItemOutcome.Converted);
            if (layer.Children.Count > 0) yield return layer;
        }

        private static bool IsVisible(IrColor c) => IrFlattener.IsVisible(c);

        /// <summary>Move a container's content to where the container is, which a formula can
        /// decide.</summary>
        private void Place(JObject item, IrNode container)
        {
            var bindings = DjsonReader.Obj(item, "Bindings");
            foreach (var (source, target) in new[] { ("Left", "general.x"), ("Top", "general.y") })
            {
                double at = DjsonReader.Num(item, source);
                var spec = DjsonReader.Obj(bindings, source);
                var now = _bindings.Now(spec);
                string? js = null;
                if (now != null && now.Constant) at = BindingTranslator.ToNumber(now.Value);
                else if (spec != null) js = _bindings.TranslateExpression(spec);
                if (js != null) Shift(container, target, js);
                else Translate(container, target == "general.x" ? at : 0, target == "general.y" ? at : 0);
            }
        }

        private static void Shift(IrNode node, string target, string js)
        {
            if (node.Kind != IrKind.Layer)
            {
                var b = node.Bindings.Find(x => x.Target == target);
                if (b == null) node.Bindings.Add(new IrBinding { Target = target, Expression = js, Offset = target == "general.x" ? node.X : node.Y });
                else b.Expression = string.Format(CultureInfo.InvariantCulture, "(Number({0})+Number({1})/{2:R})", b.Expression, js, b.Scale == 0 ? 1 : b.Scale);
            }
            foreach (var c in node.Children) Shift(c, target, js);
        }

        /// <summary>A <c>WidgetItem</c> includes another <c>.djson</c>. mzdash is a single
        /// self-contained file, so the reference is resolved and inlined at convert time.</summary>
        private IEnumerable<IrNode> ConvertWidget(JObject item, string name)
        {
            string fileName = DjsonReader.Str(item, "FileName");
            if (fileName.Length == 0)
            {
                _report.Record("WidgetItem", ItemOutcome.Dropped, "no FileName");
                yield break;
            }

            string? path = ResolveWidgetPath(fileName);
            if (path == null)
            {
                _report.Record("WidgetItem", ItemOutcome.Dropped,
                    $"referenced file '{fileName}' not found");
                yield break;
            }

            if (!_widgetStack.Add(path))
            {
                _report.Record("WidgetItem", ItemOutcome.Dropped,
                    $"'{fileName}' includes itself");
                yield break;
            }

            try
            {
                var (root, error) = _widgets.Load(path);
                if (root == null)
                {
                    _report.Record("WidgetItem", ItemOutcome.Dropped,
                        $"'{fileName}' failed to parse: {error}");
                    yield break;
                }
                _images.AddEmbedded(root);

                var host = new IrNode
                {
                    Kind = IrKind.Layer,
                    Name = name,
                    Visible = DjsonReader.Bool(item, "Visible", true),
                };
                host.Effect.Opacity = Opacity(item);
                // The container's own Visible/Opacity bindings gate the whole subtree.
                _bindings.Apply(item, host, "WidgetItem");
                if (!host.Visible) yield break;

                // A WidgetItem draws the referenced dashboard INTO its own rectangle, so
                // the widget's coordinates are in the widget's own canvas and have to be
                // scaled to the host rect — not merely shifted. Every WidgetItem in the
                // wild sets AutoSize, and the host rect always matches the widget canvas's
                // aspect, so one uniform factor is right; getting this wrong pushes content
                // far outside the frame (a 814-wide widget drawn into a 733-wide slot
                // overhangs by 81px, and the errors compound through nested widgets).
                double hostW = DjsonReader.Num(item, "Width");
                double hostH = DjsonReader.Num(item, "Height");
                double baseW = DjsonReader.Num(root, "BaseWidth");
                double baseH = DjsonReader.Num(root, "BaseHeight");

                double scale = 1.0;
                if (baseW > 0 && baseH > 0 && hostW > 0 && hostH > 0)
                {
                    double sx = hostW / baseW, sy = hostH / baseH;
                    scale = Math.Min(sx, sy);
                    if (Math.Abs(sx - sy) > 0.01 * Math.Max(sx, sy))
                    {
                        _report.Notes.Add(
                            $"widget '{fileName}' is drawn into a rectangle of a different "
                            + $"shape than its {baseW:0}x{baseH:0} canvas — fitted uniformly");
                    }
                }

                var outside = _bindings.Context;
                var inside = _bindings.Formulas?.Scope(root, item, outside) ?? outside;
                InlineWidgetPages(item, root, host, name, fileName, inside);
                _bindings.Context = outside;

                foreach (var c in host.Children)
                    CanvasFitter.ScaleAndOffset(c, scale, 0, 0);
                Place(item, host);

                _report.Record("WidgetItem", ItemOutcome.Converted,
                    $"inlined '{fileName}'");
                if (host.Children.Count > 0) yield return host;
            }
            finally
            {
                _widgetStack.Remove(path);
            }
        }

        /// <summary>The screens counted by a page index: all but those laid over or under others.</summary>
        private static List<JObject> Pages(JObject root)
        {
            var all = new List<JObject>(DjsonReader.Items(root["Screens"]));
            var pages = all.FindAll(s => !IsLayered(s));
            return pages.Count > 0 ? pages : all;
        }

        private static bool IsLayered(JObject s)
            => DjsonReader.Bool(s, "IsOverlayLayer") || DjsonReader.Bool(s, "IsForegroundLayer") || DjsonReader.Bool(s, "IsBackgroundLayer");

        /// <summary>
        /// Inline the widget's pages into <paramref name="host"/>.
        ///
        /// <para>A widget file is a dashboard in its own right and may have many pages
        /// (the Lovely Dashboard's MFM has 16). <c>InitialScreenIndex</c> picks which one
        /// shows. When that index is a plain number, that page alone is inlined. When it
        /// is <b>bound</b> — the widget pages at runtime — every page is inlined as its own
        /// layer whose visibility tests the selector against its position: the flattened
        /// equivalent of a paging sub-dashboard, and the only way the switch survives on
        /// a wheel that has no notion of nested dashboards.</para>
        ///
        /// <para>Next/PreviousScreenCommand (input-driven paging) has no wheel equivalent
        /// and is not carried; the static index is the honest fallback there.</para>
        /// </summary>
        private void InlineWidgetPages(JObject item, JObject root, IrNode host,
                                       string name, string fileName, FormulaContext inside)
        {
            var screens = Pages(root);
            if (screens.Count == 0) return;

            int pick = Math.Max(0, Math.Min(DjsonReader.Int(item, "InitialScreenIndex", 0),
                                            screens.Count - 1));
            var selectorSpec = DjsonReader.Obj(DjsonReader.Obj(item, "Bindings"), "InitialScreenIndex");
            var chosen = _bindings.Now(selectorSpec);
            if (chosen != null && chosen.Ok && chosen.Value != null)
                pick = Math.Max(0, Math.Min((int)BindingTranslator.ToNumber(chosen.Value), screens.Count - 1));
            bool paged = selectorSpec != null && screens.Count > 1 && !(chosen != null && chosen.Ok && chosen.Constant);

            // The pages the selector was seen to pick; the others need no nodes.
            string body = _bindings.JavaScriptOf(DjsonReader.Obj(selectorSpec, "Formula"), "");
            var reachable = Enumerable.Range(0, screens.Count).ToList();
            if (paged && body.Length > 0)
            {
                var samples = _bindings.Formulas!.Sample(body, _bindings.Context);
                if (samples.Settled)
                    // Or could pick: made-up values don't get everywhere.
                    reachable = samples.Values.Concat(s_returned.Matches(_bindings.Formulas.Reachable(body)).Cast<System.Text.RegularExpressions.Match>()
                            .Select(m => (object)m.Groups[1].Value)).Select(v => Math.Max(0, Math.Min((int)BindingTranslator.ToNumber(v), screens.Count - 1)))
                        .Concat(new[] { pick }).Distinct().OrderBy(i => i).ToList();
                if (reachable.Count == 1) paged = false;
            }

            if (paged)
            {
                // Price the expansion whether or not it is admitted this pass — the
                // converter budgets from these figures after the probe.
                if (!PagedWidgets.TryGetValue(fileName, out var cand))
                {
                    cand = new PageExpansionCandidate { File = fileName, Pages = reachable.Count };
                    PagedWidgets[fileName] = cand;
                }
                var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { fileName };
                foreach (int i in reachable)
                    if (i != pick) cand.ExtraNodes += 1 + CountItems(screens[i]["Items"], visiting);
            }

            bool admitted = paged && ExpandedWidgets != null && ExpandedWidgets.Contains(fileName);
            string? selectorJs = admitted && body.Length == 0 ? _bindings.TranslateExpression(selectorSpec!) : null;

            if (!admitted || body.Length == 0 && selectorJs == null)
            {
                _bindings.Context = inside;
                foreach (var child in DjsonReader.Items(screens[pick]["Items"]))
                    AddConverted(host.Children, child);

                if (screens.Count > 1)
                {
                    string why = !paged ? selectorSpec == null ? "static InitialScreenIndex" : "chosen by the current settings"
                               : !admitted ? "page expansion is over the node budget"
                               : "its bound page selector could not be carried";
                    _report.Notes.Add($"widget '{fileName}' has {screens.Count} pages — "
                                    + $"page {pick + 1} inlined ({why})");
                }
                return;
            }

            // One selector value, read by every item that differs by page.
            string wheel, simHub = "";
            if (body.Length > 0)
            {
                // The current page also stands in for those that were left out.
                simHub = $"(function (page) {{ return [{string.Join(", ", reachable)}].indexOf(page) < 0 ? {pick} : page; }})"
                       + $"(Math.max(0, Math.min({screens.Count - 1}, Math.trunc(Number((function () {{\n{body}\n}})())))))";
                wheel = _bindings.CarryPage($"return {simHub};", reachable, fileName, chosen!.Live);
            }
            else wheel = $"Math.max(0,Math.min({screens.Count - 1},Math.round(Number({selectorJs}))))";

            _bindings.Context = inside;
            var merger = new PageMerger(reachable, pick, wheel, simHub, _bindings.Formulas, inside, Resolved);
            foreach (var child in merger.Merge(reachable.ToDictionary(i => i, i => new List<JObject>(DjsonReader.Items(screens[i]["Items"])))))
                AddConverted(host.Children, child);

            _report.Notes.Add($"widget '{fileName}': {reachable.Count} of {screens.Count} pages merged, "
                            + "switched by its page selector");
        }

        /// <summary>
        /// Nodes an item list would produce once inlined: nested layers, and nested
        /// widgets at the size of the page they would show. Counting a nested widget as
        /// one item undercounted a widget-heavy dashboard by a third, which made the node
        /// budget an estimate rather than a ceiling.
        /// </summary>
        private int CountItems(JToken? items, HashSet<string> visiting)
        {
            int n = 0;
            foreach (var it in DjsonReader.Items(items))
            {
                n++;
                n += CountItems(it["Childrens"], visiting);

                if (!string.Equals(DjsonReader.ShortTypeName(it), "WidgetItem", StringComparison.Ordinal))
                    continue;

                string file = DjsonReader.Str(it, "FileName");
                if (file.Length == 0 || !visiting.Add(file)) continue;   // missing or cyclic
                try
                {
                    var root = LoadWidgetRoot(file);
                    if (root == null) continue;
                    var pages = Pages(root);
                    if (pages.Count == 0) continue;
                    int pick = Math.Max(0, Math.Min(DjsonReader.Int(it, "InitialScreenIndex", 0), pages.Count - 1));
                    n += CountItems(pages[pick]["Items"], visiting);
                }
                finally
                {
                    visiting.Remove(file);
                }
            }
            return n;
        }

        private JObject? LoadWidgetRoot(string fileName)
        {
            if (_widgetRoots.TryGetValue(fileName, out var cached)) return cached;
            string? path = ResolveWidgetPath(fileName);
            var (root, _) = path == null ? (null, "") : _widgets.Load(path);
            _widgetRoots[fileName] = root;
            return root;
        }

        private string? ResolveWidgetPath(string fileName)
        {
            string? path = _widgets.Resolve(fileName, out var lookupError);
            if (lookupError != null)
                _report.Notes.Add($"widget lookup for '{fileName}' failed: {lookupError}");
            return path;
        }

        // ── Leaf items ────────────────────────────────────────────────────────

        private IrNode Rectangle(JObject item) => new IrNode
        {
            Kind = IrKind.Rectangle,
            Background = ColorOf(item, "BackgroundColor", "#00000000"),
        };

        private IrNode Ellipse(JObject item)
        {
            var node = new IrNode
            {
                Kind = IrKind.Ellipse,
                Background = ColorOf(item, "FillColor", "#00000000"),
            };
            // EllipseColor/Thickness are the ellipse's own stroke, separate from the
            // generic BorderStyle every item carries.
            node.Border.Color = ColorOf(item, "EllipseColor", "#00000000");
            double thickness = DjsonReader.Num(item, "EllipseThickness");
            node.Border.Top = node.Border.Bottom = node.Border.Left = node.Border.Right = thickness;
            node.BorderWidth = thickness;
            node.BorderColor = node.Border.Color;
            return node;
        }

        private IrNode Image(JObject item, string name)
        {
            var node = new IrNode { Kind = IrKind.Image };
            string imageName = DjsonReader.Str(item, "Image");
            bool bound = DjsonReader.Obj(DjsonReader.Obj(item, "Bindings"), "Image") != null;
            if (imageName.Length == 0)
            {
                // With a binding the translator decides whether the image can be carried;
                // without one there is simply nothing to show.
                if (!bound) _report.Notes.Add($"image item '{name}' names no image in the source");
            }
            else if (_images.TryResolve(imageName, out var src))
                node.ImageSrc = src;
            else
                _report.Notes.Add($"image '{imageName}' (item '{name}') not found in the resource archive");
            return node;
        }

        private IrNode Text(JObject item)
        {
            string family = DjsonReader.Str(item, "Font", "");
            string resolved = _fonts.Resolve(family, out bool mapped);
            if (!mapped && family.Length > 0) _report.NoteUnmappedFont(family);

            int weight = ParseWeight(DjsonReader.Str(item, "FontWeight", "Normal"));
            double correction = _fonts.WidthCorrection(family, resolved, weight);

            var node = new IrNode
            {
                Kind = IrKind.Text,
                Background = ColorOf(item, "BackgroundColor", "#00000000"),
                Text = new IrText
                {
                    // BuiltIn readouts carry a design-time placeholder under DesignerText;
                    // it is what shows before the first telemetry frame arrives.
                    Text = DjsonReader.Has(item, "Text")
                        ? DjsonReader.Str(item, "Text")
                        : DjsonReader.Str(item, "DesignerText"),
                    FontFamily = resolved,
                    FontSize = DjsonReader.Num(item, "FontSize", 20) * correction,
                    WidthCorrection = correction,
                    FontWeight = weight,
                    Color = ColorOf(item, "TextColor", "#FFFFFFFF"),
                    HorizontalAlignment = HAlign(DjsonReader.Int(item, "HorizontalAlignment", 1)),
                    VerticalAlignment = VAlign(DjsonReader.Int(item, "VerticalAlignment", 1)),
                    WrapText = DjsonReader.Int(item, "TextWrapping", 0) != 0,
                },
            };

            var pad = DjsonReader.Obj(item, "TextPadding");
            if (pad != null)
            {
                node.Text!.PaddingTop = DjsonReader.Num(pad, "PaddingTop");
                node.Text.PaddingBottom = DjsonReader.Num(pad, "PaddingBottom");
                node.Text.PaddingLeft = DjsonReader.Num(pad, "PaddingLeft");
                node.Text.PaddingRight = DjsonReader.Num(pad, "PaddingRight");
            }

            // Text shadows are native in mzdash's textEffect block.
            node.Effect.ShadowDepth = DjsonReader.Num(item, "ShadowDepth");
            node.Effect.ShadowBlur = DjsonReader.Num(item, "ShadowBlur");
            if (DjsonReader.Has(item, "ShadowColor"))
                node.Effect.ShadowColor = ColorOf(item, "ShadowColor", "#00000000");

            return node;
        }

        private IrNode Gradient(JObject item)
        {
            var node = new IrNode
            {
                Kind = IrKind.Rectangle,
                Background = ParseGradient(item),
            };
            // LinearShadeItem carries its corner radii directly rather than in BorderStyle.
            node.Border.RadiusTopLeft = DjsonReader.Num(item, "RadiusTopLeft");
            node.Border.RadiusTopRight = DjsonReader.Num(item, "RadiusTopRight");
            node.Border.RadiusBottomLeft = DjsonReader.Num(item, "RadiusBottomLeft");
            node.Border.RadiusBottomRight = DjsonReader.Num(item, "RadiusBottomRight");
            return node;
        }

        private IrNode LinearGauge(JObject item, string shortType)
        {
            bool vertical = string.Equals(shortType, "VerticalLinearGaugeItem", StringComparison.Ordinal)
                         || DjsonReader.Int(item, "GaugeOrientation", 0) == 1;

            string colorKey = DjsonReader.Has(item, "ProgressBarColor") ? "ProgressBarColor" : "GaugeColor";
            int alignRaw = DjsonReader.Has(item, "ProgressBarAlignment")
                ? DjsonReader.Int(item, "ProgressBarAlignment")
                : DjsonReader.Int(item, "GaugeAlignment");

            var gauge = new IrGauge
            {
                Minimum = DjsonReader.Num(item, "Minimum", 0),
                Maximum = DjsonReader.Num(item, "Maximum", 100),
                Value = DjsonReader.Num(item, "Value", 0),
                GaugeColor = ColorOf(item, colorKey, "#FFFFFFFF"),
                BackgroundColor = ColorOf(item, "BackgroundColor", "#00000000"),
                Vertical = vertical,
                Alignment = GaugeAlign(alignRaw),
            };

            // mzdash's linearGauge has the same two image slots SimHub does.
            gauge.GaugeImage = ResolveGaugeImage(item, "GaugeImage");
            gauge.BackgroundImage = ResolveGaugeImage(item, "BackgroundImage");

            return new IrNode
            {
                Kind = IrKind.LinearGauge,
                Background = ColorOf(item, "BackgroundColor", "#00000000"),
                Gauge = gauge,
            };
        }

        /// <summary>A gauge's image slot, or empty. SimHub writes <c>"None"</c> for unset,
        /// and a stray value naming the dashboard file itself has been seen.</summary>
        private string ResolveGaugeImage(JObject item, string key)
        {
            string name = DjsonReader.Str(item, key);
            if (name.Length == 0 || string.Equals(name, "None", StringComparison.OrdinalIgnoreCase)) return "";
            if (name.EndsWith(".djson", StringComparison.OrdinalIgnoreCase)) return "";
            if (_images.TryResolve(name, out var src)) return src;
            _report.Notes.Add($"gauge image '{name}' not found in the resource archive");
            return "";
        }

        private IrNode CircularGauge(JObject item)
        {
            double minAngle = DjsonReader.Num(item, "MinAngle", 300);
            double maxAngle = DjsonReader.Num(item, "MaxAngle", minAngle + 360);

            return new IrNode
            {
                Kind = IrKind.CircularGauge,
                Background = ColorOf(item, "BackgroundColor", "#00000000"),
                Gauge = new IrGauge
                {
                    Minimum = DjsonReader.Num(item, "MinValue", 0),
                    Maximum = DjsonReader.Num(item, "MaxValue", 100),
                    Value = DjsonReader.Num(item, "Value", 0),
                    GaugeColor = ColorOf(item, "CircleGaugeColor", "#FFFFFFFF"),
                    BackgroundColor = ParseColor(
                        DjsonReader.Str(item, "CircleGaugeBackgroundColor", "#00000000")),
                    StartAngle = minAngle,
                    SweepAngle = maxAngle - minAngle,
                    StrokeThickness = DjsonReader.Num(item, "StrokeThickness", 4.5),
                },
            };
        }

        /// <summary>A dial gauge's arc survives as a CircularGauge; its tick marks, scale
        /// labels and glass effect do not.</summary>
        private IrNode DialGauge(JObject item)
        {
            var node = new IrNode
            {
                Kind = IrKind.CircularGauge,
                Background = ColorOf(item, "DialBackgroundColor", "#00000000"),
                Gauge = new IrGauge
                {
                    Minimum = DjsonReader.Num(item, "Minimum", 0),
                    Maximum = DjsonReader.Num(item, "Maximum", 100),
                    Value = DjsonReader.Num(item, "Value", 0),
                    GaugeColor = ColorOf(item, "RadialGaugeColor", "#FFFFFFFF"),
                    StartAngle = DjsonReader.Num(item, "StartAngle", 300),
                    SweepAngle = DjsonReader.Num(item, "SweepAngle", 360),
                    StrokeThickness = DjsonReader.Num(item, "RadialGaugeThickness", 8),
                },
            };
            // mzdash has a native DialGauge.qml (MOZA's own factory dashboards use it),
            // with its own value/radialGauge/dial/majorTicks/scale blocks. Mapping onto
            // it would preserve the ticks and scale labels this substitution loses;
            // CircularGauge is the smaller, already-proven target for now.
            _report.Notes.Add(
                $"dial gauge '{DjsonReader.Str(item, "Name", "DialGaugeItem")}': "
                + "arc kept as a circular gauge, tick marks and scale labels dropped");
            return node;
        }

        /// <summary>The wheel draws its map itself, from the track the plugin sends; the source
        /// gives the colors and the place.</summary>
        private IrNode Map(JObject item)
        {
            // Its styles have bindings of their own. The wheel's map takes the color as it is now.
            IrColor Now(JObject? style, string key, string otherwise)
                => ColorNow(style, key, ColorOf(style, key, otherwise));
            IrMapDots Dots(string key, string color)
            {
                var style = DjsonReader.Obj(item, key);
                return new IrMapDots
                {
                    Color = Now(style, "DotColor", color),
                    BorderColor = Now(style, "DotBordercolor", "#FF000000"),
                    LabelColor = Now(style, "LabelColor", "#FF000000"),
                    // SimHub's is across, the wheel's from the middle.
                    Radius = DjsonReader.Num(style, "DotRadius", 20) / 2,
                    FontSize = DjsonReader.Num(style, "LabelFontSize", 14),
                };
            }
            var start = DjsonReader.Obj(item, "StartLine");
            return new IrNode
            {
                Kind = IrKind.Map,
                Background = ColorOf(item, "BackgroundColor", "#00000000"),
                Map = new IrMap
                {
                    TrackColor = Now(item, "TrackColor", "#FFFFFFFF"),
                    AlternateColor = Now(item, "AlternateTrackSectorColor", "#FFD3D3D3"),
                    BorderColor = Now(item, "TrackBorderColor", "#00000000"),
                    TrackWidth = Math.Max(DjsonReader.Num(item, "TrackWidth", 1), DjsonReader.Num(item, "MinimumTrackWidth", 4)),
                    BorderWidth = Math.Max(DjsonReader.Num(item, "TrackBorderWidth"), DjsonReader.Num(item, "MinimumTrackBorderWidth")),
                    StartLine = DjsonReader.Bool(start, "Enabled", true),
                    StartLineColor = Now(start, "Color", "#FFFFFFFF"),
                    Player = Dots("PlayerStyle", "#FFFF0000"),
                    Opponents = Dots("OpponentStyle", "#FFFFFFFF"),
                },
            };
        }

        private IrColor ColorNow(JObject? item, string key, IrColor otherwise)
            => _bindings.Now(DjsonReader.Obj(DjsonReader.Obj(item, "Bindings"), key))?.Value is string c && c.StartsWith("#", StringComparison.Ordinal)
                ? ParseColor(c) : otherwise;

        /// <summary>An SVG becomes a picture in the size and color it is shown in.</summary>
        private IEnumerable<IrNode> ConvertSvg(JObject item, string name)
        {
            var node = new IrNode { Kind = IrKind.Image, Name = name };
            ApplyCommon(item, node);
            _bindings.Apply(item, node, "SVGItem");
            var bindings = DjsonReader.Obj(item, "Bindings");
            JObject? Spec(string target) => DjsonReader.Obj(bindings, target);

            string file = DjsonReader.Str(item, "SVGFile");
            var formulas = _bindings.Formulas;
            var chosen = _bindings.Now(Spec("SVGFile"));
            if (chosen?.Value is string now) file = now;

            bool tinted = DjsonReader.Bool(item, "UseFillColor");
            var tintNow = _bindings.Now(Spec("UseFillColor"));
            if (tintNow != null) tinted = BindingTranslator.IsTrue(tintNow.Value);
            string? tint = tinted ? ColorOf(item, "FillColor", "#FFFFFFFF").Hex : null;
            var colorNow = tinted ? _bindings.Now(Spec("FillColor")) : null;
            if (colorNow?.Value is string c) tint = ParseColor(c).Hex;

            string? Picture(string svg, string? color, bool guess = false) => _images.TryResolveSvg(svg, node.Width, node.Height, color, out var src, guess) ? src : null;
            node.ImageSrc = Picture(file, tint);

            if (formulas != null && chosen != null && !chosen.Constant)
            {
                string body = DashboardFormulas.Body(DjsonReader.Obj(Spec("SVGFile"), "Formula"));
                _bindings.AddImageChoice(node, new PlacedFormula(body, formulas.Needed(body, _bindings.Context)), chosen,
                    formulas.Sample(body, _bindings.Context), svg => Picture(svg, tint, true), _images.SvgNames);
            }
            else if (formulas != null && colorNow != null && !colorNow.Constant && node.ImageSrc != null)
            {
                string body = DashboardFormulas.Body(DjsonReader.Obj(Spec("FillColor"), "Formula"));
                _bindings.AddImageChoice(node, new PlacedFormula(body, formulas.Needed(body, _bindings.Context)), colorNow,
                    formulas.Sample(body, _bindings.Context), color => BindingTranslator.ColorFrom(color) is IrColor fill && fill.Hex != "#00000000" ? Picture(file, fill.Hex) : null);
            }

            if (string.IsNullOrEmpty(node.ImageSrc) && !node.Bindings.Exists(b => b.Target == "image.src"))
            {
                _report.Record("SVGItem", ItemOutcome.Dropped, file.Length == 0 ? "names no file" : "its file can't be drawn");
                yield break;
            }
            _report.Record("SVGItem", ItemOutcome.Substituted, "drawn as a picture");
            yield return node;
        }

        /// <summary>
        /// A needle becomes a thin rectangle pivoted by <c>effect.rotation</c>.
        ///
        /// <para>Binding <c>effect.rotation</c> is <b>unverified against firmware</b> — no
        /// factory dashboard binds it, though <c>general.x</c> is bound in two of them, so
        /// arbitrary dotted paths do appear bindable. Emitted so the hardware pass can
        /// settle it; if the wheel rejects it the needle simply sits at its design angle.</para>
        /// </summary>
        private IrNode Needle(JObject item)
        {
            var node = new IrNode
            {
                Kind = IrKind.Rectangle,
                Background = ColorOf(item, "BackgroundColor", "#FFFFFFFF"),
            };
            node.Effect.Rotation = DjsonReader.Num(item, "ActualAngle");
            _report.Notes.Add("needle emitted as a rotated rectangle — "
                            + "binding effect.rotation is unverified on firmware");
            return node;
        }

        /// <summary>
        /// One SimHub shift light is one LED: an on-image and an off-image, switched when
        /// the RPM percentage crosses this LED's share of the bar. When both images are in
        /// the bundle it is emitted exactly that way — an <c>Image.qml</c> whose
        /// <c>image.src</c> flips between the two paths. Without the images it degrades to
        /// an ellipse that appears at the threshold.
        /// </summary>
        private IEnumerable<IrNode> ConvertShiftLight(JObject item, string name)
        {
            int index = Math.Max(1, DjsonReader.Int(item, "LedNumber", 1));
            int total = Math.Max(1, DjsonReader.Int(item, "TotalLeds", 1));
            double threshold = (double)index / (total + 1) * 100.0;

            const string rpmUrl = "v1/gameData/CarSettings_CurrentDisplayedRPMPercent";
            string test = string.Format(CultureInfo.InvariantCulture, "(({0})>={1})",
                ChannelResolver.ChannelRead(rpmUrl),
                threshold.ToString("0.##", CultureInfo.InvariantCulture));
            _report.Channels.Add(rpmUrl);

            bool haveOn = _images.TryResolve(DjsonReader.Str(item, "OnImage"), out var onSrc);
            bool haveOff = _images.TryResolve(DjsonReader.Str(item, "OffImage"), out var offSrc);

            if (haveOn && haveOff)
            {
                var led = new IrNode { Kind = IrKind.Image, Name = name, ImageSrc = offSrc };
                ApplyCommon(item, led);
                led.Bindings.Add(new IrBinding
                {
                    Target = "image.src",
                    Expression = test,
                    Format = ImageSwitch(onSrc, offSrc),
                });
                _report.Record("ShiftLightItem", ItemOutcome.Converted,
                    "on/off images switched at the LED's RPM threshold");
                yield return led;
                yield break;
            }

            var node = new IrNode
            {
                Kind = IrKind.Ellipse,
                Name = name,
                Background = ColorOf(item, "BackgroundColor", "#FFFF0000"),
            };
            ApplyCommon(item, node);
            node.Bindings.Add(new IrBinding
            {
                Target = "general.visible",
                Expression = test,
                Format = JsFormatters.ChainIdentity,
            });

            _report.Record("ShiftLightItem", ItemOutcome.Substituted,
                "LED images not in the bundle — replaced by an RPM-threshold ellipse");
            yield return node;
        }

        /// <summary>Formatter step choosing between two image paths on a boolean result.</summary>
        private static string ImageSwitch(string onSrc, string offSrc)
            => "((function(m){return m[String(_result)]||'';})({'true':"
             + NCalcToJs.JsString(onSrc) + ",'false':" + NCalcToJs.JsString(offSrc) + "}))";

        /// <summary>An on/off image pair switched by <c>Value</c>. With
        /// <c>StackImagesWhenOn</c> the off image stays under the on image, so the two are
        /// emitted separately and only the upper one is switched.</summary>
        private IEnumerable<IrNode> ConvertToggleImage(JObject item, string name)
        {
            string onName = DjsonReader.Str(item, "OnImage"), offName = DjsonReader.Str(item, "OffImage");
            bool haveOn = _images.TryResolve(onName, out var onSrc);
            bool haveOff = _images.TryResolve(offName, out var offSrc);
            if (!haveOn && onName.Length > 0) _report.Notes.Add($"image '{onName}' (item '{name}') not found in the resource archive");
            if (!haveOff && offName.Length > 0) _report.Notes.Add($"image '{offName}' (item '{name}') not found in the resource archive");
            if (!haveOn && !haveOff)
            {
                _report.Record("ToggleImageItem", ItemOutcome.Dropped, "neither image is available");
                yield break;
            }

            bool isOn = DjsonReader.Bool(item, "Value");
            var spec = DjsonReader.Obj(DjsonReader.Obj(item, "Bindings"), "Value");
            var now = _bindings.Now(spec);
            if (now != null && now.Ok && now.Constant) { isOn = BindingTranslator.IsTrue(now.Value); spec = null; }
            string? value = spec == null ? null : _bindings.TranslateExpression(spec);
            string? test = value == null ? null : $"(!!Number({value}))";

            IrNode Picture(string src)
            {
                var n = new IrNode { Kind = IrKind.Image, Name = name, ImageSrc = src };
                ApplyCommon(item, n);
                _bindings.Apply(item, n, "ToggleImageItem");
                return n;
            }

            _report.Record("ToggleImageItem", ItemOutcome.Converted);

            if (DjsonReader.Bool(item, "StackImagesWhenOn") && haveOn && haveOff)
            {
                yield return Picture(offSrc);
                if (test == null && !isOn) yield break;

                var on = Picture(onSrc);
                var visible = on.Bindings.Find(b => b.Target == "general.visible");
                if (test != null && visible != null)
                    visible.Expression = $"(({visible.Expression})&&{test})";
                else if (test != null && on.Visible)
                    on.Bindings.Add(new IrBinding { Target = "general.visible", Expression = test });
                yield return on;
                yield break;
            }

            var node = Picture(isOn ? onSrc : offSrc);
            if (test != null)
            {
                node.Bindings.Add(new IrBinding
                {
                    Target = "image.src",
                    Expression = test,
                    Format = ImageSwitch(onSrc, offSrc),
                });
            }
            yield return node;
        }

        /// <summary>A button has no click target on the wheel, so only its face survives:
        /// the box, plus its caption when it has one.</summary>
        private IEnumerable<IrNode> ConvertButton(JObject item, string name)
        {
            var box = Rectangle(item);
            box.Name = name;
            ApplyCommon(item, box);
            _report.Record("ButtonItem", ItemOutcome.Substituted,
                "rendered as a static box — the wheel has no click target");
            yield return box;

            string caption = DjsonReader.Str(item, "Text");
            if (caption.Length == 0) yield break;

            var label = Text(item);
            label.Name = name + " caption";
            ApplyCommon(item, label);
            label.Background = IrColor.Transparent();
            yield return label;
        }

        // ── Shared property mapping ───────────────────────────────────────────

        private void ApplyCommon(JObject item, IrNode node)
        {
            node.X = DjsonReader.Num(item, "Left");
            node.Y = DjsonReader.Num(item, "Top");
            node.Width = DjsonReader.Num(item, "Width");
            node.Height = DjsonReader.Num(item, "Height");
            node.Visible = DjsonReader.Bool(item, "Visible", true);

            node.Effect.Opacity = Opacity(item);
            node.Effect.Rotation = node.Effect.Rotation != 0
                ? node.Effect.Rotation
                : DjsonReader.Num(item, "Rotation");
            if (DjsonReader.Bool(item, "EnableBlur"))
                node.Effect.BlurRadius = DjsonReader.Num(item, "BlurRadius");
            if (DjsonReader.Bool(item, "BlinkEnabled"))
            {
                node.Effect.BlinkEnabled = true;
                double delay = DjsonReader.Num(item, "BlinkDelay", 250);
                if (delay > 0) node.Effect.BlinkDelay = delay;
            }

            ApplyBorder(item, node);
        }

        /// <summary>The item with the bindings of its border put where the rest is looked for:
        /// the color among its own, widths and radii as they are now.</summary>
        private JObject Resolved(JObject item)
        {
            if (!(DjsonReader.Obj(DjsonReader.Obj(item, "BorderStyle"), "Bindings") is JObject bound)) return item;
            item = (JObject)item.DeepClone();
            var style = (JObject)item["BorderStyle"]!;
            style.Remove("Bindings");
            foreach (var b in bound.Properties())
            {
                if (!(b.Value is JObject spec)) continue;
                if (b.Name == "BorderColor")
                {
                    if (!(item["Bindings"] is JObject own)) item["Bindings"] = own = new JObject();
                    own["BorderColor"] = spec.DeepClone();
                    if (style["BorderColor"] == null) style["BorderColor"] = "#00000000";
                }
                else if (_bindings.Now(spec) is FormulaValue now && now.Ok && now.Value != null) style[b.Name] = BindingTranslator.ToNumber(now.Value);
            }
            return item;
        }

        /// <summary>Borders arrive two ways: a <c>BorderStyle</c> object on newer items, or
        /// flat <c>BorderTop</c>/<c>BorderLeft</c>… properties on older ones. Prefer the
        /// object, since items carrying both leave the flat ones stale.</summary>
        private void ApplyBorder(JObject item, IrNode node)
        {
            var style = DjsonReader.Obj(item, "BorderStyle");
            JObject src = (style != null && style.HasValues) ? style : item;

            double all = DjsonReader.Num(src, "AllBorders");
            node.Border.Top = DjsonReader.Num(src, "BorderTop", all);
            node.Border.Bottom = DjsonReader.Num(src, "BorderBottom", all);
            node.Border.Left = DjsonReader.Num(src, "BorderLeft", all);
            node.Border.Right = DjsonReader.Num(src, "BorderRight", all);

            double allRadius = DjsonReader.Num(src, "AllCornerRadius");
            node.Border.RadiusTopLeft = DjsonReader.Num(src, "RadiusTopLeft", allRadius);
            node.Border.RadiusTopRight = DjsonReader.Num(src, "RadiusTopRight", allRadius);
            node.Border.RadiusBottomLeft = DjsonReader.Num(src, "RadiusBottomLeft", allRadius);
            node.Border.RadiusBottomRight = DjsonReader.Num(src, "RadiusBottomRight", allRadius);

            if (DjsonReader.Has(src, "BorderColor"))
                node.Border.Color = ColorOf(src, "BorderColor", "#00000000");
            else if (DjsonReader.Has(item, "BorderColor"))
                node.Border.Color = ColorOf(item, "BorderColor", "#00000000");

            // general.borderWidth/borderRadius are the uniform shorthand the mzdash
            // renderer uses when every side matches; borderStyle covers the rest.
            node.BorderColor = node.Border.Color;
            node.BorderWidth = node.Border.IsUniformWidth ? node.Border.Top : 0;
            node.BorderRadius = node.Border.IsUniformRadius ? node.Border.RadiusTopLeft : 0;
        }

        /// <summary>SimHub is inconsistent: some items store opacity as 0..1, others as
        /// 0..100. Anything at or below 1 is read as a fraction — a genuine 1% opacity is
        /// invisible and nobody authors it.</summary>
        private static double Opacity(JObject item)
        {
            if (!DjsonReader.Has(item, "Opacity")) return 100;
            double v = DjsonReader.Num(item, "Opacity", 100);
            if (v <= 1.0) v *= 100.0;
            return Math.Max(0, Math.Min(100, v));
        }

        /// <summary>SimHub writes <c>#AARRGGBB</c> and so does mzdash — same channel order,
        /// no swap. Bare <c>#RRGGBB</c> is promoted to fully opaque.</summary>
        internal static IrColor ParseColor(string? value)
        {
            string s = (value ?? "").Trim();
            if (s.StartsWith("#", StringComparison.Ordinal)) s = s.Substring(1);

            if (s.Length == 6) return IrColor.Solid("#FF" + s.ToUpperInvariant());
            if (s.Length == 8) return IrColor.Solid("#" + s.ToUpperInvariant());
            return IrColor.Transparent();
        }

        /// <summary>
        /// Read a colour property that may be either a hex string or a serialised WPF
        /// brush. SimHub uses the object form for gradient fills, and reading it as a
        /// string used to throw — it is what made five stock dashboards unconvertible.
        /// </summary>
        internal static IrColor ColorOf(JObject? item, string name, string fallback = "#00000000")
        {
            var token = item?[name];
            if (token == null || token.Type == JTokenType.Null) return ParseColor(fallback);
            if (token is JValue) return ParseColor(DjsonReader.Str(item, name, fallback));

            var brush = ParseBrush(token);
            return brush ?? ParseColor(fallback);
        }

        /// <summary>Read a XAML <c>LinearGradientBrush</c> as Newtonsoft rendered it —
        /// attributes prefixed with <c>@</c>, and a <c>GradientStop</c> that is an array
        /// for two or more stops but a bare object for exactly one. Null when the token
        /// is not a brush we recognise.</summary>
        private static IrColor? ParseBrush(JToken? token)
        {
            var brush = DjsonReader.Obj(token as JObject, "LinearGradientBrush");
            var stopsHolder = DjsonReader.Obj(brush, "LinearGradientBrush.GradientStops");
            var raw = stopsHolder?["GradientStop"];

            var stops = new List<IrGradientStop>();
            if (raw is JArray arr)
            {
                foreach (var s in arr)
                    if (s is JObject o) AddStop(stops, o);
            }
            else if (raw is JObject single)
            {
                AddStop(stops, single);
            }

            if (stops.Count == 0) return null;

            stops.Sort((a, b) => a.Position.CompareTo(b.Position));
            var gradient = new IrColor { IsGradient = true, Hex = stops[0].Hex };
            gradient.Stops.AddRange(stops);
            return gradient;
        }

        private IrColor ParseGradient(JObject item)
        {
            var fromBrush = ParseBrush(item["Color"]);
            if (fromBrush != null) return fromBrush;

            // LinearShadeItem also carries flat StartColor/EndColor.
            if (!DjsonReader.Has(item, "StartColor") && !DjsonReader.Has(item, "EndColor"))
                return ColorOf(item, "BackgroundColor");

            var color = new IrColor { IsGradient = true };
            color.Stops.Add(new IrGradientStop
            {
                Hex = ColorOf(item, "StartColor", "#FF000000").Hex,
                Position = 0,
            });
            color.Stops.Add(new IrGradientStop
            {
                Hex = ColorOf(item, "EndColor", "#FF000000").Hex,
                Position = 1,
            });
            color.Hex = color.Stops[0].Hex;
            return color;
        }

        private static void AddStop(List<IrGradientStop> into, JObject stop)
        {
            string hex = DjsonReader.Str(stop, "@Color", DjsonReader.Str(stop, "Color", ""));
            if (hex.Length == 0) return;
            string offsetText = DjsonReader.Str(stop, "@Offset", DjsonReader.Str(stop, "Offset", "0"));
            double.TryParse(offsetText, NumberStyles.Float, CultureInfo.InvariantCulture, out double offset);
            into.Add(new IrGradientStop
            {
                Hex = ParseColor(hex).Hex,
                Position = Math.Max(0, Math.Min(1, offset)),
            });
        }

        /// <summary>SimHub stores font weight as a WPF <c>FontWeight</c> name.</summary>
        private static int ParseWeight(string name) => name.Trim().ToLowerInvariant() switch
        {
            "thin" => 100,
            "extralight" or "ultralight" => 200,
            "light" => 300,
            "normal" or "regular" => 400,
            "medium" => 500,
            "semibold" or "demibold" => 600,
            "bold" => 700,
            "extrabold" or "ultrabold" => 800,
            "black" or "heavy" => 900,
            _ => int.TryParse(name, out int n) ? n : 400,
        };

        // System.Windows.HorizontalAlignment / VerticalAlignment: the .djson property
        // names match those WPF types exactly, and Center being the most common value in
        // the corpus (378 of 832 / 505 of 832) is consistent with that reading.
        private static string HAlign(int v) => v switch
        {
            0 => "AlignLeft",
            2 => "AlignRight",
            _ => "AlignCenter",
        };

        private static string VAlign(int v) => v switch
        {
            0 => "AlignTop",
            2 => "AlignBottom",
            _ => "AlignCenter",
        };

        /// <summary>mzdash's <c>linearGauge.gaugeAlignment</c> enum is
        /// <c>AlignLeft</c>/<c>AlignHCenter</c>/<c>AlignRight</c> — it has no vertical
        /// spellings even for a vertical gauge, where the renderer reads Left as "grow
        /// from the near edge". Emitting AlignTop/AlignBottom puts a value outside the
        /// enum into the file (MOZA Dashboard Studio's own element metadata,
        /// <c>:/elementMetaProperty</c>, is the authority here).</summary>
        private static string GaugeAlign(int v) => v switch
        {
            1 => "AlignHCenter",
            2 => "AlignRight",
            _ => "AlignLeft",
        };
    }
}
