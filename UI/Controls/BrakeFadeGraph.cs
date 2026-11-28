using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using MozaPlugin.Devices.MBooster;

namespace MozaControls
{
    /// <summary>Which Brake Fade setting a <see cref="BrakeFadeGraph"/> drag changed.</summary>
    public enum BrakeFadeGraphHandle { None, Onset, Full, AddedTravel, AddedThreshold }

    public sealed class BrakeFadeGraphDragEventArgs : EventArgs
    {
        public BrakeFadeGraphDragEventArgs(BrakeFadeGraphHandle handle, double value)
        {
            Handle = handle;
            Value = value;
        }

        public BrakeFadeGraphHandle Handle { get; }
        /// <summary>Temperatures in °C, Added Travel in arc mm, Added Max Threshold in %.</summary>
        public double Value { get; }
    }

    /// <summary>Everything a <see cref="BrakeFadeGraph"/> draws.</summary>
    public struct BrakeFadeGraphState : IEquatable<BrakeFadeGraphState>
    {
        /// <summary>SimHub's TemperatureUnit name (see <see cref="MBoosterBrakeFade.ToCelsius"/>).</summary>
        public string? Unit;
        public double OnsetC, FullC;
        /// <summary>Configured End of Travel, screw mm; &lt; 0 = not set, nothing to fade.</summary>
        public float BaseTravelEndMm;
        /// <summary>Arc mm added at full fade.</summary>
        public float AddedTravelMm;
        /// <summary>Configured Max Threshold, kg; &lt; 0 = not set.</summary>
        public float BaseThresholdKg;
        public int AddedThresholdPct;
        /// <summary>Brake temperature, °C; NaN = no game.</summary>
        public double LiveC;
        /// <summary>The fade now; NaN = not running.</summary>
        public double Fade01;
        /// <summary>Test: the point sits on the full-fade knee, whatever the temperature.</summary>
        public bool AtFull;
        /// <summary>What the pedal holds now (screw mm / kg).</summary>
        public float HeldTravelEndMm, HeldThresholdKg;

        public bool Equals(BrakeFadeGraphState o) =>
            Unit == o.Unit && OnsetC.Equals(o.OnsetC) && FullC.Equals(o.FullC)
            && BaseTravelEndMm.Equals(o.BaseTravelEndMm) && AddedTravelMm.Equals(o.AddedTravelMm)
            && BaseThresholdKg.Equals(o.BaseThresholdKg) && AddedThresholdPct == o.AddedThresholdPct
            && LiveC.Equals(o.LiveC) && Fade01.Equals(o.Fade01) && AtFull == o.AtFull
            && HeldTravelEndMm.Equals(o.HeldTravelEndMm) && HeldThresholdKg.Equals(o.HeldThresholdKg);

        public override bool Equals(object? obj) => obj is BrakeFadeGraphState o && Equals(o);
        public override int GetHashCode() => OnsetC.GetHashCode() ^ FullC.GetHashCode() ^ AddedThresholdPct;
    }

    /// <summary>
    /// Brake Fade's settings and state: what it adds to End of Travel (cyan,
    /// arc mm over the Added Travel range) and Max Threshold (amber, % of it,
    /// up to what reaches 200 kg) against brake temperature, flat to Onset, rising to
    /// Maximum Fade, flat after; a line flattens early where its cap cuts in
    /// (the asked-for ramp stays dashed). Each full-fade knee carries its Added
    /// amount; the gutters show the values at no fade (left) and full fade
    /// (right); the live brake temperature is a line, and while the fade runs
    /// its points carry what the pedal holds. Temperatures in SimHub's unit.
    /// The knees are the editor: Onset drags sideways; each full-fade knee
    /// sideways (Maximum Fade) and up/down (its Added amount), raising
    /// <see cref="Dragged"/>.
    /// </summary>
    public sealed class BrakeFadeGraph : FrameworkElement
    {
        // Fixed axis, so a setting moves its knee rather than the scale.
        private const double AxisMinC = MBoosterUiConstants.BrakeFadeTempMinC - 100;
        private const double AxisMaxC = MBoosterUiConstants.BrakeFadeTempMaxC;
        private const double PadT = 18, PadB = 20, GutterGap = 8, FontPt = 10.5;
        private const double HandleR = 5, HandleHoverR = 7, HandleHit = 10;
        // A drag moves a value only once it has gone this far on that axis.
        private const double DragSlop = 3;
        private const int RampSamples = 48;
        private static readonly double[] TickSteps = { 50, 100, 200, 250, 500, 1000 };

