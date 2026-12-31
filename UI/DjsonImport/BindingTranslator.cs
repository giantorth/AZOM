using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace Azom.UI.DjsonImport
{
    /// <summary>
    /// Turns a SimHub item's data sources into mzdash <c>binding</c> entries.
    ///
    /// <para>Three mechanisms feed in, in ascending order of difficulty:</para>
    /// <list type="bullet">
    /// <item><c>Models.BuiltIn.*</c> — the data source is implied by the type, so there is
    /// no formula to parse. The bulk of a typical dashboard and the cleanest conversion.</item>
    /// <item><c>Behavior</c> — a named behaviour object with a settings blob. Only
    /// SimpleDash uses it across the whole stock corpus.</item>
    /// <item><c>Bindings</c> — an NCalc formula per target property, which
    /// <see cref="NCalcToJs"/> transpiles to JavaScript the wheel evaluates.</item>
    /// </list>
    /// </summary>
    public sealed class BindingTranslator
    {
        private readonly ChannelResolver _channels;
        private readonly NCalcToJs _js;
        private readonly ImageSet _images;
        private readonly ConversionReport _report;

        public BindingTranslator(ChannelResolver channels, NCalcToJs js, ImageSet images,
                                 ConversionReport report)
        {
            _channels = channels;
            _js = js;
            _images = images;
            _report = report;
        }

        /// <summary>How a BuiltIn item's value should be rendered.</summary>
        private enum Fmt { Raw, Int, OneDecimal, TwoDecimals, Gear, LapTime, Delta }

        /// <summary>BuiltIn type leaf → the SimHub property it displays, plus its format.
        /// Expressed as SimHub property paths rather than channel URLs so the whole set
        /// runs through <see cref="ChannelResolver"/> and inherits the alias table.</summary>
        private static readonly Dictionary<string, (string prop, Fmt fmt)> BuiltInSources =
            new Dictionary<string, (string, Fmt)>(StringComparer.OrdinalIgnoreCase)
            {
                ["SpeedText"]                 = ("DataCorePlugin.GameData.SpeedKmh", Fmt.Int),
                ["GearText"]                  = ("DataCorePlugin.GameData.Gear", Fmt.Gear),
                ["RPMText"]                   = ("DataCorePlugin.GameData.Rpms", Fmt.Int),
                ["LapText"]                   = ("DataCorePlugin.GameData.CurrentLap", Fmt.Int),
                ["RacePositionText"]          = ("DataCorePlugin.GameData.Position", Fmt.Int),

                ["CurrentLapTime"]            = ("DataCorePlugin.GameData.CurrentLapTime", Fmt.LapTime),
                ["BestLapTime"]               = ("DataCorePlugin.GameData.BestLapTime", Fmt.LapTime),
                ["LastLapTime"]               = ("DataCorePlugin.GameData.LastLapTime", Fmt.LapTime),
                ["PersonalBestLapTime"]       = ("DataCorePlugin.GameData.AllTimeBest", Fmt.LapTime),

                ["FuelText"]                  = ("DataCorePlugin.GameData.Fuel", Fmt.OneDecimal),
                ["FuelRemainingLapsText"]     = ("DataCorePlugin.GameData.FuelLaps", Fmt.OneDecimal),
                ["FuelLastLapText"]           = ("DataCorePlugin.GameData.FuelConsumeLap", Fmt.TwoDecimals),

                ["TyreWearText"]              = ("DataCorePlugin.GameData.TyresWearAvg", Fmt.Int),
                ["TyreTemperatureText"]       = ("DataCorePlugin.GameData.TyresTemperatureAvg", Fmt.Int),
                ["TyrePressureText"]          = ("DataCorePlugin.GameData.TyrePressureFrontLeft", Fmt.TwoDecimals),
                ["TyreFrontLeftTempText"]     = ("DataCorePlugin.GameData.TyreTemperatureFrontLeft", Fmt.Int),
                ["TyreFrontRightTempText"]    = ("DataCorePlugin.GameData.TyreTemperatureFrontRight", Fmt.Int),
                ["TyreBackLeftTempText"]      = ("DataCorePlugin.GameData.TyreTemperatureRearLeft", Fmt.Int),
                ["TyreBackRightTempText"]     = ("DataCorePlugin.GameData.TyreTemperatureRearRight", Fmt.Int),

                ["FuelLiterPerLapsText"]      = ("DataCorePlugin.Computed.Fuel_LitersPerLap", Fmt.TwoDecimals),
                ["LiveDeltaToBestText"]       = ("DataCorePlugin.GameData.DeltaToSessionBest", Fmt.Delta),

                ["OilTemperatureText"]        = ("DataCorePlugin.GameData.OilTemperature", Fmt.Int),
            };

        /// <summary>Behavior <c>$type</c> leaf → source property + format. The behaviour's
        /// own <c>Settings</c> refine the format where it matters (see
        /// <see cref="RefineTimespanFormat"/>).</summary>
        private static readonly Dictionary<string, (string prop, Fmt fmt)> BehaviorSources =
            new Dictionary<string, (string, Fmt)>(StringComparer.OrdinalIgnoreCase)
            {
                ["SessionBestTime"]      = ("DataCorePlugin.GameData.BestLapTime", Fmt.LapTime),
                ["LastLapTime"]          = ("DataCorePlugin.GameData.LastLapTime", Fmt.LapTime),
                ["LapTime"]              = ("DataCorePlugin.GameData.CurrentLapTime", Fmt.LapTime),
                ["Speed"]                = ("DataCorePlugin.GameData.SpeedKmh", Fmt.Int),
                ["RPM"]                  = ("DataCorePlugin.GameData.Rpms", Fmt.Raw),
                ["LapPercentage"]        = ("DataCorePlugin.GameData.TrackPositionPercent", Fmt.Raw),
                ["CurrentGearBehavior"]  = ("DataCorePlugin.GameData.Gear", Fmt.Gear),
            };

        /// <summary>BuiltIn types with no representable data source on the wheel.</summary>
        private static readonly Dictionary<string, string> BuiltInUnsupported =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["GameNotification"]                   = "no event channel in mzdash",
                ["ComputerCPULoadText"]                = "PC statistic, not vehicle telemetry",
                ["ComputerMemoryLoadText"]             = "PC statistic, not vehicle telemetry",
                ["TimeText"]                           = "no host clock channel",
                ["LeaderBoardBackground"]              = "multi-opponent data has no wheel channel",
                ["LeaderboardOpponentPositionText"]    = "multi-opponent data has no wheel channel",
                ["LeaderboardOpponentNameText"]        = "multi-opponent data has no wheel channel",
                ["LeaderboardOpponentGap"]             = "multi-opponent data has no wheel channel",
                ["LeaderboardOpponentBestLap"]         = "multi-opponent data has no wheel channel",
                ["LeaderboardOpponentDelta"]           = "multi-opponent data has no wheel channel",
                ["LeaderboardOpponentCurrentLapText"]  = "multi-opponent data has no wheel channel",
            };

        /// <summary>True when the type is a BuiltIn we know we cannot represent.</summary>
        public static bool IsUnsupportedBuiltIn(string shortType, out string reason)
            => BuiltInUnsupported.TryGetValue(shortType, out reason!);

        // ── Entry point ───────────────────────────────────────────────────────

        /// <summary>The canvas has enough units for whole ones to place things well.</summary>
        internal bool CanvasUnitsFine { get; set; } = true;

        /// <summary>Where the items being converted sit.</summary>
        internal FormulaContext Context
        {
            get => _js.Context;
            set => _js.Context = value;
        }

        internal DashboardFormulas? Formulas => _channels.Formulas;

        /// <summary>Attach every binding this item implies to <paramref name="node"/>.
        /// Returns false when the item's sole purpose was a data source we could not
        /// resolve, so the caller can drop it rather than emit a dead widget.</summary>
        public bool Apply(JObject item, IrNode node, string shortType)
        {
            string shown = DjsonReader.Str(item, PageMerger.Shown);
            if (shown.Length > 0) node.Conditions.Add(new IrCondition { Js = shown, ShownAtRest = DjsonReader.Bool(item, PageMerger.AtRest) });
            bool builtInOk = ApplyBuiltIn(item, node, shortType);
            ApplyBehavior(item, node);
            ApplyFormulaBindings(item, node);
            return builtInOk;
        }

        private bool ApplyBuiltIn(JObject item, IrNode node, string shortType)
        {
            if (!BuiltInSources.TryGetValue(shortType, out var src)) return true;

            // GearText carries its own blink settings; mzdash has the same effect natively.
            if (string.Equals(shortType, "GearText", StringComparison.OrdinalIgnoreCase)
                && DjsonReader.Bool(item, "GearBlinkText"))
            {
                node.Effect.BlinkEnabled = true;
                double delay = DjsonReader.Num(item, "GearBlinkDelay", 250);
                if (delay > 0) node.Effect.BlinkDelay = delay;
            }

            return BindValue(node, "text.text", src.prop, src.fmt);
        }

        private void ApplyBehavior(JObject item, IrNode node)
        {
            var behavior = DjsonReader.Obj(item, "Behavior");
            if (behavior == null) return;

            string leaf = DjsonReader.ShortTypeName(behavior);
            if (!BehaviorSources.TryGetValue(leaf, out var src))
            {
                _report.Notes.Add($"behaviour '{leaf}' is not mapped — item left static");
                return;
            }

            var settings = DjsonReader.Obj(behavior, "Settings");
            Fmt fmt = RefineTimespanFormat(src.fmt, settings);

            // A gauge behaviour drives the gauge value; everything else drives text.
            string target = node.Kind == IrKind.LinearGauge ? "linearGauge.value"
                          : node.Kind == IrKind.CircularGauge ? "circularGauge.value"
                          : "text.text";

            BindValue(node, target, src.prop, target == "text.text" ? fmt : Fmt.Raw);
        }

        /// <summary>SimHub's timespan behaviours carry their own precision settings; honour
        /// the ones that change which formatter is right.</summary>
        private static Fmt RefineTimespanFormat(Fmt fmt, JObject? settings)
        {
            if (fmt != Fmt.LapTime || settings == null) return fmt;
            if (DjsonReader.Bool(settings, "AlwaysAppendSign")) return Fmt.Delta;
            if (!DjsonReader.Bool(settings, "ForceMinutes", true)) return Fmt.Delta;
            return fmt;
        }

        private void ApplyFormulaBindings(JObject item, IrNode node)
        {
            var bindings = DjsonReader.Obj(item, "Bindings");
            if (bindings == null) return;

            foreach (var prop in bindings.Properties())
            {
                if (prop.Value is not JObject spec) continue;

                // TargetPropertyName is optional — 59 bindings in the stock corpus omit
                // it and the dictionary key is the only source of the target.
                string sourceTarget = DjsonReader.Str(spec, "TargetPropertyName", prop.Name);

                // A widget's page selector is handled by the widget inliner, which turns it
                // into per-page visibility — not a binding on the host node.
                if (sourceTarget == "InitialScreenIndex" || sourceTarget == "Repetitions") continue;
                // So are the position of a container and the picture of an SVG.
                if (node.Kind == IrKind.Layer && (sourceTarget == "Left" || sourceTarget == "Top")) continue;
                if (SvgTargets.Contains(sourceTarget) || (sourceTarget == "FillColor" && node.Kind == IrKind.Image)) continue;

                // A toggle image's state is handled by its converter, which switches the
                // two images on it.
                if (sourceTarget == "Value" && node.Kind == IrKind.Image) continue;

                string? target = MapTarget(sourceTarget, node.Kind);
                if (target == null)
                {
                    _report.Notes.Add(node.Kind == IrKind.Layer
                        ? $"'{sourceTarget}' is bound on a container — a flattened layer has no "
                          + "geometry or colour of its own, so its children keep their design-time values"
                        : $"binding target '{sourceTarget}' has no mzdash equivalent");
                    continue;
                }

                if (PageTable(spec, target) is string table)
                {
                    if (target == "general.visible") node.Conditions.Add(new IrCondition { Js = table, ShownAtRest = node.Visible });
                    else node.Bindings.Add(new IrBinding { Target = target, Expression = table });
                    if (target == "general.visible") node.Visible = true;
                    continue;
                }

                var formula = DjsonReader.Obj(spec, "Formula");
                string expression = DjsonReader.Str(formula, "Expression");
                if (expression.Length == 0) continue;

                if (ApplyJavaScript(node, target, spec, formula, expression)) continue;

                // Colour and image targets need text — a "#RRGGBB" or an image path.
                // Borrowed channels are numeric, so an expression only SimHub can evaluate
                // has nowhere to put such a value; offloading would land a number in the
                // slot and render black or blank. Keep the design-time value and report it.
                bool textResult = IsColorTarget(target) || target == "image.src";
                var t = _js.Translate(expression, allowOffload: !textResult, DeclaredJavaScript(formula));
                if (!t.Ok)
                {
                    NoteFailure(expression, t);
                    continue;
                }
                foreach (var u in t.Urls) _report.Channels.Add(u);
                foreach (var note in t.Notes) _report.Notes.Add(note);

                if (target == "image.src")
                {
                    AddImageBinding(node, t, expression);
                    continue;
                }

                if (target == "general.visible") node.Visible = true;

                int mode = DjsonReader.Int(spec, "Mode", 2);
                if (mode == 4)
                {
                    node.Bindings.Add(new IrBinding
                    {
                        Target = target,
                        Expression = BuildGradient(spec, t.Js),
                        Format = JsFormatters.ChainIdentity,
                    });
                    continue;
                }

                node.Bindings.Add(new IrBinding
                {
                    Target = target,
                    Expression = t.Js,
                    Format = FormatChainFor(spec, target),
                });
            }
        }

        private static readonly HashSet<string> SvgTargets = new HashSet<string>(StringComparer.Ordinal) { "SVGFile", "SVGUrl", "UseFillColor" };

        // ── JavaScript ────────────────────────────────────────────────────────

        private static readonly System.Text.RegularExpressions.Regex s_property = new System.Text.RegularExpressions.Regex(
            @"^\s*(?:return\s+)?\$prop\(\s*(?:'([^']+)'|""([^""]+)"")\s*\)\s*;?\s*$");
        private static readonly System.Text.RegularExpressions.Regex s_ncalcProperty = new System.Text.RegularExpressions.Regex(@"^\s*\[([^\[\]]+)\]\s*$");

        /// <summary>The formula as JavaScript for SimHub, or empty when the wheel should get it.</summary>
        internal string JavaScriptOf(JObject? formula, string target)
        {
            if (Formulas == null) return "";
            string body = DashboardFormulas.Body(formula);
            if (body.Length > 0)
            {
                // One the wheel has a channel for needs no carrying.
                var simple = s_property.Match(body);
                return simple.Success && !IsColorTarget(target) && _channels.HasChannel(simple.Groups[1].Value + simple.Groups[2].Value) ? "" : body;
            }
            string expression = DjsonReader.Str(formula, "Expression");
            var property = s_ncalcProperty.Match(expression);
            // Text and colors no channel has, which a number couldn't bring over.
            if (property.Success && (target == "text.text" || IsColorTarget(target)) && !_channels.HasChannel(property.Groups[1].Value))
                return $"return $prop({NCalcToJs.JsString(property.Groups[1].Value)});";
            return DeclaredJavaScript(formula) == null && NCalcToJs.LooksLikeJavaScript(expression)
                && !_js.Translate(expression, allowOffload: false, declaredJavaScript: false).Ok ? expression : "";
        }

        /// <summary>Resolve a JavaScript formula: into the node when the user's settings fix its
        /// value, else over a borrowed channel. False when it isn't one.</summary>
        private bool ApplyJavaScript(IrNode node, string target, JObject spec, JObject? formula, string expression)
        {
            string body = JavaScriptOf(formula, target);
            if (body.Length == 0) return false;

            string format = DjsonReader.Str(spec, "FormatString");
            var now = Formulas!.Evaluate(body, Context);
            Baked(now);
            if (now.Ok && now.Constant && DjsonReader.Int(spec, "Mode", 2) != 4)
            {
                SetFixed(node, target, now.Value, format);
                return true;
            }

            var placed = new PlacedFormula(body, Formulas.Needed(body, Context));
            if (target == "general.visible")
            {
                // One hidden in the design is only meant to show at times.
                node.Conditions.Add(new IrCondition { Formula = placed, Reads = now.Live, ShownAtRest = node.Visible || IsTrue(now.Value) });
                node.Visible = true;
                return true;
            }
            if (_channels.Carrier == null) return true;

            if (DjsonReader.Int(spec, "Mode", 2) == 4)
            {
                var number = Ask(CarryKind.Number, placed, node, target, now);
                node.Bindings.Add(new IrBinding { Target = target, Expression = BuildGradient(spec, number.Token) });
                return true;
            }

            var samples = Formulas.Sample(body, Context);
            var values = samples.Values.ToList();
            CarriedValue carried;
            if (target == "image.src")
            {
                AddImageChoice(node, placed, now, samples, name => _images.TryResolve(name, out var src) ? src : null);
                return true;
            }
            if (target == "effect.blinkEnabled") carried = Ask(CarryKind.Flag, placed, node, target, now);
            else if (IsColorTarget(target))
            {
                if (target == "general.backgroundColor" && node.Background.IsGradient && values.Any(v => ColorFrom(v) == null)) return true;
                var colors = values.Select(ColorFrom).Where(c => c != null).Select(c => WheelColor(c!)).ToList();
                if (samples.Nothing || values.Any(v => ColorFrom(v) == null)) colors.Add(WheelColor(ColorAt(node, target)));
                colors = colors.Distinct().OrderBy(c => c, StringComparer.Ordinal).ToList();
                if (samples.Settled && colors.Count == 1 && values.Count > 0)
                {
                    SetFixed(node, target, values[0], "");
                    return true;
                }
                carried = samples.Settled && colors.Count > 1 && colors.Count <= MaxChoices
                    ? Ask(CarryKind.Choice, placed, node, target, now, choices: colors)
                    : Ask(CarryKind.Color, placed, node, target, now, otherwise: WheelColor(ColorAt(node, target)));
            }
            else if (target == "text.text")
            {
                var texts = values.Select(v => format.Length > 0 && !(v is string) ? DashboardFormulas.Format(v, format, false) : ToText(v)).ToList();
                bool fits = texts.All(Formulas.FitsShortText);
                string source = Formulas.Reachable(body);
                if (!fits && samples.Settled && texts.Count <= MaxChoices && texts.All(t => t.Length == 0 || source.Contains("'" + t + "'") || source.Contains("\"" + t + "\"")))
                {
                    if (samples.Nothing && !texts.Contains("")) texts.Insert(0, "");
                    if (texts.Count == 1) { SetFixed(node, target, texts[0], ""); return true; }
                    carried = Ask(CarryKind.Choice, placed, node, target, now, choices: texts, format: format);
                }
                else
                {
                    carried = Ask(IsLong(texts, now) ? CarryKind.LongText : CarryKind.Text, placed, node, target, now, format: format);
                    var lengths = texts.Where(t => t.Length > 0).Select(t => t.Length).OrderBy(l => l).ToList();
                    if (lengths.Count > 0) carried.Length = Math.Max(carried.Length, carried.Kind == CarryKind.LongText ? Math.Min(40, lengths[lengths.Count - 1]) : Math.Max(2, lengths[lengths.Count / 2]));
                }
            }
            else
            {
                var numbers = values.Select(ToNumber).Distinct().OrderBy(n => n).Cast<object>().ToList();
                // Sampling can miss a branch: sums of what it saw aren't sure to be all there is.
                string source = Formulas.Reachable(body);
                bool written = numbers.All(n => System.Text.RegularExpressions.Regex.IsMatch(source, @"(?<![\w.])" + System.Text.RegularExpressions.Regex.Escape(DashboardCarrier.Literal(n).TrimStart('-')) + @"(?![\w.])"));
                bool size = target == "general.x" || target == "general.y" || target == "general.width" || target == "general.height" || target == "text.fontSize" || target == "effect.opacity";
                carried = samples.Settled && !samples.Nothing && numbers.Count > 1 && numbers.Count <= MaxChoices && (written || !size)
                    ? Ask(CarryKind.Choice, placed, node, target, now, choices: numbers)
                    : Ask(size && CanvasUnitsFine ? CarryKind.Size : CarryKind.Number, placed, node, target, now, otherwise: NumberAt(node, target));
            }
            // Previews and the time before the first data show the fixed color.
            if (now.Ok && IsColorTarget(target) && !IrFlattener.IsVisible(ColorAt(node, target))) SetFixed(node, target, now.Value, format);
            node.Bindings.Add(new IrBinding { Target = target, Expression = carried.Token, Settle = now.Ok ? (n, b) => Settle(n, b, now.Value, format) : null });
            return true;
        }

        private void Settle(IrNode node, IrBinding b, object? value, string format)
        {
            if (b.Target == "text.text" || b.Target == "effect.blinkEnabled" || IsColorTarget(b.Target)) SetFixed(node, b.Target, value, format);
            else if (value != null)
            {
                double n = ToNumber(value) * b.Scale + b.Offset;
                if (b.Target != "text.fontSize") SetFixed(node, b.Target, n, "");
                else if (node.Text != null && n > 0) node.Text.FontSize = n;
            }
        }

        /// <summary>The number of the page a selector picks, as the wheel reads it.</summary>
        internal string CarryPage(string body, IEnumerable<int> pages, string file, IEnumerable<string> reads)
            => _channels.Carrier!.Ask(CarryKind.Choice, new[] { new PlacedFormula(body, Formulas!.Needed(body, Context)) }, "", null,
                pages.Select(p => (object)(double)p), "page of " + file, reads).Token;

        /// <summary>A value that <see cref="PageMerger"/> lets the wheel look up by page.</summary>
        private static string? PageTable(JObject spec, string target)
        {
            if (!(spec[PageMerger.Table] is JArray values)) return null;
            string Value(JToken v) => IsColorTarget(target) ? NCalcToJs.JsString(ColorFrom((string?)v) is IrColor c ? WheelColor(c) : "#00000000")
                : v.Type == JTokenType.String ? NCalcToJs.JsString((string)v!) : v.Type == JTokenType.Boolean ? ((bool)v ? "true" : "false")
                : ((double)v).ToString("R", CultureInfo.InvariantCulture);
            return $"([{string.Join(",", values.Select(Value))}][{DjsonReader.Str(spec, PageMerger.Selector)}])";
        }

        // Four bits.
        private const int MaxChoices = 16;

        /// <summary>A text as such, rather than a number, a time or an abbreviation.</summary>
        private bool IsLong(List<string> texts, FormulaValue now)
        {
            if (now.Value is string s && s.Length > 0) return !Formulas!.FitsShortText(s);
            // Made-up values put text into numbers too, so ask what the properties are about.
            return texts.Any(t => !Formulas!.FitsShortText(t)) && now.Live.Any(p => s_textual.IsMatch(p));
        }

        private static readonly System.Text.RegularExpressions.Regex s_textual = new System.Text.RegularExpressions.Regex(
            @"(Name|Driver|Track|Model|Message|Status|Title|Text|Event|Location)\w*$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        private CarriedValue Ask(CarryKind kind, PlacedFormula formula, IrNode node, string target, FormulaValue now,
                                 object? otherwise = null, IEnumerable<object>? choices = null, string format = "")
            => _channels.Carrier!.Ask(kind, new[] { formula }, format, otherwise, choices,
                $"{node.Name} {target.Substring(target.IndexOf('.') + 1)}: {IrFlattener.Short(formula.Body)}", now.Live);

        private void Baked(FormulaValue value)
        {
            if (value.Constant) _report.Settings.UnionWith(value.Settings);
        }

        /// <summary>Which image a formula picks, out of the names it was seen to give and those
        /// it contains.</summary>
        internal void AddImageChoice(IrNode node, PlacedFormula formula, FormulaValue now, FormulaSamples samples, Func<string, string?> resolve,
                                     Func<string, IEnumerable<string>>? complete = null)
        {
            string source = Formulas!.Reachable(formula.Body);
            var found = new List<(string Name, string Src)>();
            var names = samples.Values.OfType<string>().Concat(System.Text.RegularExpressions.Regex.Matches(source, "'([^'\\\\\n]{1,80})'|\"([^\"\\\\\n]{1,80})\"")
                .Cast<System.Text.RegularExpressions.Match>().Select(m => m.Groups[1].Value + m.Groups[2].Value));
            if (complete != null)
            {
                var all = names.ToList();
                names = all.Concat(all.Where(n => n.EndsWith("-", StringComparison.Ordinal) || n.EndsWith("_", StringComparison.Ordinal)).SelectMany(complete));
            }
            if (now.Value is string current) names = new[] { current }.Concat(names);
            foreach (var name in names.Distinct())
            {
                if (found.Count == MaxImages) break;
                if (name.Length > 0 && resolve(name) is string src) found.Add((name, src));
            }
            if (found.Count == 0)
            {
                _report.Notes.Add("image binding kept static — its formula names no image the bundle has: " + Truncate(formula.Body));
                return;
            }
            if (now.Value is string shown && resolve(shown) is string first) node.ImageSrc = first;
            if (_channels.Carrier == null) return;
            var carried = Ask(CarryKind.Choice, formula, node, "image.src", now, choices: new object[] { "" }.Concat(found.Select(f => (object)f.Name)));
            node.Bindings.Add(new IrBinding { Target = "image.src", Expression = carried.Token, Format = ImageMap(found) });
        }

        private const int MaxImages = 31;

        internal static string ImageMap(IEnumerable<(string Name, string Src)> images)
            => "((function(m){var k=String(_result);return m.hasOwnProperty(k)?m[k]:'';})({"
             + string.Join(",", images.Select(i => NCalcToJs.JsString(i.Name) + ":" + NCalcToJs.JsString(i.Src))) + "}))";

        /// <summary>A formula's value for the converter itself: fixed, or as it is now.</summary>
        internal FormulaValue? Now(JObject? spec)
        {
            var formula = DjsonReader.Obj(spec, "Formula");
            if (Formulas == null || DashboardFormulas.Body(formula).Length == 0) return null;
            var value = Formulas.Evaluate(formula, Context);
            Baked(value);
            return value;
        }

        internal static double ToNumber(object? v) => v switch
        {
            double d => d,
            bool b => b ? 1 : 0,
            TimeSpan t => t.TotalSeconds,
            string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) => d,
            _ => 0,
        };

        internal static bool IsTrue(object? v) => v is string s ? s.Trim().StartsWith("t", StringComparison.OrdinalIgnoreCase) || ToNumber(s) != 0 : ToNumber(v) != 0;

        private static string ToText(object? v) => v is bool b ? (b ? "True" : "False") : Convert.ToString(v, CultureInfo.InvariantCulture) ?? "";

        internal static IrColor? ColorFrom(object? v)
        {
            string s = (v as string ?? "").Trim();
            switch (s.ToLowerInvariant())
            {
                case "transparent": return IrColor.Transparent();
                case "white": return IrColor.Solid("#FFFFFFFF");
                case "black": return IrColor.Solid("#FF000000");
                case "red": return IrColor.Solid("#FFFF0000");
                case "green": return IrColor.Solid("#FF008000");
                case "yellow": return IrColor.Solid("#FFFFFF00");
                case "orange": return IrColor.Solid("#FFFFA500");
                case "blue": return IrColor.Solid("#FF0000FF");
            }
            return System.Text.RegularExpressions.Regex.IsMatch(s, "^#?([0-9a-fA-F]{6}|[0-9a-fA-F]{8})$") ? DjsonToIr.ParseColor(s) : null;
        }

        /// <summary>A color as a binding gives it: opaque ones without alpha, as factory dashboards do.</summary>
        internal static string WheelColor(IrColor c)
            => c.Hex.StartsWith("#FF", StringComparison.OrdinalIgnoreCase) && c.Hex.Length == 9 ? "#" + c.Hex.Substring(3)
             : c.Hex.StartsWith("#00", StringComparison.Ordinal) && c.Hex.Length == 9 ? "#00000000" : c.Hex;

        private static IrColor ColorAt(IrNode node, string target) => target switch
        {
            "text.fontColor" => node.Text?.Color ?? IrColor.Transparent(),
            "borderStyle.borderColor" or "ellipse.borderColor" => node.Border.Color,
            "linearGauge.gaugeColor" or "circularGauge.gaugeColor" => node.Gauge?.GaugeColor ?? IrColor.Transparent(),
            "linearGauge.backgroundColor" or "circularGauge.backgroundColor" => node.Gauge?.BackgroundColor ?? IrColor.Transparent(),
            _ => node.Background,
        };

        private static object? NumberAt(IrNode node, string target) => target switch
        {
            "general.x" => node.X,
            "general.y" => node.Y,
            "general.width" => node.Width,
            "general.height" => node.Height,
            "text.fontSize" => node.Text?.FontSize / (node.Text?.WidthCorrection ?? 1),
            "effect.opacity" => node.Effect.Opacity,
            "effect.rotation" => node.Effect.Rotation,
            _ => null,
        };

        /// <summary>Put a value that won't change where its binding would have.</summary>
        private void SetFixed(IrNode node, string target, object? value, string format)
        {
            if (IsColorTarget(target))
            {
                var color = ColorFrom(value) ?? (target == "general.backgroundColor" ? GradientFrom(value) : null);
                if (color == null) return;
                switch (target)
                {
                    case "text.fontColor": if (node.Text != null) node.Text.Color = color; break;
                    case "borderStyle.borderColor":
                    case "ellipse.borderColor": node.Border.Color = node.BorderColor = color; break;
                    case "linearGauge.gaugeColor":
                    case "circularGauge.gaugeColor": if (node.Gauge != null) node.Gauge.GaugeColor = color; break;
                    case "circularGauge.backgroundColor": if (node.Gauge != null) node.Gauge.BackgroundColor = color; break;
                    case "linearGauge.backgroundColor": if (node.Gauge != null) node.Gauge.BackgroundColor = node.Background = color; break;
                    default: node.Background = color; break;
                }
                return;
            }
            if (target == "general.visible") { node.Visible = IsTrue(value); return; }
            if (target == "text.text")
            {
                if (node.Text != null) node.Text.Text = value == null ? "" : format.Length > 0 && !(value is string) ? DashboardFormulas.Format(value, format, false) : ToText(value);
                return;
            }
            if (target == "image.src") { node.ImageSrc = value is string name && _images.TryResolve(name, out var src) ? src : ""; return; }
            if (value == null) return;
            double n = ToNumber(value);
            switch (target)
            {
                case "effect.blinkEnabled": node.Effect.BlinkEnabled = IsTrue(value); break;
                case "general.x": node.X = n; break;
                case "general.y": node.Y = n; break;
                case "general.width": node.Width = Math.Max(0, n); break;
                case "general.height": node.Height = Math.Max(0, n); break;
                case "effect.opacity": node.Effect.Opacity = Math.Max(0, Math.Min(100, n)); break;
                case "effect.rotation": node.Effect.Rotation = n; break;
                case "text.fontSize": if (node.Text != null && n > 0) node.Text.FontSize = n * node.Text.WidthCorrection; break;
                case "linearGauge.value":
                case "circularGauge.value": if (node.Gauge != null) node.Gauge.Value = n; break;
                case "linearGauge.minimum":
                case "circularGauge.minimum": if (node.Gauge != null) node.Gauge.Minimum = n; break;
                case "linearGauge.maximum":
                case "circularGauge.maximum": if (node.Gauge != null) node.Gauge.Maximum = n; break;
            }
        }

        /// <summary>
        /// Translate one binding's formula to wheel JS, offloading to SimHub when the wheel
        /// cannot evaluate it. For callers that need the expression itself rather than a
        /// binding on a node — the widget page selector, whose one value drives the
        /// visibility of every inlined page. Null when it could not be carried.
        /// </summary>
        public string? TranslateExpression(JObject spec)
        {
            if (PageTable(spec, "") is string table) return table;
            var formula = DjsonReader.Obj(spec, "Formula");
            string expression = DjsonReader.Str(formula, "Expression");
            if (expression.Length == 0) return null;

            string body = JavaScriptOf(formula, "");
            if (body.Length > 0)
            {
                var now = Formulas!.Evaluate(body, Context);
                return _channels.Carrier?.Ask(CarryKind.Number, new[] { new PlacedFormula(body, Formulas.Needed(body, Context)) }, "", null, null,
                                              IrFlattener.Short(body), now.Live).Token;
            }

            var t = _js.Translate(expression, allowOffload: true, DeclaredJavaScript(formula));
            if (!t.Ok)
            {
                NoteFailure(expression, t);
                return null;
            }
            foreach (var u in t.Urls) _report.Channels.Add(u);
            foreach (var note in t.Notes) _report.Notes.Add(note);
            return t.Js;
        }

        /// <summary>SimHub writes <c>Formula.Interpreter: 1</c> on a JavaScript formula and
        /// omits the field for NCalc. Null when absent or not a number, leaving the shape
        /// check to decide.</summary>
        private static bool? DeclaredJavaScript(JObject? formula)
            => formula?["Interpreter"] is JValue { Type: JTokenType.Integer } v
                ? (long)v == 1
                : (bool?)null;

        /// <summary>Pick the chain step that renders the value. A <c>FormatString</c> on the
        /// binding decides it; otherwise a text target stringifies and anything else (a
        /// gauge value, a colour, a visibility flag) passes through untouched.</summary>
        private static string FormatChainFor(JObject spec, string target)
        {
            string format = DjsonReader.Str(spec, "FormatString").Trim();
            if (format.Length > 0)
            {
                if (format.IndexOf("mm", StringComparison.Ordinal) >= 0
                    && format.IndexOf("ss", StringComparison.Ordinal) >= 0)
                    return JsFormatters.ChainLapTime;

                int decimals = DecimalsInSpec(format);
                if (decimals >= 0) return JsFormatters.ChainDecimals(decimals);
            }
            return JsFormatters.ChainIdentity;
        }

        /// <summary>
        /// A formula that picks an image by name — <c>if([Rpm] &gt; 85, 'LEDSOFF',
        /// 'LEDSBLUE')</c>. The condition runs on the wheel; the name it produces is
        /// mapped to the image's <c>MD5/…</c> path in the formatter step, from the string
        /// literals the formula contains. Every named image is pulled into the bundle so
        /// the path resolves. A formula that builds names dynamically (<c>'tyre-' + [n]</c>)
        /// has no literals to map and keeps the static image.
        /// </summary>
        private void AddImageBinding(IrNode node, TranspileResult t, string expression)
        {
            var map = new System.Text.StringBuilder("{");
            int mapped = 0;
            foreach (var name in t.StringLiterals.Distinct())
            {
                if (!_images.TryResolve(name, out var src))
                {
                    _report.Notes.Add($"image '{name}' chosen by a formula was not found in the resource archive");
                    continue;
                }
                if (mapped++ > 0) map.Append(',');
                map.Append(NCalcToJs.JsString(name)).Append(':').Append(NCalcToJs.JsString(src));
            }
            map.Append('}');

            if (mapped == 0)
            {
                _report.Notes.Add("image binding kept static — its formula names no image the bundle has: "
                                + Truncate(expression));
                return;
            }

            node.Bindings.Add(new IrBinding
            {
                Target = "image.src",
                Expression = t.Js,
                Format = "((function(m){var k=String(_result);return m.hasOwnProperty(k)?m[k]:'';})("
                       + map + "))",
            });
        }

        /// <summary>True for mzdash targets whose value is a colour string.</summary>
        private static bool IsColorTarget(string target)
            => target.EndsWith("Color", StringComparison.OrdinalIgnoreCase);

        private static int DecimalsInSpec(string spec)
        {
            foreach (char c in spec)
                if (c != '0' && c != '#' && c != '.' && c != ',') return -1;
            int dot = spec.IndexOf('.');
            if (dot < 0) return 0;
            int n = 0;
            for (int i = dot + 1; i < spec.Length; i++)
                if (spec[i] == '0' || spec[i] == '#') n++;
            return n;
        }

        /// <summary>Bind one target to a plain property read, with a canned formatter.</summary>
        private bool BindValue(IrNode node, string target, string property, Fmt fmt)
        {
            var r = _channels.Resolve(property);
            if (!r.IsUsable)
            {
                _report.NoteUnresolvedProperty(property);
                return false;
            }
            foreach (var u in r.Urls) _report.Channels.Add(u);

            node.Bindings.Add(new IrBinding
            {
                Target = target,
                Expression = r.Js,
                Format = ChainFor(fmt),
            });
            return true;
        }

        private static string ChainFor(Fmt fmt) => fmt switch
        {
            Fmt.Int => JsFormatters.ChainDecimals(0),
            Fmt.OneDecimal => JsFormatters.ChainDecimals(1),
            Fmt.TwoDecimals => JsFormatters.ChainDecimals(2),
            Fmt.Gear => JsFormatters.ChainGear,
            Fmt.LapTime => JsFormatters.ChainLapTime,
            Fmt.Delta => JsFormatters.ChainDelta,
            _ => JsFormatters.ChainIdentity,
        };

        private void NoteFailure(string expression, TranspileResult t)
        {
            foreach (var p in t.Problems)
            {
                // Pull the property name back out so the report can aggregate by
                // property rather than by the expression that happened to mention it.
                const string marker = "property [";
                int at = p.IndexOf(marker, StringComparison.Ordinal);
                if (at >= 0)
                {
                    int close = p.IndexOf(']', at + marker.Length);
                    if (close > 0)
                    {
                        _report.NoteUnresolvedProperty(
                            p.Substring(at + marker.Length, close - at - marker.Length));
                        continue;
                    }
                }
                _report.Notes.Add($"formula dropped: {p} — {Truncate(expression)}");
            }
        }

        private static string Truncate(string s)
            => s.Length <= 90 ? s : s.Substring(0, 87) + "...";

        /// <summary>The gradient DashboardFormulas' createtwocolorsgradient and
        /// createthreecolorsgradient write as <c>gradient|color@percent|…</c>.</summary>
        private static IrColor? GradientFrom(object? value)
        {
            if (!(value is string s) || !s.StartsWith("gradient|", StringComparison.Ordinal)) return null;
            var gradient = new IrColor { IsGradient = true };
            foreach (var stop in s.Split('|').Skip(1))
            {
                int split = stop.LastIndexOf('@');
                if (!(ColorFrom(stop.Substring(0, split)) is IrColor color)) return null;
                double.TryParse(stop.Substring(split + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out double percent);
                gradient.Stops.Add(new IrGradientStop { Hex = WheelColor(color), Position = Math.Max(0, Math.Min(1, percent / 100)) });
            }
            gradient.Hex = gradient.Stops[0].Hex;
            return gradient;
        }

        /// <summary>
        /// SimHub <c>Mode: 4</c> — the formula yields a number that is mapped across a
        /// 2- or 3-stop colour ramp. Emitted as real linear interpolation in wheel JS
        /// rather than discrete bands, so the result matches SimHub rather than
        /// approximating it.
        /// </summary>
        private static string BuildGradient(JObject spec, string valueJs)
        {
            string start = HexRgb(DjsonReader.Str(spec, "StartColor", "#FFFFFFFF"));
            string end = HexRgb(DjsonReader.Str(spec, "EndColor", "#FFFFFFFF"));
            double sv = DjsonReader.Num(spec, "StartColorValue", 0);
            double ev = DjsonReader.Num(spec, "EndColorValue", 1);

            var stops = new List<(double at, string hex)> { (sv, start) };
            if (DjsonReader.Bool(spec, "EnableMiddleColor"))
            {
                stops.Add((DjsonReader.Num(spec, "MiddleColorValue", (sv + ev) / 2),
                           HexRgb(DjsonReader.Str(spec, "MiddleColor", "#FF000000"))));
            }
            stops.Add((ev, end));

            var inv = CultureInfo.InvariantCulture;
            var js = new System.Text.StringBuilder();
            js.Append("((function(v){v=Number(v);var s=[");
            for (int i = 0; i < stops.Count; i++)
            {
                if (i > 0) js.Append(',');
                js.Append('[').Append(stops[i].at.ToString("0.####", inv))
                  .Append(",'").Append(stops[i].hex).Append("']");
            }
            js.Append("];");
            js.Append("if(isNaN(v))return s[0][1];");
            js.Append("if(v<=s[0][0])return s[0][1];");
            js.Append("if(v>=s[s.length-1][0])return s[s.length-1][1];");
            js.Append("var h=function(c){return [parseInt(c.substr(1,2),16),")
              .Append("parseInt(c.substr(3,2),16),parseInt(c.substr(5,2),16)];};");
            js.Append("for(var i=1;i<s.length;i++){if(v<=s[i][0]){");
            js.Append("var span=s[i][0]-s[i-1][0];var f=span===0?0:(v-s[i-1][0])/span;");
            js.Append("var a=h(s[i-1][1]),b=h(s[i][1]);var o='#';");
            js.Append("for(var k=0;k<3;k++){o+=Math.round(a[k]+(b[k]-a[k])*f)")
              .Append(".toString(16).padStart(2,'0');}");
            js.Append("return o;}}return s[s.length-1][1];})(").Append(valueJs).Append("))");
            return js.ToString();
        }

        /// <summary>Reduce a SimHub <c>#AARRGGBB</c> to <c>#RRGGBB</c>.
        /// Bound colours in factory dashboards are always 6-digit; the 8-digit form is
        /// only ever used for the static colour fields, so a runtime value stays inside
        /// proven territory by dropping alpha.</summary>
        internal static string HexRgb(string argb)
        {
            string s = (argb ?? "").Trim();
            if (s.StartsWith("#", StringComparison.Ordinal)) s = s.Substring(1);
            if (s.Length == 8) s = s.Substring(2);       // AARRGGBB -> RRGGBB
            if (s.Length == 4) s = s.Substring(1);       // ARGB -> RGB
            if (s.Length == 3) s = $"{s[0]}{s[0]}{s[1]}{s[1]}{s[2]}{s[2]}";
            if (s.Length != 6) return "#FFFFFF";
            return "#" + s;
        }

        /// <summary>SimHub binding target → the dotted path into an mzdash node's own
        /// property blocks. Null when the wheel has no equivalent.</summary>
        private static string? MapTarget(string simhubTarget, IrKind kind)
        {
            bool linear = kind == IrKind.LinearGauge;
            bool circular = kind == IrKind.CircularGauge;
            string gauge = linear ? "linearGauge" : "circularGauge";

            // Layer.qml carries only general.{locked,visible} and effect.{blink*,opacity}.
            // A geometry or colour binding on a flattened container has nowhere to land;
            // its children already hold absolute coordinates and their own colours.
            if (kind == IrKind.Layer && simhubTarget != "Visible" && simhubTarget != "Opacity")
                return null;

            switch (simhubTarget)
            {
                case "Image": return kind == IrKind.Image ? "image.src" : null;
                case "Text": return "text.text";
                case "TextColor": return "text.fontColor";
                case "FontSize": return "text.fontSize";

                case "BackgroundColor":
                    return (linear || circular) ? $"{gauge}.backgroundColor" : "general.backgroundColor";

                case "Visible": return "general.visible";
                case "BlinkEnabled": return "effect.blinkEnabled";
                case "FillColor": return kind == IrKind.Ellipse ? "ellipse.backgroundColor" : null;
                case "EllipseColor": return kind == IrKind.Ellipse ? "ellipse.borderColor" : null;
                // A gradient's
                case "Color": return kind == IrKind.Rectangle ? "general.backgroundColor" : null;
                case "Left": return "general.x";
                case "Top": return "general.y";
                case "Width": return "general.width";
                case "Height": return "general.height";
                case "Opacity": return "effect.opacity";
                case "Angle":
                case "Rotation": return "effect.rotation";

                case "BorderColor": return "borderStyle.borderColor";

                case "Value":
                case "GaugeValue":
                    return (linear || circular) ? $"{gauge}.value" : null;
                case "Minimum": return (linear || circular) ? $"{gauge}.minimum" : null;
                case "Maximum": return (linear || circular) ? $"{gauge}.maximum" : null;
                case "GaugeColor":
                case "ForegroundColor":
                    return (linear || circular) ? $"{gauge}.gaugeColor" : null;

                default: return null;
            }
        }
    }
}