        public event EventHandler<BrakeFadeGraphDragEventArgs>? Dragged;

        private BrakeFadeGraphState _s = new BrakeFadeGraphState
        {
            OnsetC = 550, FullC = 750,
            BaseTravelEndMm = -1, AddedTravelMm = MBoosterUiConstants.BrakeFadeAddedTravelDefaultMm,
            BaseThresholdKg = -1, AddedThresholdPct = MBoosterUiConstants.BrakeFadeAddedThresholdDefaultPct,
            LiveC = double.NaN, Fade01 = double.NaN, HeldTravelEndMm = -1, HeldThresholdKg = -1,
        };

        // Plot area of the last render, for hit-testing and drags.
        private double _x0, _x1, _y0, _y1;
        private BrakeFadeGraphHandle _hover, _drag;
        private Point _dragFrom;
        private double _fromOnset, _fromFull, _fromTravel, _fromPct;
        private double _sentOnset, _sentFull, _sentTravel, _sentPct;

        public void Show(in BrakeFadeGraphState s)
        {
            if (s.Equals(_s)) return;
            _s = s;
            InvalidateVisual();
        }

        protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
        {
            base.OnDpiChanged(oldDpi, newDpi);
            InvalidateVisual();
        }

        // ---------------------------------------------------------------- math

        private static double TravelMax => MBoosterUiConstants.BrakeFadeAddedTravelMaxMm;

        private double Shown(double c) => MBoosterBrakeFade.FromCelsius(c, _s.Unit);

        private double X(double c) => _x0 + Clamp01((c - AxisMinC) / (AxisMaxC - AxisMinC)) * (_x1 - _x0);
        private double YTravel(double addedMm) => _y1 - Clamp01(addedMm / TravelMax) * (_y1 - _y0);
        private double YThreshold(double pct) => _y1 - Clamp01(pct / ThresholdTop) * (_y1 - _y0);

        /// <summary>Added Max Threshold's range: what reaches 200 kg from the base.</summary>
        private int ThresholdMaxPct => MBoosterBrakeFade.AddedThresholdMaxPct(_s.BaseThresholdKg);
        // The amber scale's top (a base already at the cap leaves no range to draw).
        private double ThresholdTop => Math.Max(1, ThresholdMaxPct);

        /// <summary>Arc mm the fade adds to End of Travel at <paramref name="f"/>, after the cap.</summary>
        private double TravelAdded(double f)
        {
            float b = _s.BaseTravelEndMm;
            double asked = f * _s.AddedTravelMm;
            if (b < 0) return asked;
            double arc = MBoosterTravelArc.ArcMm(MBoosterBrakeFade.TravelEndMm(b, f, _s.AddedTravelMm)) - MBoosterTravelArc.ArcMm(b);
            return double.IsNaN(arc) ? asked : arc;
        }

        /// <summary>% of Max Threshold the fade adds at <paramref name="f"/>, after the cap.</summary>
        private double ThresholdAdded(double f)
        {
            float b = _s.BaseThresholdKg;
            if (!(b > 0)) return f * _s.AddedThresholdPct;
            return (MBoosterBrakeFade.ThresholdKg(b, f, _s.AddedThresholdPct) / b - 1) * 100;
        }

        private Point Handle(BrakeFadeGraphHandle h) => h switch
        {
            BrakeFadeGraphHandle.Onset => new Point(X(_s.OnsetC), _y1),
            BrakeFadeGraphHandle.AddedTravel => new Point(X(_s.FullC), YTravel(_s.AddedTravelMm)),
            BrakeFadeGraphHandle.AddedThreshold => new Point(X(_s.FullC), YThreshold(_s.AddedThresholdPct)),
            _ => default,
        };

        private BrakeFadeGraphHandle HitHandle(Point p)
        {
            if (_x1 <= _x0) return BrakeFadeGraphHandle.None;
            var best = BrakeFadeGraphHandle.None;
            double bestD = HandleHit;
            // Drawn last, so on top: wins a tie.
            foreach (var h in new[] { BrakeFadeGraphHandle.AddedThreshold, BrakeFadeGraphHandle.AddedTravel, BrakeFadeGraphHandle.Onset })
            {
                double d = (Handle(h) - p).Length;
                if (d < bestD) { bestD = d; best = h; }
            }
            return best;
        }

        // ---------------------------------------------------------------- drag

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            var p = e.GetPosition(this);
            if (_drag != BrakeFadeGraphHandle.None)
            {
                DragTo(p);
                return;
            }
            SetHover(HitHandle(p));
        }

        protected override void OnMouseLeave(MouseEventArgs e)
        {
            base.OnMouseLeave(e);
            if (_drag == BrakeFadeGraphHandle.None) SetHover(BrakeFadeGraphHandle.None);
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonDown(e);
            var p = e.GetPosition(this);
            var h = HitHandle(p);
            if (h == BrakeFadeGraphHandle.None) return;
            _drag = h;
            _dragFrom = p;
            _sentOnset = _fromOnset = Shown(_s.OnsetC);
            _sentFull = _fromFull = Shown(_s.FullC);
            _sentTravel = _fromTravel = _s.AddedTravelMm;
            // From where its knee shows: a stored % past the range draws at the top.
            _sentPct = _fromPct = Math.Min(_s.AddedThresholdPct, ThresholdMaxPct);
            CaptureMouse();
            e.Handled = true;
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonUp(e);
            if (_drag == BrakeFadeGraphHandle.None) return;
            ReleaseMouseCapture();
            e.Handled = true;
        }

        protected override void OnLostMouseCapture(MouseEventArgs e)
        {
            base.OnLostMouseCapture(e);
            _drag = BrakeFadeGraphHandle.None;
            SetHover(HitHandle(Mouse.GetPosition(this)));
            InvalidateVisual();
        }

        private void SetHover(BrakeFadeGraphHandle h)
        {
            if (h == _hover) return;
            _hover = h;
            Cursor = h == BrakeFadeGraphHandle.None ? null
                : h == BrakeFadeGraphHandle.Onset ? Cursors.SizeWE : Cursors.SizeAll;
            InvalidateVisual();
        }

        /// <summary>Temperatures snap to tens of the shown unit, Added Travel to
        /// 0.1 mm, Added Max Threshold to 1 %.</summary>
        private void DragTo(Point p)
        {
            double plotW = _x1 - _x0, plotH = _y1 - _y0;
            if (plotW <= 0 || plotH <= 0) return;
            double dx = p.X - _dragFrom.X, dy = p.Y - _dragFrom.Y;
            double unitsPerPx = (Shown(AxisMaxC) - Shown(AxisMinC)) / plotW;
            if (_drag == BrakeFadeGraphHandle.Onset)
            {
                if (Math.Abs(dx) >= DragSlop)
                    SendTemp(BrakeFadeGraphHandle.Onset, Math.Round((_fromOnset + dx * unitsPerPx) / 10) * 10, ref _sentOnset);
                return;
            }
            if (Math.Abs(dx) >= DragSlop)
                SendTemp(BrakeFadeGraphHandle.Full, Math.Round((_fromFull + dx * unitsPerPx) / 10) * 10, ref _sentFull);
            if (Math.Abs(dy) < DragSlop) return;
            if (_drag == BrakeFadeGraphHandle.AddedTravel)
                Send(BrakeFadeGraphHandle.AddedTravel,
                    Math.Max(0, Math.Min(TravelMax, Math.Round(_fromTravel - dy / plotH * TravelMax, 1))), ref _sentTravel);
            else
                Send(BrakeFadeGraphHandle.AddedThreshold,
                    Math.Max(0, Math.Min(ThresholdMaxPct, Math.Round(_fromPct - dy / plotH * ThresholdTop))), ref _sentPct);
        }

        /// <summary><paramref name="shown"/> is in the shown unit; the event carries °C.</summary>
        private void SendTemp(BrakeFadeGraphHandle h, double shown, ref double sent)
        {
            if (shown == sent) return;
            sent = shown;
            Dragged?.Invoke(this, new BrakeFadeGraphDragEventArgs(h, MBoosterBrakeFade.ToCelsius(shown, _s.Unit)));
        }

        private void Send(BrakeFadeGraphHandle h, double value, ref double sent)
        {
            if (value == sent) return;
            sent = value;
            Dragged?.Invoke(this, new BrakeFadeGraphDragEventArgs(h, value));
        }

        // -------------------------------------------------------------- render

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight;
            if (w <= 0 || h <= 0) return;

            double dip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            var face = new Typeface(TryFindResource("FontMono") as FontFamily ?? new FontFamily("Consolas"),
                FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
            Brush border = Theme("BorderBrush", 0xFF, 0x20, 0x26, 0x2B);
            Brush muted = Theme("TextMutedBrush", 0xFF, 0x6A, 0x73, 0x7C);
            Brush dim = Theme("TextDimBrush", 0xFF, 0xBB, 0xC4, 0xCC);
            Brush text = Theme("TextBrush", 0xFF, 0xE8, 0xED, 0xF0);
            Brush cyan = Theme("CyanBrush", 0xFF, 0x00, 0xE5, 0xFF);
            Brush amber = Theme("AmberBrush", 0xFF, 0xFF, 0xB8, 0x4D);
            Brush surface = Theme("SurfaceOpaqueBrush", 0xFF, 0x12, 0x16, 0x1A);
            var inv = CultureInfo.InvariantCulture;

            FormattedText Txt(string s, Brush b) =>
                new FormattedText(s, inv, FlowDirection.LeftToRight, face, FontPt, b, dip);
            string Deg(double c) => Shown(c).ToString("F0", inv) + " " + MBoosterBrakeFade.UnitSymbol(_s.Unit);
            string Mm(double screwMm) => screwMm < 0 ? "— mm" : MBoosterTravelArc.ShownArcMm(screwMm).ToString("F1", inv) + " mm";
            string Kg(double kg) => kg < 0 ? "— kg" : Math.Round(kg).ToString("F0", inv) + " kg";

            dc.DrawRoundedRectangle(Theme("BgDeepBrush", 0x20, 0, 0, 0), new Pen(border, 1),
                new Rect(0.5, 0.5, w - 1, h - 1), 6, 6);

            // ---- Gutter texts first: their widths set the plot's ----
            bool travelSet = _s.BaseTravelEndMm >= 0, thresholdSet = _s.BaseThresholdKg >= 0;
            var noFadeMm = Txt(Mm(_s.BaseTravelEndMm), cyan);
            var noFadeKg = Txt(Kg(_s.BaseThresholdKg), amber);
            var fullMm = Txt(Mm(travelSet ? MBoosterBrakeFade.TravelEndMm(_s.BaseTravelEndMm, 1, _s.AddedTravelMm) : -1), cyan);
            var fullKg = Txt(Kg(thresholdSet ? MBoosterBrakeFade.ThresholdKg(_s.BaseThresholdKg, 1, _s.AddedThresholdPct) : -1), amber);
            _x0 = Math.Max(noFadeMm.Width, noFadeKg.Width) + GutterGap * 2;
            _x1 = w - Math.Max(fullMm.Width, fullKg.Width) - GutterGap * 2;
            _y0 = PadT;
            _y1 = h - PadB;
            double x0 = _x0, x1 = _x1, y0 = _y0, y1 = _y1;
            if (x1 - x0 < 60 || y1 - y0 < 30) { _x1 = _x0; return; }

            // ---- Grid ----
            var grid = new Pen(border, 1) { DashStyle = new DashStyle(new double[] { 2, 3 }, 0) };
            grid.Freeze();
            foreach (double f in new[] { 0.0, 0.5, 1.0 })
            {
                double y = y1 - f * (y1 - y0);
                dc.DrawLine(grid, new Point(x0, y), new Point(x1, y));
            }

            // ---- Live brake temperature label first: ticks it covers are skipped ----
            Rect liveRect = Rect.Empty;
            FormattedText? liveLabel = null;
            if (!double.IsNaN(_s.LiveC))
            {
                liveLabel = Txt(Deg(_s.LiveC), text);
                double lx = Math.Max(x0, Math.Min(x1 - liveLabel.Width, X(_s.LiveC) - liveLabel.Width / 2));
                liveRect = new Rect(lx, y1 + 3, liveLabel.Width, liveLabel.Height);
            }

            // ---- Temperature axis: round values of the shown unit ----
            double dMin = Shown(AxisMinC), dMax = Shown(AxisMaxC);
            double step = TickSteps[TickSteps.Length - 1];
            foreach (double s in TickSteps)
            {
                double first = Math.Ceiling(dMin / s) * s;
                int n = (int)Math.Floor((dMax - first) / s) + 1;
                if (n <= 6 && s / (dMax - dMin) * (x1 - x0) >= 44) { step = s; break; }
            }
            for (double d = Math.Ceiling(dMin / step) * step; d <= dMax + 1e-6; d += step)
            {
                double x = X(MBoosterBrakeFade.ToCelsius(d, _s.Unit));
                dc.DrawLine(grid, new Point(x, y0), new Point(x, y1));
                var tick = Txt(d.ToString("F0", inv), muted);
                var r = new Rect(Math.Max(x0, Math.Min(x1 - tick.Width, x - tick.Width / 2)), y1 + 3, tick.Width, tick.Height);
                if (!liveRect.IsEmpty && r.IntersectsWith(Widen(liveRect, 4))) continue;
                dc.DrawText(tick, r.TopLeft);
            }

            // ---- Ramp zone and its temperatures (top band) ----
            double xOn = X(_s.OnsetC), xFull = X(_s.FullC);
            var zone = new SolidColorBrush(Color.FromArgb(0x0C, 0xFF, 0xFF, 0xFF));
            zone.Freeze();
            dc.DrawRectangle(zone, null, new Rect(xOn, y0, Math.Max(0, xFull - xOn), y1 - y0));
            var onTxt = Txt(Deg(_s.OnsetC), dim);
            var fullTxt = Txt(Deg(_s.FullC), dim);
            double onL = xOn - onTxt.Width / 2, fullL = xFull - fullTxt.Width / 2;
            if (onL + onTxt.Width + 6 > fullL)
            {
                double mid = (xOn + xFull) / 2;
                onL = mid - 3 - onTxt.Width;
                fullL = mid + 3;
            }
            onL = Math.Max(x0, Math.Min(x1 - onTxt.Width - fullTxt.Width - 6, onL));
            fullL = Math.Max(onL + onTxt.Width + 6, Math.Min(x1 - fullTxt.Width, fullL));
            double bandY = (y0 - onTxt.Height) / 2;
            dc.DrawText(onTxt, new Point(onL, bandY));
            dc.DrawText(fullTxt, new Point(fullL, bandY));

            // ---- The two responses ----
            DrawResponse(dc, amber, thresholdSet, ThresholdAdded, YThreshold, _s.AddedThresholdPct, xOn, xFull);
            DrawResponse(dc, cyan, travelSet, TravelAdded, YTravel, _s.AddedTravelMm, xOn, xFull);

            // ---- Live brake temperature ----
            if (liveLabel != null)
            {
                var livePen = new Pen(dim, 1) { DashStyle = new DashStyle(new double[] { 3, 2 }, 0) };
                livePen.Freeze();
                double lx = X(_s.LiveC);
                dc.DrawLine(livePen, new Point(lx, y0), new Point(lx, y1));
                dc.DrawText(liveLabel, liveRect.TopLeft);
            }

            // ---- Added amounts beside the full-fade knees: above, right of them
            // (left when the knee is at the right edge, below when at the top) ----
            var addMm = Txt("+" + _s.AddedTravelMm.ToString("F1", inv) + " mm", cyan);
            var addPct = Txt("+" + _s.AddedThresholdPct.ToString(inv) + "%", amber);
            var knee = Handle(BrakeFadeGraphHandle.AddedTravel);
            bool addLeft = knee.X + HandleHit + Math.Max(addMm.Width, addPct.Width) > x1 - 2;
            double AddX(FormattedText t) => addLeft ? knee.X - HandleHit - t.Width : knee.X + HandleHit;
            double AddY(Point p, FormattedText t) => p.Y - t.Height - 2 >= y0 ? p.Y - t.Height - 2 : p.Y + HandleHit;
            double mmTop = AddY(knee, addMm);
            double pctTop = AddY(Handle(BrakeFadeGraphHandle.AddedThreshold), addPct);
            Separate(ref mmTop, ref pctTop, addMm.Height, y0, y1 - addMm.Height);
            var addMmRect = new Rect(AddX(addMm), mmTop, addMm.Width, addMm.Height);
            var addPctRect = new Rect(AddX(addPct), pctTop, addPct.Width, addPct.Height);

            // ---- The fade now, with what the pedal holds ----
            if (!double.IsNaN(_s.Fade01))
            {
                double f = Clamp01(_s.Fade01);
                double dotX = _s.AtFull || double.IsNaN(_s.LiveC) ? xOn + f * (xFull - xOn) : X(_s.LiveC);
                var parts = new List<(string Text, Brush Brush)>(2);
                double topY = y1, bottomY = y0;
                if (thresholdSet)
                {
                    double y = YThreshold(ThresholdAdded(f));
                    Dot(dc, new Point(dotX, y), amber);
                    parts.Add((Kg(_s.HeldThresholdKg), amber));
                    topY = Math.Min(topY, y);
                    bottomY = Math.Max(bottomY, y);
                }
                if (travelSet)
                {
                    double y = YTravel(TravelAdded(f));
                    Dot(dc, new Point(dotX, y), cyan);
                    parts.Insert(0, (Mm(_s.HeldTravelEndMm), cyan));
                    topY = Math.Min(topY, y);
                    bottomY = Math.Max(bottomY, y);
                }
                if (parts.Count > 0)
                {
                    string s = parts.Count == 2 ? parts[0].Text + " · " + parts[1].Text : parts[0].Text;
                    var label = Txt(s, text);
                    label.SetForegroundBrush(parts[0].Brush, 0, parts[0].Text.Length);
                    if (parts.Count == 2)
                        label.SetForegroundBrush(parts[1].Brush, s.Length - parts[1].Text.Length, parts[1].Text.Length);
                    var back = PlaceLabel(label.Width + 8, label.Height + 2, dotX, topY, bottomY, addMmRect, addPctRect);
                    dc.DrawRoundedRectangle(surface, null, back, 3, 3);
                    dc.DrawText(label, new Point(back.X + 4, back.Y + 1));
                }
            }

            // ---- Handles and their amounts, on top so they stay visible and grabbable ----
            DrawHandle(dc, BrakeFadeGraphHandle.Onset, dim, surface);
            DrawHandle(dc, BrakeFadeGraphHandle.AddedTravel, cyan, surface);
            DrawHandle(dc, BrakeFadeGraphHandle.AddedThreshold, amber, surface);
            dc.DrawText(addMm, addMmRect.TopLeft);
            dc.DrawText(addPct, addPctRect.TopLeft);

            // ---- Gutters: no fade (left, at the floor), full fade (right, at each plateau) ----
            double noFadeTop = y1 - noFadeMm.Height;
            dc.DrawText(noFadeMm, new Point(x0 - GutterGap - noFadeMm.Width, noFadeTop - noFadeMm.Height / 2));
            dc.DrawText(noFadeKg, new Point(x0 - GutterGap - noFadeKg.Width, noFadeTop + noFadeMm.Height / 2));
            double mmY = YTravel(TravelAdded(1)) - fullMm.Height / 2;
            double kgY = YThreshold(ThresholdAdded(1)) - fullKg.Height / 2;
            Separate(ref mmY, ref kgY, fullMm.Height, 0, h - fullMm.Height);
            dc.DrawText(fullMm, new Point(x1 + GutterGap, mmY));
            dc.DrawText(fullKg, new Point(x1 + GutterGap, kgY));
        }

        /// <summary>One register's added amount against temperature: flat, the ramp
        /// (capped as the pedal will get it), flat; the asked-for ramp dashed where
        /// the cap cuts it. Faint when its base isn't set (it won't fade).</summary>
        private void DrawResponse(DrawingContext dc, Brush brush, bool set, Func<double, double> added,
                                  Func<double, double> y, double asked, double xOn, double xFull)
        {
            var color = (brush as SolidColorBrush)?.Color ?? Colors.White;
            if (!set) dc.PushOpacity(0.35);
            var line = new StreamGeometry();
            var area = new StreamGeometry();
            using (var g = line.Open())
            using (var a = area.Open())
            {
                var start = new Point(_x0, _y1);
                g.BeginFigure(start, false, false);
                a.BeginFigure(start, true, true);
                void To(Point p) { g.LineTo(p, true, true); a.LineTo(p, false, false); }
                To(new Point(xOn, _y1));
                for (int i = 1; i <= RampSamples; i++)
                {
                    double f = (double)i / RampSamples;
                    To(new Point(xOn + f * (xFull - xOn), y(added(f))));
                }
                To(new Point(_x1, y(added(1))));
                a.LineTo(new Point(_x1, _y1), false, false);
            }
            line.Freeze();
            area.Freeze();
            var fill = new LinearGradientBrush(Color.FromArgb(0x30, color.R, color.G, color.B),
                Color.FromArgb(0x00, color.R, color.G, color.B), 90);
            fill.Freeze();
            dc.DrawGeometry(fill, null, area);
            if (y(added(1)) - y(asked) > 1.5)
            {
                var askedPen = new Pen(brush, 1) { DashStyle = new DashStyle(new double[] { 3, 3 }, 0) };
                askedPen.Freeze();
                dc.PushOpacity(0.6);
                dc.DrawLine(askedPen, new Point(xOn, _y1), new Point(xFull, y(asked)));
                dc.Pop();
            }
            var pen = new Pen(brush, 2) { LineJoin = PenLineJoin.Round };
            pen.Freeze();
            dc.DrawGeometry(null, pen, line);
            if (!set) dc.Pop();
        }

        /// <summary>A <paramref name="w"/>×<paramref name="h"/> box beside the fade
        /// points at <paramref name="x"/> (spanning <paramref name="top"/>–<paramref name="bottom"/>):
        /// above-right, above-left, below-right or below-left, the first inside
        /// the plot and clear of the handles and <paramref name="avoid"/>.</summary>
        private Rect PlaceLabel(double w, double h, double x, double top, double bottom, params Rect[] avoid)
        {
            var spots = new[]
            {
                new Rect(x + 8, top - h - 6, w, h),
                new Rect(x - 8 - w, top - h - 6, w, h),
                new Rect(x + 8, bottom + 6, w, h),
                new Rect(x - 8 - w, bottom + 6, w, h),
            };
            var plot = new Rect(_x0, _y0, _x1 - _x0, _y1 - _y0);
            foreach (var r in spots)
            {
                if (!plot.Contains(r)) continue;
                bool clear = true;
                foreach (var hd in new[] { BrakeFadeGraphHandle.Onset, BrakeFadeGraphHandle.AddedTravel, BrakeFadeGraphHandle.AddedThreshold })
                {
                    var p = Handle(hd);
                    if (r.IntersectsWith(new Rect(p.X - HandleHit, p.Y - HandleHit, HandleHit * 2, HandleHit * 2))) { clear = false; break; }
                }
                foreach (var a in avoid) clear &= !r.IntersectsWith(a);
                if (clear) return r;
            }
            // Nowhere clear: the first spot that fits, else the first, pulled inside.
            foreach (var r in spots) if (plot.Contains(r)) return r;
            var f = spots[0];
            f.X = Math.Max(_x0, Math.Min(_x1 - w, f.X));
            f.Y = Math.Max(_y0, Math.Min(_y1 - h, f.Y));
            return f;
        }

        private void DrawHandle(DrawingContext dc, BrakeFadeGraphHandle h, Brush stroke, Brush fill)
        {
            bool hot = _hover == h || _drag == h;
            dc.DrawEllipse(fill, new Pen(stroke, 2), Handle(h), hot ? HandleHoverR : HandleR, hot ? HandleHoverR : HandleR);
        }

        private static void Dot(DrawingContext dc, Point p, Brush brush)
        {
            var c = (brush as SolidColorBrush)?.Color ?? Colors.White;
            var glow = new SolidColorBrush(Color.FromArgb(0x44, c.R, c.G, c.B));
            glow.Freeze();
            dc.DrawEllipse(glow, null, p, 8, 8);
            dc.DrawEllipse(brush, null, p, 4, 4);
        }

        /// <summary>Push two labels at least <paramref name="gap"/> apart, inside [lo, hi].</summary>
        private static void Separate(ref double a, ref double b, double gap, double lo, double hi)
        {
            if (Math.Abs(a - b) < gap)
            {
                double mid = (a + b) / 2;
                bool aAbove = a <= b;
                a = aAbove ? mid - gap / 2 : mid + gap / 2;
                b = aAbove ? mid + gap / 2 : mid - gap / 2;
            }
            double shift = Math.Max(0, lo - Math.Min(a, b)) - Math.Max(0, Math.Max(a, b) - hi);
            a += shift;
            b += shift;
        }

        private Brush Theme(string key, byte a, byte r, byte g, byte b)
        {
            if (TryFindResource(key) is Brush brush) return brush;
            var fallback = new SolidColorBrush(Color.FromArgb(a, r, g, b));
            fallback.Freeze();
            return fallback;
        }

        private static Rect Widen(Rect r, double by)
        {
            r.Inflate(by, 0);
            return r;
        }

        private static double Clamp01(double v) => v < 0 ? 0 : v > 1 ? 1 : v;
    }
}
