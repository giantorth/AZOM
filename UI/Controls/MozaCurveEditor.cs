using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace MozaControls
{
    /// <summary>
    /// Takes over a <see cref="MozaCurveEditor"/>'s points while something else
    /// draws the curve (see <see cref="MozaCurveEditor.DragOwner"/>).
    /// </summary>
    public interface ICurveDragOwner
    {
        /// <param name="point">Node index, or <see cref="MozaCurveEditor.EndPoint"/>.</param>
        bool CanDrag(int point);

        /// <summary>A drag of <paramref name="point"/> starts; the ones after
        /// belong to it even if the nodes are renumbered meanwhile.</summary>
        void BeginDrag(int point);

        /// <param name="dataX">Pointer X, 0..100 across the plot, unclamped; Shift snaps it.</param>
        /// <param name="storedY">Pointer Y as a node value (a span percentage in
        /// span mode), clamped; Shift snaps it. NaN on a collapsed span.</param>
        void Drag(double dataX, double storedY);

        void EndDrag();
    }

    /// <summary>How <see cref="MozaCurveEditor.ShowLines"/> draws a line as a wave.</summary>
    public sealed class CurveLineWave
    {
        /// <summary>0..1, 0 = plain.</summary>
        public double Height01 { get; set; }

        /// <summary>0..1, 1 = tightest.</summary>
        public double Pitch01 { get; set; }

        /// <summary>Share of the height (0..1) by position across the line's X range (0..1); null = even.</summary>
        public Func<double, double>? Gain { get; set; }

        /// <summary>An arrow at the line's left end, pointing out of it.</summary>
        public bool ArrowAtStart { get; set; }

        /// <summary>An arrow at the line's right end, pointing out of it.</summary>
        public bool ArrowAtEnd { get; set; }
    }

    /// <summary>
    /// Draggable-node line graph. Used for the 5-point output curves on the
    /// Base / Handbrake / Pedals tabs, and (with the MozaEqualizerLineStyle
    /// variants in Themes/MozaTheme.xaml) for the 6/10-band FFB equalizer.
    ///
    /// Renders a cubic Catmull-Rom spline through fixed X positions. The
    /// Y1..Y10 DPs are intended to bind two-way to the underlying
    /// FfbCurveYNSlider.Value / EqNSlider.Value etc., so existing slider
    /// ValueChanged handlers continue to fire and MozaProfile persistence is
    /// unchanged.
    ///
    /// Configurations in use:
    ///   * 5-node curve (default): NodeCount=5, YMin=0, YMax=100, no reference
    ///     line, nodes at X=20/40/60/80/100% of plot width.
    ///   * 6-node EQ: NodeCount=6, YMin=0, YMax=400, ReferenceLineY=100, nodes
    ///     evenly spaced at column centres (1/12..11/12 of plot width).
    ///   * 10-node EQ: NodeCount=10, YMax=500, LastNodeYMax=100 (the 100 Hz
    ///     band keeps its 0-100% cap).
    /// </summary>
    public class MozaCurveEditor : Control
    {
        static MozaCurveEditor()
        {
            DefaultStyleKeyProperty.OverrideMetadata(
                typeof(MozaCurveEditor),
                new FrameworkPropertyMetadata(typeof(MozaCurveEditor)));
        }

        // -------- Y values (one per node, up to 10) --------
        public static readonly DependencyProperty Y1Property = RegisterY(nameof(Y1), 20);
        public static readonly DependencyProperty Y2Property = RegisterY(nameof(Y2), 40);
        public static readonly DependencyProperty Y3Property = RegisterY(nameof(Y3), 60);
        public static readonly DependencyProperty Y4Property = RegisterY(nameof(Y4), 80);
        public static readonly DependencyProperty Y5Property = RegisterY(nameof(Y5), 100);
        public static readonly DependencyProperty Y6Property = RegisterY(nameof(Y6), 100);
        public static readonly DependencyProperty Y7Property = RegisterY(nameof(Y7), 100);
        public static readonly DependencyProperty Y8Property = RegisterY(nameof(Y8), 100);
        public static readonly DependencyProperty Y9Property = RegisterY(nameof(Y9), 100);
        public static readonly DependencyProperty Y10Property = RegisterY(nameof(Y10), 100);

        private static DependencyProperty RegisterY(string name, double dflt)
            => DependencyProperty.Register(name, typeof(double), typeof(MozaCurveEditor),
                new FrameworkPropertyMetadata(dflt,
                    FrameworkPropertyMetadataOptions.BindsTwoWayByDefault | FrameworkPropertyMetadataOptions.AffectsRender,
                    (d, e) => ((MozaCurveEditor)d).Recompute()));

        public double Y1 { get => (double)GetValue(Y1Property); set => SetValue(Y1Property, value); }
        public double Y2 { get => (double)GetValue(Y2Property); set => SetValue(Y2Property, value); }
        public double Y3 { get => (double)GetValue(Y3Property); set => SetValue(Y3Property, value); }
        public double Y4 { get => (double)GetValue(Y4Property); set => SetValue(Y4Property, value); }
        public double Y5 { get => (double)GetValue(Y5Property); set => SetValue(Y5Property, value); }
        public double Y6 { get => (double)GetValue(Y6Property); set => SetValue(Y6Property, value); }
        public double Y7 { get => (double)GetValue(Y7Property); set => SetValue(Y7Property, value); }
        public double Y8 { get => (double)GetValue(Y8Property); set => SetValue(Y8Property, value); }
        public double Y9 { get => (double)GetValue(Y9Property); set => SetValue(Y9Property, value); }
        public double Y10 { get => (double)GetValue(Y10Property); set => SetValue(Y10Property, value); }

        // -------- X values (data-space 0..100, only meaningful when
        // AllowHorizontalDrag is true — 5-node curves default to the fixed
        // 20/40/60/80/100 breakpoints every other curve in this app uses;
        // the 6-node mBooster output curve overwrites X1/X6 from its own
        // seeding code (range start/end) immediately on load, so X6's
        // own DP default below is cosmetic. A fresh instance renders
        // identically to one driven by NodeXFractions until the user
        // actually drags a node sideways. --------
        public static readonly DependencyProperty X1Property = RegisterX(nameof(X1), 20);
        public static readonly DependencyProperty X2Property = RegisterX(nameof(X2), 40);
        public static readonly DependencyProperty X3Property = RegisterX(nameof(X3), 60);
        public static readonly DependencyProperty X4Property = RegisterX(nameof(X4), 80);
        public static readonly DependencyProperty X5Property = RegisterX(nameof(X5), 100);
        public static readonly DependencyProperty X6Property = RegisterX(nameof(X6), 600.0 / 6.0);

        private static DependencyProperty RegisterX(string name, double dflt)
            => DependencyProperty.Register(name, typeof(double), typeof(MozaCurveEditor),
                new FrameworkPropertyMetadata(dflt,
                    FrameworkPropertyMetadataOptions.BindsTwoWayByDefault | FrameworkPropertyMetadataOptions.AffectsRender,
                    (d, e) => ((MozaCurveEditor)d).Recompute()));

        public double X1 { get => (double)GetValue(X1Property); set => SetValue(X1Property, value); }
        public double X2 { get => (double)GetValue(X2Property); set => SetValue(X2Property, value); }
        public double X3 { get => (double)GetValue(X3Property); set => SetValue(X3Property, value); }
        public double X4 { get => (double)GetValue(X4Property); set => SetValue(X4Property, value); }
        public double X5 { get => (double)GetValue(X5Property); set => SetValue(X5Property, value); }
        public double X6 { get => (double)GetValue(X6Property); set => SetValue(X6Property, value); }

        // When true, nodes can be dragged horizontally (within their
        // neighbours' bounds) as well as vertically — the wheelbase FFB
        // curve, Pedal Feel, and (endpoints only, see EndpointRangeMode) the
        // mBooster output curve. Off by default so every other curve keeps
        // its fixed-X behaviour.
        public static readonly DependencyProperty AllowHorizontalDragProperty =
            DependencyProperty.Register(nameof(AllowHorizontalDrag), typeof(bool), typeof(MozaCurveEditor),
                new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender,
                    (d, e) => ((MozaCurveEditor)d).Recompute()));
        public bool AllowHorizontalDrag { get => (bool)GetValue(AllowHorizontalDragProperty); set => SetValue(AllowHorizontalDragProperty, value); }

        // When true (with AllowHorizontalDrag), the LAST node is pinned in X and
        // can only move vertically — used by the wheelbase FFB output curve,
        // whose final point is fixed at input=100 (the hardware has x1..x4
        // commands but no x5). Off by default.
        public static readonly DependencyProperty LockLastNodeXProperty =
            DependencyProperty.Register(nameof(LockLastNodeX), typeof(bool), typeof(MozaCurveEditor),
                new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender,
                    (d, e) => ((MozaCurveEditor)d).Recompute()));
        public bool LockLastNodeX { get => (bool)GetValue(LockLastNodeXProperty); set => SetValue(LockLastNodeXProperty, value); }

        // The first node's counterpart: pinned in X while something else owns
        // it — the mBooster output curve's range start under Automatic
        // deadzone. In EndpointRangeMode that node has no Y drag either.
        public static readonly DependencyProperty LockFirstNodeXProperty =
            DependencyProperty.Register(nameof(LockFirstNodeX), typeof(bool), typeof(MozaCurveEditor),
                new FrameworkPropertyMetadata(false));
        public bool LockFirstNodeX { get => (bool)GetValue(LockFirstNodeXProperty); set => SetValue(LockFirstNodeXProperty, value); }

        // Pit House's mBooster output curve (with AllowHorizontalDrag): the
        // first node is the range start — X only, Y pinned at YMin — and the
        // last is the range end, X and Y. The nodes between are Y-only and sit
        // evenly spaced between the two, so X2..X(n-1) are derived and never
        // written. Used by MBoosterCurveEditor; X1/X(n) bind to the pedal's
        // Min/Max. The plot outside the two endpoints is shaded and labelled
        // with its width in % rather than drawn as curve.
        public static readonly DependencyProperty EndpointRangeModeProperty =
            DependencyProperty.Register(nameof(EndpointRangeMode), typeof(bool), typeof(MozaCurveEditor),
                new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender,
                    (d, e) => ((MozaCurveEditor)d).Recompute()));
        public bool EndpointRangeMode { get => (bool)GetValue(EndpointRangeModeProperty); set => SetValue(EndpointRangeModeProperty, value); }

        // Least X distance between the two endpoints in EndpointRangeMode.
        public static readonly DependencyProperty MinEndpointGapProperty =
            DependencyProperty.Register(nameof(MinEndpointGap), typeof(double), typeof(MozaCurveEditor),
                new FrameworkPropertyMetadata(10.0));
        public double MinEndpointGap { get => (double)GetValue(MinEndpointGapProperty); set => SetValue(MinEndpointGapProperty, value); }

        // Per-node Y cap for the LAST node only (NaN = disabled) — the 10-band
        // EQ's 100 Hz band stays 0-100% while every other band runs to YMax=500.
        public static readonly DependencyProperty LastNodeYMaxProperty =
            DependencyProperty.Register(nameof(LastNodeYMax), typeof(double), typeof(MozaCurveEditor),
                new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsRender,
                    (d, e) => ((MozaCurveEditor)d).Recompute()));
        public double LastNodeYMax { get => (double)GetValue(LastNodeYMaxProperty); set => SetValue(LastNodeYMaxProperty, value); }

        // -------- Configuration DPs --------

        public static readonly DependencyProperty NodeCountProperty =
            DependencyProperty.Register(nameof(NodeCount), typeof(int), typeof(MozaCurveEditor),
                new FrameworkPropertyMetadata(5, FrameworkPropertyMetadataOptions.AffectsRender,
                    (d, e) => ((MozaCurveEditor)d).Recompute()));
        public int NodeCount { get => (int)GetValue(NodeCountProperty); set => SetValue(NodeCountProperty, value); }

        public static readonly DependencyProperty YMinProperty =
            DependencyProperty.Register(nameof(YMin), typeof(double), typeof(MozaCurveEditor),
                new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender,
                    (d, e) => ((MozaCurveEditor)d).Recompute()));
        public double YMin { get => (double)GetValue(YMinProperty); set => SetValue(YMinProperty, value); }

        public static readonly DependencyProperty YMaxProperty =
            DependencyProperty.Register(nameof(YMax), typeof(double), typeof(MozaCurveEditor),
                new FrameworkPropertyMetadata(100.0, FrameworkPropertyMetadataOptions.AffectsRender,
                    (d, e) => ((MozaCurveEditor)d).Recompute()));
        public double YMax { get => (double)GetValue(YMaxProperty); set => SetValue(YMaxProperty, value); }

        // Use double.NaN as the "unset" sentinel so the dashed reference line
        // is only drawn when explicitly opted in (e.g. the 6-band EQ neutral
        // marker at 100%). WPF DP defaults don't play well with nullables.
        public static readonly DependencyProperty ReferenceLineYProperty =
            DependencyProperty.Register(nameof(ReferenceLineY), typeof(double), typeof(MozaCurveEditor),
                new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsRender,
                    (d, e) => ((MozaCurveEditor)d).Recompute()));
        public double ReferenceLineY { get => (double)GetValue(ReferenceLineYProperty); set => SetValue(ReferenceLineYProperty, value); }

        public static readonly DependencyProperty NodeXFractionsProperty =
            DependencyProperty.Register(nameof(NodeXFractions), typeof(string), typeof(MozaCurveEditor),
                new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender,
                    (d, e) => ((MozaCurveEditor)d).Recompute()));
        public string? NodeXFractions { get => (string?)GetValue(NodeXFractionsProperty); set => SetValue(NodeXFractionsProperty, value); }

        // When true (default — output-curve behaviour), the spline is anchored
        // at the plot's lower-left corner so the visual line implies a
        // (0,0) → first-node segment (not drawn in EndpointRangeMode). When
        // false (EQ behaviour), the spline
        // starts AT the first node and ends AT the last node with both
        // endpoints free-floating.
        public static readonly DependencyProperty AnchorAtOriginProperty =
            DependencyProperty.Register(nameof(AnchorAtOrigin), typeof(bool), typeof(MozaCurveEditor),
                new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender,
                    (d, e) => ((MozaCurveEditor)d).Recompute()));
        public bool AnchorAtOrigin { get => (bool)GetValue(AnchorAtOriginProperty); set => SetValue(AnchorAtOriginProperty, value); }

        // When true, the spline is ALSO anchored at data X=100 as a real
        // drawn point, at EndY (default: the top, data 100,100), symmetric to
        // AnchorAtOrigin's lower-left corner — so the visible line runs to
        // full-scale input even when the last draggable node doesn't sit
        // there. Used by the Pedal Feel curve (MBoosterInputCurveEditor),
        // whose last point is pinned at full-scale input. Off by default —
        // every other curve already ends at its own last node/point with no
        // separate end anchor.
        public static readonly DependencyProperty AnchorAtTopRightProperty =
            DependencyProperty.Register(nameof(AnchorAtTopRight), typeof(bool), typeof(MozaCurveEditor),
                new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender,
                    (d, e) => ((MozaCurveEditor)d).Recompute()));
        public bool AnchorAtTopRight { get => (bool)GetValue(AnchorAtTopRightProperty); set => SetValue(AnchorAtTopRightProperty, value); }

        // When true, whichever corner anchors are enabled above are also
        // DRAWN as node-styled circles — dimmed and hit-test-transparent, so
        // they read as real points that can't be dragged. Used by the Pedal
        // Feel curve, whose graph is 8 points: (0,0) set by the Deadzone
        // slider, 6 draggable nodes, and a last point at X=100 (selectors
        // 0x07 / 0x08-0x0D / 0x0E — see
        // docs/protocol/devices/mbooster.md "Pedal Feel"). Off by default:
        // AnchorAtOrigin is on for every output curve in the app, and none of
        // those show a point at the origin.
        public static readonly DependencyProperty ShowAnchorPointsProperty =
            DependencyProperty.Register(nameof(ShowAnchorPoints), typeof(bool), typeof(MozaCurveEditor),
                new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender,
                    (d, e) => ((MozaCurveEditor)d).Recompute()));
        public bool ShowAnchorPoints { get => (bool)GetValue(ShowAnchorPointsProperty); set => SetValue(ShowAnchorPointsProperty, value); }

        // When true (with ShowAnchorPoints + AnchorAtTopRight), the top-right
        // anchor point is draggable VERTICALLY — it writes EndY. Never
        // draggable in X: it is the curve's fixed end, at full-scale input.
        // Pit House behaves the same way for this point.
        public static readonly DependencyProperty AnchorEndDraggableInYProperty =
            DependencyProperty.Register(nameof(AnchorEndDraggableInY), typeof(bool), typeof(MozaCurveEditor),
                new FrameworkPropertyMetadata(false));
        public bool AnchorEndDraggableInY { get => (bool)GetValue(AnchorEndDraggableInYProperty); set => SetValue(AnchorEndDraggableInYProperty, value); }

        // Y of the top-right anchor point, in the same units as Y1..Y10 (so a
        // percentage of the span in span mode). NaN = the top: SpanHigh, or
        // YMax without a span. Free of the nodes — it may sit below them.
        public static readonly DependencyProperty EndYProperty =
            DependencyProperty.Register(nameof(EndY), typeof(double), typeof(MozaCurveEditor),
                new FrameworkPropertyMetadata(double.NaN,
                    FrameworkPropertyMetadataOptions.BindsTwoWayByDefault | FrameworkPropertyMetadataOptions.AffectsRender,
                    (d, e) => ((MozaCurveEditor)d).Recompute()));
        public double EndY { get => (double)GetValue(EndYProperty); set => SetValue(EndYProperty, value); }

        // Y sub-range the node values are a PERCENTAGE of, in axis units
        // (NaN on either = off, the default: node Y values are plain axis
        // values, as every other curve in this app uses them).
        //
        // The Pedal Feel curve's points are stored as percentages of the
        // Deadzone→Max Force span, but plotted in absolute kg so the two
        // sliders visibly move the curve: Deadzone lifts its start, and Max
        // Force rescales every point while its stored percentage stays put,
        // which is exactly what the wire does (see
        // docs/protocol/devices/mbooster.md "Pedal Feel").
        public static readonly DependencyProperty SpanLowProperty =
            DependencyProperty.Register(nameof(SpanLow), typeof(double), typeof(MozaCurveEditor),
                new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsRender,
                    (d, e) => ((MozaCurveEditor)d).Recompute()));
        public double SpanLow { get => (double)GetValue(SpanLowProperty); set => SetValue(SpanLowProperty, value); }

        public static readonly DependencyProperty SpanHighProperty =
            DependencyProperty.Register(nameof(SpanHigh), typeof(double), typeof(MozaCurveEditor),
                new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsRender,
                    (d, e) => ((MozaCurveEditor)d).Recompute()));
        public double SpanHigh { get => (double)GetValue(SpanHighProperty); set => SetValue(SpanHighProperty, value); }

        // Node Y values are percentages of SpanLow..SpanHigh rather than
        // plain axis values.
        private bool SpanMode => !double.IsNaN(SpanLow) && !double.IsNaN(SpanHigh);

        // Axis-unit width of that span. Zero (Max Force set down onto
        // Deadzone) flattens the curve onto SpanLow rather than dividing by
        // zero; the inverse conversion refuses to run at all.
        private double SpanRange => Math.Max(0, SpanHigh - SpanLow);

        private bool EndAnchorGrabbable => AnchorEndDraggableInY && AnchorAtTopRight && ShowAnchorPoints;

        // As drawn by default — keep in sync with the node Borders'
        // BorderThickness and the curve Path in MozaCurveEditorTemplate.
        public const double DefaultCurveStrokeThickness = 2.5;
        public const double DefaultNodeBorderThickness = 2.0;

        // The curve line's thickness. Pedal Feel scales it with Natural
        // Friction.
        public static readonly DependencyProperty CurveStrokeThicknessProperty =
            DependencyProperty.Register(nameof(CurveStrokeThickness), typeof(double), typeof(MozaCurveEditor),
                new FrameworkPropertyMetadata(DefaultCurveStrokeThickness));
        public double CurveStrokeThickness { get => (double)GetValue(CurveStrokeThicknessProperty); set => SetValue(CurveStrokeThicknessProperty, value); }

        // Outline of the two end points (see ShowAnchorPoints), drawn inward
        // so the circles keep their size. Pedal Feel scales them with the
        // Front / End Limit stiffness.
        public static readonly DependencyProperty AnchorStartBorderThicknessProperty =
            DependencyProperty.Register(nameof(AnchorStartBorderThickness), typeof(Thickness), typeof(MozaCurveEditor),
                new FrameworkPropertyMetadata(new Thickness(DefaultNodeBorderThickness)));
        public Thickness AnchorStartBorderThickness { get => (Thickness)GetValue(AnchorStartBorderThicknessProperty); set => SetValue(AnchorStartBorderThicknessProperty, value); }

        public static readonly DependencyProperty AnchorEndBorderThicknessProperty =
            DependencyProperty.Register(nameof(AnchorEndBorderThickness), typeof(Thickness), typeof(MozaCurveEditor),
                new FrameworkPropertyMetadata(new Thickness(DefaultNodeBorderThickness)));
        public Thickness AnchorEndBorderThickness { get => (Thickness)GetValue(AnchorEndBorderThicknessProperty); set => SetValue(AnchorEndBorderThicknessProperty, value); }

        // Diagonal y=x reference line from plot lower-left to upper-right —
        // the "nominal" / linear response. Shown on output curves to make it
        // easy to read deviation. Off on the EQ where a y=x line is
        // meaningless.
        public static readonly DependencyProperty ShowIdentityLineProperty =
            DependencyProperty.Register(nameof(ShowIdentityLine), typeof(bool), typeof(MozaCurveEditor),
                new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsRender,
                    (d, e) => ((MozaCurveEditor)d).Recompute()));
        public bool ShowIdentityLine { get => (bool)GetValue(ShowIdentityLineProperty); set => SetValue(ShowIdentityLineProperty, value); }

        public static readonly DependencyProperty XLabelFractionsProperty =
            DependencyProperty.Register(nameof(XLabelFractions), typeof(string), typeof(MozaCurveEditor),
                new FrameworkPropertyMetadata("0.0,0.196,0.392,0.588,0.784,0.98", FrameworkPropertyMetadataOptions.AffectsRender,
                    (d, e) => ((MozaCurveEditor)d).Recompute()));
        public string XLabelFractions { get => (string)GetValue(XLabelFractionsProperty); set => SetValue(XLabelFractionsProperty, value); }

        public static readonly DependencyProperty XAxisLabelsProperty =
            DependencyProperty.Register(nameof(XAxisLabels), typeof(string), typeof(MozaCurveEditor),
                new FrameworkPropertyMetadata("0,20,40,60,80,100", FrameworkPropertyMetadataOptions.AffectsRender,
                    (d, e) => ((MozaCurveEditor)d).Recompute()));
        public string XAxisLabels { get => (string)GetValue(XAxisLabelsProperty); set => SetValue(XAxisLabelsProperty, value); }

        public static readonly DependencyProperty YAxisLabelsProperty =
            DependencyProperty.Register(nameof(YAxisLabels), typeof(string), typeof(MozaCurveEditor),
                new FrameworkPropertyMetadata("100,75,50,25,0", FrameworkPropertyMetadataOptions.AffectsRender,
                    (d, e) => ((MozaCurveEditor)d).Recompute()));
        public string YAxisLabels { get => (string)GetValue(YAxisLabelsProperty); set => SetValue(YAxisLabelsProperty, value); }

        public static readonly DependencyProperty AccentBrushProperty =
            DependencyProperty.Register(nameof(AccentBrush), typeof(Brush), typeof(MozaCurveEditor),
                new PropertyMetadata(null));
        public Brush? AccentBrush { get => (Brush?)GetValue(AccentBrushProperty); set => SetValue(AccentBrushProperty, value); }

        // Live position indicator — a dot drawn ON the spline at the given
        // data-space X (same domain as XAxisLabels, e.g. 0..100), showing
        // where the pedal currently is exactly like the position bar does,
        // plus what the curve currently outputs for that input. NaN (default)
        // hides it. The caller (SettingsControl) is responsible for pushing
        // live values in at the same cadence as the position bar.
        public static readonly DependencyProperty LiveXProperty =
            DependencyProperty.Register(nameof(LiveX), typeof(double), typeof(MozaCurveEditor),
                new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsRender,
                    (d, e) => ((MozaCurveEditor)d).OnLiveXChanged()));
        public double LiveX { get => (double)GetValue(LiveXProperty); set => SetValue(LiveXProperty, value); }

        /// <summary><see cref="ICurveDragOwner"/>'s id for the top-right end point.</summary>
        public const int EndPoint = -1;

        // Opacity of a point the drag owner holds, as the start point's.
        private const double LockedPointOpacity = 0.45;

        private ICurveDragOwner? _dragOwner;

        /// <summary>
        /// Set while something else owns the points (Pedal Feel's Automatic bite
        /// point): only those it allows can be grabbed, the rest are dimmed, and
        /// a drag goes to it instead of moving the point. Setting it, even to the
        /// same owner, redraws for points it now allows or holds.
        /// </summary>
        public ICurveDragOwner? DragOwner
        {
            get => _dragOwner;
            set
            {
                _dragOwner = value;
                Recompute();
            }
        }

        // Yellow dot ON the spline where it first reaches this Y value, in
        // axis units (Pedal Feel: Max Threshold's kg). NaN (default) hides
        // it, as does a curve that never reaches it.
        public static readonly DependencyProperty ThresholdYProperty =
            DependencyProperty.Register(nameof(ThresholdY), typeof(double), typeof(MozaCurveEditor),
                new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsRender,
                    (d, e) => ((MozaCurveEditor)d).OnThresholdYChanged()));
        public double ThresholdY { get => (double)GetValue(ThresholdYProperty); set => SetValue(ThresholdYProperty, value); }

        // The spline/grid/labels only depend on the nodes and the size; the
        // live and threshold markers reuse what the last Recompute() built
        // instead of rebuilding the whole editor per 30 Hz sample.
        private (Point p1, Point c1, Point c2, Point p2)[]? _markerSegments;
        private Point[]? _markerNodePts;
        private double _markerPlotW;
        private double _markerAxisBottomY;

        private void OnLiveXChanged()
        {
            if (_markerSegments == null || _markerNodePts == null) { Recompute(); return; }
            UpdateLiveMarker(_markerSegments, _markerNodePts, _markerPlotW, _markerAxisBottomY);
        }

        private void OnThresholdYChanged()
        {
            if (_markerSegments == null) { Recompute(); return; }
            UpdateThresholdMarker(_markerSegments, _markerAxisBottomY);
        }

        // -------- Read-only geometry / node positions surfaced to template --------

        private static readonly DependencyPropertyKey CurveGeometryKey =
            DependencyProperty.RegisterReadOnly(nameof(CurveGeometry), typeof(Geometry),
                typeof(MozaCurveEditor), new PropertyMetadata(null));
        public static readonly DependencyProperty CurveGeometryProperty = CurveGeometryKey.DependencyProperty;
        public Geometry? CurveGeometry => (Geometry?)GetValue(CurveGeometryProperty);

        private static readonly DependencyPropertyKey GridGeometryKey =
            DependencyProperty.RegisterReadOnly(nameof(GridGeometry), typeof(Geometry),
                typeof(MozaCurveEditor), new PropertyMetadata(null));
        public static readonly DependencyProperty GridGeometryProperty = GridGeometryKey.DependencyProperty;
        public Geometry? GridGeometry => (Geometry?)GetValue(GridGeometryProperty);

        private static readonly DependencyPropertyKey ReferenceLineGeometryKey =
            DependencyProperty.RegisterReadOnly(nameof(ReferenceLineGeometry), typeof(Geometry),
                typeof(MozaCurveEditor), new PropertyMetadata(null));
        public static readonly DependencyProperty ReferenceLineGeometryProperty = ReferenceLineGeometryKey.DependencyProperty;
        public Geometry? ReferenceLineGeometry => (Geometry?)GetValue(ReferenceLineGeometryProperty);

        private static readonly DependencyPropertyKey IdentityLineGeometryKey =
            DependencyProperty.RegisterReadOnly(nameof(IdentityLineGeometry), typeof(Geometry),
                typeof(MozaCurveEditor), new PropertyMetadata(null));
        public static readonly DependencyProperty IdentityLineGeometryProperty = IdentityLineGeometryKey.DependencyProperty;
        public Geometry? IdentityLineGeometry => (Geometry?)GetValue(IdentityLineGeometryProperty);

        private static readonly DependencyPropertyKey LiveGuideLineGeometryKey =
            DependencyProperty.RegisterReadOnly(nameof(LiveGuideLineGeometry), typeof(Geometry),
                typeof(MozaCurveEditor), new PropertyMetadata(null));
        public static readonly DependencyProperty LiveGuideLineGeometryProperty = LiveGuideLineGeometryKey.DependencyProperty;
        public Geometry? LiveGuideLineGeometry => (Geometry?)GetValue(LiveGuideLineGeometryProperty);

        private static readonly DependencyPropertyKey LiveMarkerVisibleKey =
            DependencyProperty.RegisterReadOnly(nameof(LiveMarkerVisible), typeof(Visibility),
                typeof(MozaCurveEditor), new PropertyMetadata(Visibility.Collapsed));
        public static readonly DependencyProperty LiveMarkerVisibleProperty = LiveMarkerVisibleKey.DependencyProperty;
        public Visibility LiveMarkerVisible => (Visibility)GetValue(LiveMarkerVisibleProperty);

        private static readonly DependencyPropertyKey LiveMarkerLeftKey =
            DependencyProperty.RegisterReadOnly(nameof(LiveMarkerLeft), typeof(double),
                typeof(MozaCurveEditor), new PropertyMetadata(-10000.0));
        public static readonly DependencyProperty LiveMarkerLeftProperty = LiveMarkerLeftKey.DependencyProperty;
        public double LiveMarkerLeft => (double)GetValue(LiveMarkerLeftProperty);

        private static readonly DependencyPropertyKey LiveMarkerTopKey =
            DependencyProperty.RegisterReadOnly(nameof(LiveMarkerTop), typeof(double),
                typeof(MozaCurveEditor), new PropertyMetadata(-10000.0));
        public static readonly DependencyProperty LiveMarkerTopProperty = LiveMarkerTopKey.DependencyProperty;
        public double LiveMarkerTop => (double)GetValue(LiveMarkerTopProperty);

        private static readonly DependencyPropertyKey ThresholdMarkerVisibleKey =
            DependencyProperty.RegisterReadOnly(nameof(ThresholdMarkerVisible), typeof(Visibility),
                typeof(MozaCurveEditor), new PropertyMetadata(Visibility.Collapsed));
        public static readonly DependencyProperty ThresholdMarkerVisibleProperty = ThresholdMarkerVisibleKey.DependencyProperty;
        public Visibility ThresholdMarkerVisible => (Visibility)GetValue(ThresholdMarkerVisibleProperty);

        private static readonly DependencyPropertyKey ThresholdMarkerLeftKey =
            DependencyProperty.RegisterReadOnly(nameof(ThresholdMarkerLeft), typeof(double),
                typeof(MozaCurveEditor), new PropertyMetadata(-10000.0));
        public static readonly DependencyProperty ThresholdMarkerLeftProperty = ThresholdMarkerLeftKey.DependencyProperty;
        public double ThresholdMarkerLeft => (double)GetValue(ThresholdMarkerLeftProperty);

        private static readonly DependencyPropertyKey ThresholdMarkerTopKey =
            DependencyProperty.RegisterReadOnly(nameof(ThresholdMarkerTop), typeof(double),
                typeof(MozaCurveEditor), new PropertyMetadata(-10000.0));
        public static readonly DependencyProperty ThresholdMarkerTopProperty = ThresholdMarkerTopKey.DependencyProperty;
        public double ThresholdMarkerTop => (double)GetValue(ThresholdMarkerTopProperty);

        // The line picked out under the curve (see ShowLines).
        private static readonly DependencyPropertyKey SelectedLineGeometryKey =
            DependencyProperty.RegisterReadOnly(nameof(SelectedLineGeometry), typeof(Geometry),
                typeof(MozaCurveEditor), new PropertyMetadata(null));
        public static readonly DependencyProperty SelectedLineGeometryProperty = SelectedLineGeometryKey.DependencyProperty;
        public Geometry? SelectedLineGeometry => (Geometry?)GetValue(SelectedLineGeometryProperty);

        /// <summary>A click in the plot that grabbed no point, with the index of the
        /// line between two drawn points above or below it (0 = from the first).</summary>
        public event Action<int>? LineClicked;

        private Func<int, bool>? _lineSelected;
        private Func<int, CurveLineWave?>? _lineWave;
        private int _firstDrawnLine;

        /// <summary>Pick out lines of the curve and draw lines as waves,
        /// by the index <see cref="LineClicked"/> gives; null for none.</summary>
        public void ShowLines(Func<int, bool>? selected, Func<int, CurveLineWave?>? wave)
        {
            _lineSelected = selected;
            _lineWave = wave;
            if (_markerSegments == null) { Recompute(); return; }
            UpdateLines(_markerSegments);
        }

        private void UpdateLines((Point p1, Point c1, Point c2, Point p2)[] segments)
        {
            SetValue(CurveGeometryKey, LinesGeometry(segments, i => i >= _firstDrawnLine));
            SetValue(SelectedLineGeometryKey, _lineSelected == null ? null : LinesGeometry(segments, _lineSelected));
        }

        private Geometry? LinesGeometry((Point p1, Point c1, Point c2, Point p2)[] segments, Func<int, bool> pick)
        {
            var geom = new PathGeometry();
            PathFigure? fig = null;
            for (int i = 0; i < segments.Length; i++)
            {
                if (!pick(i)) { fig = null; continue; }
                var s = segments[i];
                if (fig == null)
                {
                    fig = new PathFigure { StartPoint = s.p1, IsClosed = false, IsFilled = false };
                    geom.Figures.Add(fig);
                }
                var wave = _lineWave?.Invoke(i);
                fig.Segments.Add(wave != null ? Wave(s, wave, geom) : new BezierSegment(s.c1, s.c2, s.p2, true));
            }
            if (geom.Figures.Count == 0) return null;
            geom.Freeze();
            return geom;
        }

        private const double WaveHeightPx = 9;
        private const double WaveLongestPx = 40;
        private const double WaveShortestPx = 6;
        private const double WaveTaperPx = 11;

        private const double ArrowPx = 8;
        // From the point's centre to the arrow's tip, clear of its circle.
        private const double ArrowTipPx = NodeHalf + 3;

        // The line as a sine across its own slope, dying out at both ends so it
        // still meets the points, and straight under its arrows.
        private static PathSegment Wave((Point p1, Point c1, Point c2, Point p2) s, CurveLineWave wave, PathGeometry arrows)
        {
            double height01 = Clamp01(wave.Height01), pitch01 = Clamp01(wave.Pitch01);
            // About a point per pixel, so the tightest wave stays smooth.
            int steps = Math.Max(40, (int)((s.c1 - s.p1).Length + (s.c2 - s.c1).Length + (s.p2 - s.c2).Length));
            var pts = new Point[steps + 1];
            var at = new double[steps + 1];
            for (int i = 0; i <= steps; i++)
            {
                double t = i / (double)steps, u = 1 - t;
                double a = u * u * u, b = 3 * u * u * t, c = 3 * u * t * t, d = t * t * t;
                pts[i] = new Point(a * s.p1.X + b * s.c1.X + c * s.c2.X + d * s.p2.X,
                                   a * s.p1.Y + b * s.c1.Y + c * s.c2.Y + d * s.p2.Y);
                if (i > 0) at[i] = at[i - 1] + (pts[i] - pts[i - 1]).Length;
            }
            double length = at[steps];
            // On a short line the arrows close up rather than cross.
            double tip = Math.Min(ArrowTipPx, length / 5), size = Math.Min(ArrowPx, length / 5);
            if (wave.ArrowAtStart) AddArrow(arrows, PointAt(pts, at, tip), PointAt(pts, at, tip + size), size);
            if (wave.ArrowAtEnd) AddArrow(arrows, PointAt(pts, at, length - tip), PointAt(pts, at, length - tip - size), size);
            double start = wave.ArrowAtStart ? tip + size : 0, end = length - (wave.ArrowAtEnd ? tip + size : 0);
            double span = end - start;

            double waveLength = WaveLongestPx * Math.Pow(WaveShortestPx / WaveLongestPx, pitch01);
            // Whole half waves, so it ends on the line.
            double cycles = Math.Max(1, Math.Round(2 * span / waveLength)) / 2;
            double taperPx = Math.Min(WaveTaperPx, span / 4);
            double width = s.p2.X - s.p1.X;
            var line = new PointCollection(steps);
            for (int i = 1; i < steps; i++)
            {
                var along = pts[i + 1] - pts[i - 1];
                if (along.Length < 1e-6) continue;
                along.Normalize();
                double off = 0;
                if (taperPx > 0 && at[i] > start && at[i] < end)
                {
                    double taper = Math.Min(1, Math.Min(at[i] - start, end - at[i]) / taperPx);
                    double gain = wave.Gain == null || width <= 0 ? 1 : Clamp01(wave.Gain(Clamp01((pts[i].X - s.p1.X) / width)));
                    off = WaveHeightPx * height01 * gain * taper * Math.Sin(2 * Math.PI * cycles * (at[i] - start) / span);
                }
                line.Add(new Point(pts[i].X + along.Y * off, pts[i].Y - along.X * off));
            }
            line.Add(s.p2);
            return new PolyLineSegment(line, true) { IsSmoothJoin = true };
        }

        private static double Clamp01(double v) => v > 0 ? Math.Min(1, v) : 0;

        // The point this far along the sampled line.
        private static Point PointAt(Point[] pts, double[] at, double distance)
        {
            int i = Array.BinarySearch(at, distance);
            return pts[Math.Min(pts.Length - 1, i < 0 ? ~i : i)];
        }

        private static void AddArrow(PathGeometry geom, Point tip, Point tail, double size)
        {
            var back = tail - tip;
            if (back.Length < 1e-6) return;
            back.Normalize();
            var across = new Vector(-back.Y, back.X) * (size * 0.7);
            var fig = new PathFigure { StartPoint = tip + back * size + across, IsClosed = true, IsFilled = true };
            fig.Segments.Add(new LineSegment(tip, true));
            fig.Segments.Add(new LineSegment(tip + back * size - across, true));
            geom.Figures.Add(fig);
        }

        // The line whose X range holds the pointer; -1 outside the curve.
        private int LineAt(Point p)
        {
            if (_markerSegments == null || p.Y < PadTop || p.Y > _markerAxisBottomY) return -1;
            for (int i = 0; i < _markerSegments.Length; i++)
                if (p.X >= _markerSegments[i].p1.X && p.X <= _markerSegments[i].p2.X) return i;
            return -1;
        }

        // EndpointRangeMode's two deadzones: the shaded bands, and each one's
        // width in % with its TextBlock's top-left corner (parked off-canvas
        // with no text when that end has none).
        private static readonly DependencyPropertyKey RangeDeadzoneGeometryKey =
            DependencyProperty.RegisterReadOnly(nameof(RangeDeadzoneGeometry), typeof(Geometry),
                typeof(MozaCurveEditor), new PropertyMetadata(null));
        public static readonly DependencyProperty RangeDeadzoneGeometryProperty = RangeDeadzoneGeometryKey.DependencyProperty;
        public Geometry? RangeDeadzoneGeometry => (Geometry?)GetValue(RangeDeadzoneGeometryProperty);

        private static readonly DependencyPropertyKey RangeStartDeadzoneTextKey =
            DependencyProperty.RegisterReadOnly(nameof(RangeStartDeadzoneText), typeof(string),
                typeof(MozaCurveEditor), new PropertyMetadata(string.Empty));
        public static readonly DependencyProperty RangeStartDeadzoneTextProperty = RangeStartDeadzoneTextKey.DependencyProperty;
        public string RangeStartDeadzoneText => (string)GetValue(RangeStartDeadzoneTextProperty);

        private static readonly DependencyPropertyKey RangeStartDeadzoneLeftKey =
            DependencyProperty.RegisterReadOnly(nameof(RangeStartDeadzoneLeft), typeof(double),
                typeof(MozaCurveEditor), new PropertyMetadata(-10000.0));
        public static readonly DependencyProperty RangeStartDeadzoneLeftProperty = RangeStartDeadzoneLeftKey.DependencyProperty;
        public double RangeStartDeadzoneLeft => (double)GetValue(RangeStartDeadzoneLeftProperty);

        private static readonly DependencyPropertyKey RangeStartDeadzoneTopKey =
            DependencyProperty.RegisterReadOnly(nameof(RangeStartDeadzoneTop), typeof(double),
                typeof(MozaCurveEditor), new PropertyMetadata(-10000.0));
        public static readonly DependencyProperty RangeStartDeadzoneTopProperty = RangeStartDeadzoneTopKey.DependencyProperty;
        public double RangeStartDeadzoneTop => (double)GetValue(RangeStartDeadzoneTopProperty);

        private static readonly DependencyPropertyKey RangeEndDeadzoneTextKey =
            DependencyProperty.RegisterReadOnly(nameof(RangeEndDeadzoneText), typeof(string),
                typeof(MozaCurveEditor), new PropertyMetadata(string.Empty));
        public static readonly DependencyProperty RangeEndDeadzoneTextProperty = RangeEndDeadzoneTextKey.DependencyProperty;
        public string RangeEndDeadzoneText => (string)GetValue(RangeEndDeadzoneTextProperty);

        private static readonly DependencyPropertyKey RangeEndDeadzoneLeftKey =
            DependencyProperty.RegisterReadOnly(nameof(RangeEndDeadzoneLeft), typeof(double),
                typeof(MozaCurveEditor), new PropertyMetadata(-10000.0));
        public static readonly DependencyProperty RangeEndDeadzoneLeftProperty = RangeEndDeadzoneLeftKey.DependencyProperty;
        public double RangeEndDeadzoneLeft => (double)GetValue(RangeEndDeadzoneLeftProperty);

        private static readonly DependencyPropertyKey RangeEndDeadzoneTopKey =
            DependencyProperty.RegisterReadOnly(nameof(RangeEndDeadzoneTop), typeof(double),
                typeof(MozaCurveEditor), new PropertyMetadata(-10000.0));
        public static readonly DependencyProperty RangeEndDeadzoneTopProperty = RangeEndDeadzoneTopKey.DependencyProperty;
        public double RangeEndDeadzoneTop => (double)GetValue(RangeEndDeadzoneTopProperty);

        // The two fixed anchor points (see ShowAnchorPoints) — Border
        // top-left corner, same convention as NodeXKeys, with the anchor's
        // own Y value (YMin / YMax) as the in-circle text.
        private static readonly DependencyPropertyKey AnchorStartVisibleKey =
            DependencyProperty.RegisterReadOnly(nameof(AnchorStartVisible), typeof(Visibility),
                typeof(MozaCurveEditor), new PropertyMetadata(Visibility.Collapsed));
        public static readonly DependencyProperty AnchorStartVisibleProperty = AnchorStartVisibleKey.DependencyProperty;
        public Visibility AnchorStartVisible => (Visibility)GetValue(AnchorStartVisibleProperty);

        private static readonly DependencyPropertyKey AnchorStartLeftKey =
            DependencyProperty.RegisterReadOnly(nameof(AnchorStartLeft), typeof(double),
                typeof(MozaCurveEditor), new PropertyMetadata(-10000.0));
        public static readonly DependencyProperty AnchorStartLeftProperty = AnchorStartLeftKey.DependencyProperty;
        public double AnchorStartLeft => (double)GetValue(AnchorStartLeftProperty);

        private static readonly DependencyPropertyKey AnchorStartTopKey =
            DependencyProperty.RegisterReadOnly(nameof(AnchorStartTop), typeof(double),
                typeof(MozaCurveEditor), new PropertyMetadata(-10000.0));
        public static readonly DependencyProperty AnchorStartTopProperty = AnchorStartTopKey.DependencyProperty;
        public double AnchorStartTop => (double)GetValue(AnchorStartTopProperty);

        private static readonly DependencyPropertyKey AnchorStartValueKey =
            DependencyProperty.RegisterReadOnly(nameof(AnchorStartValue), typeof(string),
                typeof(MozaCurveEditor), new PropertyMetadata(string.Empty));
        public static readonly DependencyProperty AnchorStartValueProperty = AnchorStartValueKey.DependencyProperty;
        public string AnchorStartValue => (string)GetValue(AnchorStartValueProperty);

        private static readonly DependencyPropertyKey AnchorEndVisibleKey =
            DependencyProperty.RegisterReadOnly(nameof(AnchorEndVisible), typeof(Visibility),
                typeof(MozaCurveEditor), new PropertyMetadata(Visibility.Collapsed));
        public static readonly DependencyProperty AnchorEndVisibleProperty = AnchorEndVisibleKey.DependencyProperty;
        public Visibility AnchorEndVisible => (Visibility)GetValue(AnchorEndVisibleProperty);

        private static readonly DependencyPropertyKey AnchorEndLeftKey =
            DependencyProperty.RegisterReadOnly(nameof(AnchorEndLeft), typeof(double),
                typeof(MozaCurveEditor), new PropertyMetadata(-10000.0));
        public static readonly DependencyProperty AnchorEndLeftProperty = AnchorEndLeftKey.DependencyProperty;
        public double AnchorEndLeft => (double)GetValue(AnchorEndLeftProperty);

        private static readonly DependencyPropertyKey AnchorEndTopKey =
            DependencyProperty.RegisterReadOnly(nameof(AnchorEndTop), typeof(double),
                typeof(MozaCurveEditor), new PropertyMetadata(-10000.0));
        public static readonly DependencyProperty AnchorEndTopProperty = AnchorEndTopKey.DependencyProperty;
        public double AnchorEndTop => (double)GetValue(AnchorEndTopProperty);

        private static readonly DependencyPropertyKey AnchorEndValueKey =
            DependencyProperty.RegisterReadOnly(nameof(AnchorEndValue), typeof(string),
                typeof(MozaCurveEditor), new PropertyMetadata(string.Empty));
        public static readonly DependencyProperty AnchorEndValueProperty = AnchorEndValueKey.DependencyProperty;
        public string AnchorEndValue => (string)GetValue(AnchorEndValueProperty);

        private static readonly DependencyPropertyKey AnchorEndOpacityKey =
            DependencyProperty.RegisterReadOnly(nameof(AnchorEndOpacity), typeof(double),
                typeof(MozaCurveEditor), new PropertyMetadata(1.0));
        public static readonly DependencyProperty AnchorEndOpacityProperty = AnchorEndOpacityKey.DependencyProperty;
        public double AnchorEndOpacity => (double)GetValue(AnchorEndOpacityProperty);

        // 10 node centre positions exposed individually for Canvas-positioned ellipses
        private static readonly DependencyPropertyKey[] NodeXKeys = new DependencyPropertyKey[10];
        private static readonly DependencyPropertyKey[] NodeYKeys = new DependencyPropertyKey[10];
        public static readonly DependencyProperty[] NodeXProperties = new DependencyProperty[10];
        public static readonly DependencyProperty[] NodeYProperties = new DependencyProperty[10];

        // 10 X-axis label Canvas.Left positions (already offset by -LabelWidth/2)
        private static readonly DependencyPropertyKey[] TickLabelXKeys = new DependencyPropertyKey[10];
        public static readonly DependencyProperty[] TickLabelXProperties = new DependencyProperty[10];

        // 10 X-axis label visibility flags (controls whether the slot has a string)
        private static readonly DependencyPropertyKey[] XAxisLabelKeys = new DependencyPropertyKey[10];
        public static readonly DependencyProperty[] XAxisLabelProperties = new DependencyProperty[10];

        // 10 in-circle value labels (stringified current Y value, integer)
        private static readonly DependencyPropertyKey[] NodeValueKeys = new DependencyPropertyKey[10];
        public static readonly DependencyProperty[] NodeValueProperties = new DependencyProperty[10];

        // 10 node opacities: dimmed while the drag owner holds the node.
        private static readonly DependencyPropertyKey[] NodeOpacityKeys = new DependencyPropertyKey[10];
        public static readonly DependencyProperty[] NodeOpacityProperties = new DependencyProperty[10];

        // Y-axis labels (text + Canvas.Top position) — 5 slots for the classic
        // ranges, 6 for the 10-band EQ's 0-500-in-100s axis.
        private static readonly DependencyPropertyKey[] YAxisLabelKeys = new DependencyPropertyKey[6];
        public static readonly DependencyProperty[] YAxisLabelProperties = new DependencyProperty[6];
        private static readonly DependencyPropertyKey[] YLabelYKeys = new DependencyPropertyKey[6];
        public static readonly DependencyProperty[] YLabelYProperties = new DependencyProperty[6];

        // Single shared DPs for label container positioning
        private static readonly DependencyPropertyKey XLabelCanvasTopKey =
            DependencyProperty.RegisterReadOnly(nameof(XLabelCanvasTop), typeof(double),
                typeof(MozaCurveEditor), new PropertyMetadata(0.0));
        public static readonly DependencyProperty XLabelCanvasTopProperty = XLabelCanvasTopKey.DependencyProperty;
        public double XLabelCanvasTop => (double)GetValue(XLabelCanvasTopProperty);

        private static readonly DependencyPropertyKey YLabelCanvasLeftKey =
            DependencyProperty.RegisterReadOnly(nameof(YLabelCanvasLeft), typeof(double),
                typeof(MozaCurveEditor), new PropertyMetadata(0.0));
        public static readonly DependencyProperty YLabelCanvasLeftProperty = YLabelCanvasLeftKey.DependencyProperty;
        public double YLabelCanvasLeft => (double)GetValue(YLabelCanvasLeftProperty);

        static void RegisterPerSlotProps()
        {
            for (int i = 0; i < 10; i++)
            {
                NodeXKeys[i] = DependencyProperty.RegisterReadOnly($"Node{i + 1}X", typeof(double),
                    typeof(MozaCurveEditor), new PropertyMetadata(0.0));
                NodeXProperties[i] = NodeXKeys[i].DependencyProperty;
                NodeYKeys[i] = DependencyProperty.RegisterReadOnly($"Node{i + 1}Y", typeof(double),
                    typeof(MozaCurveEditor), new PropertyMetadata(0.0));
                NodeYProperties[i] = NodeYKeys[i].DependencyProperty;

                TickLabelXKeys[i] = DependencyProperty.RegisterReadOnly($"TickLabel{i}X", typeof(double),
                    typeof(MozaCurveEditor), new PropertyMetadata(0.0));
                TickLabelXProperties[i] = TickLabelXKeys[i].DependencyProperty;

                XAxisLabelKeys[i] = DependencyProperty.RegisterReadOnly($"XAxisLabel{i}", typeof(string),
                    typeof(MozaCurveEditor), new PropertyMetadata(string.Empty));
                XAxisLabelProperties[i] = XAxisLabelKeys[i].DependencyProperty;

                NodeValueKeys[i] = DependencyProperty.RegisterReadOnly($"Node{i + 1}Value", typeof(string),
                    typeof(MozaCurveEditor), new PropertyMetadata(string.Empty));
                NodeValueProperties[i] = NodeValueKeys[i].DependencyProperty;

                NodeOpacityKeys[i] = DependencyProperty.RegisterReadOnly($"Node{i + 1}Opacity", typeof(double),
                    typeof(MozaCurveEditor), new PropertyMetadata(1.0));
                NodeOpacityProperties[i] = NodeOpacityKeys[i].DependencyProperty;
            }
            for (int i = 0; i < 6; i++)
            {
                YAxisLabelKeys[i] = DependencyProperty.RegisterReadOnly($"YAxisLabel{i}", typeof(string),
                    typeof(MozaCurveEditor), new PropertyMetadata(string.Empty));
                YAxisLabelProperties[i] = YAxisLabelKeys[i].DependencyProperty;

                YLabelYKeys[i] = DependencyProperty.RegisterReadOnly($"YLabel{i}Y", typeof(double),
                    typeof(MozaCurveEditor), new PropertyMetadata(-10000.0));
                YLabelYProperties[i] = YLabelYKeys[i].DependencyProperty;
            }
        }

        // Static initializer used so RegisterPerSlotProps runs after the
        // explicit DP fields above are initialised.
        private static readonly bool _staticInit = StaticInit();
        private static bool StaticInit()
        {
            RegisterPerSlotProps();
            return true;
        }

        // Convenience accessors for the template via Bind path strings
        public double Node1X => (double)GetValue(NodeXProperties[0]);
        public double Node1Y => (double)GetValue(NodeYProperties[0]);
        public double Node2X => (double)GetValue(NodeXProperties[1]);
        public double Node2Y => (double)GetValue(NodeYProperties[1]);
        public double Node3X => (double)GetValue(NodeXProperties[2]);
        public double Node3Y => (double)GetValue(NodeYProperties[2]);
        public double Node4X => (double)GetValue(NodeXProperties[3]);
        public double Node4Y => (double)GetValue(NodeYProperties[3]);
        public double Node5X => (double)GetValue(NodeXProperties[4]);
        public double Node5Y => (double)GetValue(NodeYProperties[4]);
        public double Node6X => (double)GetValue(NodeXProperties[5]);
        public double Node6Y => (double)GetValue(NodeYProperties[5]);
        public double Node7X => (double)GetValue(NodeXProperties[6]);
        public double Node7Y => (double)GetValue(NodeYProperties[6]);
        public double Node8X => (double)GetValue(NodeXProperties[7]);
        public double Node8Y => (double)GetValue(NodeYProperties[7]);
        public double Node9X => (double)GetValue(NodeXProperties[8]);
        public double Node9Y => (double)GetValue(NodeYProperties[8]);
        public double Node10X => (double)GetValue(NodeXProperties[9]);
        public double Node10Y => (double)GetValue(NodeYProperties[9]);

        public double TickLabel0X => (double)GetValue(TickLabelXProperties[0]);
        public double TickLabel1X => (double)GetValue(TickLabelXProperties[1]);
        public double TickLabel2X => (double)GetValue(TickLabelXProperties[2]);
        public double TickLabel3X => (double)GetValue(TickLabelXProperties[3]);
        public double TickLabel4X => (double)GetValue(TickLabelXProperties[4]);
        public double TickLabel5X => (double)GetValue(TickLabelXProperties[5]);
        public double TickLabel6X => (double)GetValue(TickLabelXProperties[6]);
        public double TickLabel7X => (double)GetValue(TickLabelXProperties[7]);
        public double TickLabel8X => (double)GetValue(TickLabelXProperties[8]);
        public double TickLabel9X => (double)GetValue(TickLabelXProperties[9]);

        public string XAxisLabel0 => (string)GetValue(XAxisLabelProperties[0]);
        public string XAxisLabel1 => (string)GetValue(XAxisLabelProperties[1]);
        public string XAxisLabel2 => (string)GetValue(XAxisLabelProperties[2]);
        public string XAxisLabel3 => (string)GetValue(XAxisLabelProperties[3]);
        public string XAxisLabel4 => (string)GetValue(XAxisLabelProperties[4]);
        public string XAxisLabel5 => (string)GetValue(XAxisLabelProperties[5]);
        public string XAxisLabel6 => (string)GetValue(XAxisLabelProperties[6]);
        public string XAxisLabel7 => (string)GetValue(XAxisLabelProperties[7]);
        public string XAxisLabel8 => (string)GetValue(XAxisLabelProperties[8]);
        public string XAxisLabel9 => (string)GetValue(XAxisLabelProperties[9]);

        public string Node1Value => (string)GetValue(NodeValueProperties[0]);
        public string Node2Value => (string)GetValue(NodeValueProperties[1]);
        public string Node3Value => (string)GetValue(NodeValueProperties[2]);
        public string Node4Value => (string)GetValue(NodeValueProperties[3]);
        public string Node5Value => (string)GetValue(NodeValueProperties[4]);
        public string Node6Value => (string)GetValue(NodeValueProperties[5]);
        public string Node7Value => (string)GetValue(NodeValueProperties[6]);
        public string Node8Value => (string)GetValue(NodeValueProperties[7]);
        public string Node9Value => (string)GetValue(NodeValueProperties[8]);
        public string Node10Value => (string)GetValue(NodeValueProperties[9]);

        public double Node1Opacity => (double)GetValue(NodeOpacityProperties[0]);
        public double Node2Opacity => (double)GetValue(NodeOpacityProperties[1]);
        public double Node3Opacity => (double)GetValue(NodeOpacityProperties[2]);
        public double Node4Opacity => (double)GetValue(NodeOpacityProperties[3]);
        public double Node5Opacity => (double)GetValue(NodeOpacityProperties[4]);
        public double Node6Opacity => (double)GetValue(NodeOpacityProperties[5]);
        public double Node7Opacity => (double)GetValue(NodeOpacityProperties[6]);
        public double Node8Opacity => (double)GetValue(NodeOpacityProperties[7]);
        public double Node9Opacity => (double)GetValue(NodeOpacityProperties[8]);
        public double Node10Opacity => (double)GetValue(NodeOpacityProperties[9]);

        public string YAxisLabel0 => (string)GetValue(YAxisLabelProperties[0]);
        public string YAxisLabel1 => (string)GetValue(YAxisLabelProperties[1]);
        public string YAxisLabel2 => (string)GetValue(YAxisLabelProperties[2]);
        public string YAxisLabel3 => (string)GetValue(YAxisLabelProperties[3]);
        public string YAxisLabel4 => (string)GetValue(YAxisLabelProperties[4]);
        public string YAxisLabel5 => (string)GetValue(YAxisLabelProperties[5]);

        public double YLabel0Y => (double)GetValue(YLabelYProperties[0]);
        public double YLabel1Y => (double)GetValue(YLabelYProperties[1]);
        public double YLabel2Y => (double)GetValue(YLabelYProperties[2]);
        public double YLabel3Y => (double)GetValue(YLabelYProperties[3]);
        public double YLabel4Y => (double)GetValue(YLabelYProperties[4]);
        public double YLabel5Y => (double)GetValue(YLabelYProperties[5]);

        // -------- Layout constants --------
        private const double PadLeft = 36;
        private const double PadRight = 14;
        private const double PadTop = 14;
        private const double PadBottom = 32;
        private const double XLabelWidth = 32;      // Width of each X-axis label TextBlock
        private const double XLabelTopOffset = 4;   // Pixels below plot bottom
        // Draggable node diameter. Big enough to host the current value
        // (e.g. "100", "400") at FontMono 11pt inside the circle while
        // visually occluding the spline that passes through the centre.
        // Keep in sync with the Border Width/Height in MozaCurveEditorTemplate.
        private const double NodeSize = 28;
        private const double NodeHalf = NodeSize / 2.0;

        // Live and threshold markers — deliberately smaller than the
        // draggable nodes so they don't visually compete with them. Keep in
        // sync with the Ellipse Width/Height in MozaCurveEditorTemplate.
        private const double MarkerSize = 10;
        private const double MarkerHalf = MarkerSize / 2.0;

        // Deadzone % label box. Keep in sync with its TextBlock Width in
        // MozaCurveEditorTemplate.
        private const double DeadzoneLabelWidth = 36;
        private const double DeadzoneLabelHalfHeight = 8;

        // The visual X axis is uniformly compressed by 0.98 so the 28-px node
        // circle (plus its glow) on the last node clears the outer Border's
        // rounded corner. Every node is shifted by the same scale factor —
        // i.e. data X=k% lands at visual fraction (k/100) × 0.98 — so the
        // axis stays linear and the LINEAR preset's dots all sit exactly on
        // the y=x identity line below (which also uses 0.98 as its right
        // endpoint). Hardware-side X breakpoints (20/40/60/80/100 — written
        // by the curve presets) are unchanged; this is purely a visual shift.
        private static readonly double[] Default5NodeFractions = { 0.196, 0.392, 0.588, 0.784, 0.98 };

        public override void OnApplyTemplate()
        {
            base.OnApplyTemplate();
            HookCanvas();
            Recompute();
        }

        protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
        {
            base.OnRenderSizeChanged(sizeInfo);
            Recompute();
        }

        // -------- Drag state --------
        private int _dragNode = -1;
        // Set instead of _dragNode when the grab landed on the vertically
        // draggable top-right anchor point (see AnchorEndDraggableInY) —
        // kept separate rather than encoded as a negative _dragNode so every
        // existing `_dragNode >= 0` / `< 0` test keeps its meaning.
        private bool _dragEndAnchor;
        // The drag owner the drag in progress went to (see DragOwner).
        private ICurveDragOwner? _ownedDrag;
        private Canvas? _canvas;

        // Drag modifiers: Ctrl scales pointer motion by FineDragFactor, Shift
        // snaps the dragged value to multiples of SnapStep.
        private const double FineDragFactor = 0.25;
        private const double SnapStep = 5.0;
        private Point _lastPointer;
        // Dragged point minus pointer; only changes while Ctrl is held.
        private Vector _fineOffset;

        private static bool FineModifier => (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        private static bool SnapModifier => (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

        private static double Snap(double v) => Math.Round(v / SnapStep) * SnapStep;

        private Point DraggedPointCentre() => _dragEndAnchor
            ? new Point(AnchorEndLeft + NodeHalf, AnchorEndTop + NodeHalf)
            : new Point((double)GetValue(NodeXProperties[_dragNode]) + NodeHalf,
                        (double)GetValue(NodeYProperties[_dragNode]) + NodeHalf);

        private void HookCanvas()
        {
            _canvas = GetTemplateChild("PART_Canvas") as Canvas;
            if (_canvas != null)
            {
                _canvas.MouseLeftButtonDown += OnMouseDown;
                _canvas.MouseMove += OnMouseMove;
                _canvas.MouseLeftButtonUp += OnMouseUp;
                _canvas.LostMouseCapture += (_, __) => EndDrag();
            }
        }

        private void OnMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (_canvas == null) return;
            var p = e.GetPosition(_canvas);
            var owner = _dragOwner;
            _dragNode = FindClosestNode(p, owner);
            // The end anchor sits right next to the last node's own hit area,
            // so whichever centre the pointer is actually nearer wins.
            _dragEndAnchor = HitEndAnchorCloser(p, _dragNode, owner);
            if (_dragEndAnchor) _dragNode = -1;
            if (_dragNode >= 0 || _dragEndAnchor)
            {
                _canvas.CaptureMouse();
                if (owner != null)
                {
                    _ownedDrag = owner;
                    owner.BeginDrag(_dragEndAnchor ? EndPoint : _dragNode);
                }
                _lastPointer = p;
                if (FineModifier)
                {
                    // Fine drags start from the node itself rather than jumping
                    // it to the pointer.
                    _fineOffset = DraggedPointCentre() - p;
                }
                else
                {
                    _fineOffset = new Vector();
                    ApplyDrag(p);
                }
                e.Handled = true;
            }
            else if (LineClicked != null)
            {
                int line = LineAt(p);
                if (line < 0) return;
                LineClicked(line);
                e.Handled = true;
            }
        }

        private void OnMouseMove(object sender, MouseEventArgs e)
        {
            if ((_dragNode < 0 && !_dragEndAnchor) || _canvas == null) return;
            if (e.LeftButton != MouseButtonState.Pressed) { _canvas.ReleaseMouseCapture(); EndDrag(); return; }
            var p = e.GetPosition(_canvas);
            if (FineModifier) _fineOffset -= (p - _lastPointer) * (1 - FineDragFactor);
            _lastPointer = p;
            ApplyDrag(p + _fineOffset);
        }

        private void OnMouseUp(object sender, MouseButtonEventArgs e)
        {
            if (_canvas != null && _canvas.IsMouseCaptured) _canvas.ReleaseMouseCapture();
            EndDrag();
        }

        // Every path out of a drag lands here (mouse-up, lost capture, button
        // released outside the canvas).
        private void EndDrag()
        {
            var owned = _ownedDrag;
            _ownedDrag = null;
            _dragNode = -1;
            _dragEndAnchor = false;
            owned?.EndDrag();
        }

        // Nearest node within grabbing distance that the owner lets go of; -1 for none.
        private int FindClosestNode(Point p, ICurveDragOwner? owner)
        {
            int n = ClampedNodeCount();
            int best = -1;
            // Visual radius is NodeHalf; pad outward so the user has some
            // forgiveness when clicking near (but not exactly on) the circle.
            double r = NodeHalf + 4.0;
            double bestDist = r * r;
            for (int i = 0; i < n; i++)
            {
                if (owner != null && !owner.CanDrag(i)) continue;
                // NodeXProperties stores the Border's top-left — re-centre
                // before measuring distance so the hit area is concentric
                // with the visible circle.
                double cx = (double)GetValue(NodeXProperties[i]) + NodeHalf;
                double cy = (double)GetValue(NodeYProperties[i]) + NodeHalf;
                double dx = p.X - cx;
                double dy = p.Y - cy;
                double d = dx * dx + dy * dy;
                if (d < bestDist) { bestDist = d; best = i; }
            }
            return best;
        }

        // True when the vertically draggable end anchor is both hit and nearer
        // to the pointer than <paramref name="bestNode"/> (-1 = no node hit).
        private bool HitEndAnchorCloser(Point p, int bestNode, ICurveDragOwner? owner)
        {
            if (!EndAnchorGrabbable || AnchorEndVisible != Visibility.Visible) return false;
            if (owner != null && !owner.CanDrag(EndPoint)) return false;
            double r = NodeHalf + 4.0;
            double cx = AnchorEndLeft + NodeHalf;
            double cy = AnchorEndTop + NodeHalf;
            double d = (p.X - cx) * (p.X - cx) + (p.Y - cy) * (p.Y - cy);
            if (d > r * r) return false;
            if (bestNode < 0) return true;
            double nx = (double)GetValue(NodeXProperties[bestNode]) + NodeHalf;
            double ny = (double)GetValue(NodeYProperties[bestNode]) + NodeHalf;
            return d < (p.X - nx) * (p.X - nx) + (p.Y - ny) * (p.Y - ny);
        }

        // Pointer X → data X: 0..100 across the plot (its 0.98 compression
        // undone), unclamped.
        private double PointerToDataX(Point p, bool snap)
        {
            double w = _canvas?.ActualWidth ?? ActualWidth;
            double plotW = Math.Max(1, w - PadLeft - PadRight);
            double dataX = (p.X - PadLeft) / (0.98 * plotW) * 100.0;
            return snap ? Snap(dataX) : dataX;
        }

        // Pointer Y → axis units.
        private double PointerToAxisValue(Point p)
        {
            double h = _canvas?.ActualHeight ?? ActualHeight;
            double plotH = Math.Max(1, h - PadTop - PadBottom);
            double y01 = (h - PadBottom - p.Y) / plotH;
            return YMin + y01 * Math.Max(1, YMax - YMin);
        }

        // Pointer Y → a stored point value: whole axis units, or an unrounded
        // percentage of SpanLow..SpanHigh when that's in use (the owner keeps
        // its own precision — whole percents can't hold every axis value, so
        // Shift's snap missed), clamped in that same space. Snap acts on the
        // axis value shown in the point. False on a collapsed span (Max Force
        // set down onto Deadzone), which has no Y to place a point at.
        private bool TryPointerToStoredY(Point p, bool snap, out double v)
        {
            v = 0;
            bool span = SpanMode;
            double spanRange = span ? SpanRange : 0;
            if (span && spanRange <= 0) return false;
            double axisValue = PointerToAxisValue(p);
            if (snap) axisValue = Snap(axisValue);
            double storedMin = span ? 0.0 : YMin;
            double storedMax = span ? 100.0 : YMax;
            v = span
                ? (axisValue - SpanLow) / spanRange * 100.0
                : Math.Round(axisValue);
            v = Math.Max(storedMin, Math.Min(storedMax, v));
            return true;
        }

        private void ApplyDrag(Point p)
        {
            bool snap = SnapModifier;

            if (_ownedDrag != null)
            {
                _ownedDrag.Drag(PointerToDataX(p, snap), TryPointerToStoredY(p, snap, out double owned) ? owned : double.NaN);
                return;
            }

            // Top-right anchor: vertical only, writes EndY (see
            // AnchorEndDraggableInY).
            if (_dragEndAnchor)
            {
                if (TryPointerToStoredY(p, snap, out double end)) EndY = end;
                return;
            }

            int lastNode = ClampedNodeCount() - 1;
            bool isEndpoint = _dragNode == 0 || _dragNode == lastNode;

            // Vertical drag; a collapsed span skips it and leaves horizontal
            // drag working.
            if (!(EndpointRangeMode && _dragNode == 0) && TryPointerToStoredY(p, snap, out double v))
            {
                if (!double.IsNaN(LastNodeYMax) && _dragNode == lastNode)
                    v = Math.Min(v, LastNodeYMax);
                SetY(_dragNode, v);
            }

            // Horizontal drag (see AllowHorizontalDrag). Clamped between
            // immediate neighbours (min 1-unit gap) so nodes can never cross
            // and the curve's X stays monotonic; EndpointRangeMode clamps the
            // two endpoints against each other instead.
            if (AllowHorizontalDrag && _dragNode >= 0 && _dragNode < 6
                && !(LockLastNodeX && _dragNode == lastNode)
                && !(LockFirstNodeX && _dragNode == 0)
                && !(EndpointRangeMode && !isEndpoint))
            {
                double dataX = PointerToDataX(p, snap);

                double lo, hi;
                if (EndpointRangeMode)
                {
                    double gap = Math.Max(0, MinEndpointGap);
                    lo = _dragNode == 0 ? 0.0 : GetX(0) + gap;
                    hi = _dragNode == 0 ? GetX(lastNode) - gap : 100.0;
                }
                else
                {
                    // The top-right corner anchor is a real point of the curve
                    // (AnchorAtTopRight), so the last node owes it the same
                    // 1-unit gap every other neighbour pair gets — otherwise it
                    // can be dragged onto it, giving two points at X=100.
                    double lastHi = AnchorAtTopRight ? 99.0 : 100.0;
                    lo = _dragNode == 0 ? 1.0 : GetX(_dragNode - 1) + 1.0;
                    hi = _dragNode == lastNode ? lastHi : GetX(_dragNode + 1) - 1.0;
                }
                if (hi < lo) hi = lo;
                SetX(_dragNode, Math.Round(Math.Max(lo, Math.Min(hi, dataX))));
            }
        }

        // Node X in data space. In EndpointRangeMode the in-between nodes are
        // evenly spaced between the two endpoints, whatever X2..X5 hold.
        private double NodeDataX(int i, int nodeCount)
        {
            int last = nodeCount - 1;
            if (!EndpointRangeMode || i <= 0 || i >= last) return GetX(i);
            double first = GetX(0);
            return first + i * (GetX(last) - first) / last;
        }

        // Park (or place) one end point's circle. Off-canvas when hidden so a
        // stale position can't ghost-render.
        private void SetAnchorPoint(bool show, Point p, double value,
            DependencyPropertyKey visibleKey, DependencyPropertyKey leftKey,
            DependencyPropertyKey topKey, DependencyPropertyKey valueKey)
        {
            if (show)
            {
                SetValue(visibleKey, Visibility.Visible);
                SetValue(leftKey, p.X - NodeHalf);
                SetValue(topKey, p.Y - NodeHalf);
                SetValue(valueKey, ((int)Math.Round(value)).ToString(CultureInfo.InvariantCulture));
            }
            else
            {
                SetValue(visibleKey, Visibility.Collapsed);
                SetValue(leftKey, -10000.0);
                SetValue(topKey, -10000.0);
                SetValue(valueKey, string.Empty);
            }
        }

        private void SetY(int i, double v)
        {
            switch (i)
            {
                case 0: Y1 = v; break;
                case 1: Y2 = v; break;
                case 2: Y3 = v; break;
                case 3: Y4 = v; break;
                case 4: Y5 = v; break;
                case 5: Y6 = v; break;
                case 6: Y7 = v; break;
                case 7: Y8 = v; break;
                case 8: Y9 = v; break;
                case 9: Y10 = v; break;
            }
        }

        private double GetX(int i)
        {
            switch (i)
            {
                case 0: return X1;
                case 1: return X2;
                case 2: return X3;
                case 3: return X4;
                case 4: return X5;
                case 5: return X6;
                default: return 0;
            }
        }

        private void SetX(int i, double v)
        {
            switch (i)
            {
                case 0: X1 = v; break;
                case 1: X2 = v; break;
                case 2: X3 = v; break;
                case 3: X4 = v; break;
                case 4: X5 = v; break;
                case 5: X6 = v; break;
            }
        }

        // -------- Geometry recomputation --------

        private int ClampedNodeCount()
        {
            int n = NodeCount;
            if (n < 5) return 5;
            if (n > 10) return 10;
            return n;
        }

        private static double[] ParseFractions(string? csv, double[] fallback)
        {
            if (string.IsNullOrWhiteSpace(csv)) return fallback;
            var parts = csv!.Split(',');
            var result = new double[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                if (!double.TryParse(parts[i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out result[i]))
                    return fallback;
            }
            return result;
        }

        private static string[] ParseLabels(string? csv)
        {
            if (string.IsNullOrEmpty(csv)) return Array.Empty<string>();
            var parts = csv!.Split(',');
            for (int i = 0; i < parts.Length; i++) parts[i] = parts[i].Trim();
            return parts;
        }

        private void Recompute()
        {
            double w = ActualWidth;
            double h = ActualHeight;
            if (w <= 0 || h <= 0) return;

            double plotW = Math.Max(1, w - PadLeft - PadRight);
            double plotH = Math.Max(1, h - PadTop - PadBottom);
            int nodeCount = ClampedNodeCount();

            // ---- Node X fractions / Y values ----
            double[] nodeFracs;
            if (AllowHorizontalDrag && nodeCount <= 6)
            {
                // Nodes are user-draggable in X (see ApplyDrag) — derive
                // fractions from X1..X6 instead of the fixed NodeXFractions
                // string. Same 0.98 compression as Default5NodeFractions so
                // a never-dragged node lands exactly where it always has.
                nodeFracs = new double[nodeCount];
                for (int i = 0; i < nodeCount; i++)
                    nodeFracs[i] = Math.Max(0, Math.Min(1, (NodeDataX(i, nodeCount) / 100.0) * 0.98));
            }
            else
            {
                nodeFracs = ParseFractions(NodeXFractions, Default5NodeFractions);
                if (nodeFracs.Length < nodeCount)
                {
                    // Caller didn't supply enough fractions; fall back to evenly
                    // spaced column centres so we render something sensible.
                    nodeFracs = new double[nodeCount];
                    for (int i = 0; i < nodeCount; i++) nodeFracs[i] = (2.0 * i + 1) / (2.0 * nodeCount);
                }
            }
            double[] ys = { Y1, Y2, Y3, Y4, Y5, Y6, Y7, Y8, Y9, Y10 };
            double range = Math.Max(1, YMax - YMin);
            // Node values are a percentage of SpanLow..SpanHigh in span mode
            // (Pedal Feel), plain axis values everywhere else.
            bool spanMode = SpanMode;
            double spanLow = spanMode ? SpanLow : 0.0;
            double spanRange = spanMode ? SpanRange : 0.0;

            // ---- Node pixel positions + in-circle value strings ----
            var pts = new Point[nodeCount];
            for (int i = 0; i < nodeCount; i++)
            {
                double frac = Math.Max(0, Math.Min(1, nodeFracs[i]));
                double x = PadLeft + frac * plotW;
                double yValue = spanMode ? spanLow + (ys[i] / 100.0) * spanRange : ys[i];
                double yClamped = Math.Max(YMin, Math.Min(YMax, yValue));
                if (!double.IsNaN(LastNodeYMax) && i == nodeCount - 1)
                    yClamped = Math.Min(yClamped, LastNodeYMax);
                double y = PadTop + (1 - (yClamped - YMin) / range) * plotH;
                pts[i] = new Point(x, y);
                // Canvas.Left/Top are top-left corner — back the centre off by
                // half the node diameter so the circle is centred on (x, y).
                SetValue(NodeXKeys[i], x - NodeHalf);
                SetValue(NodeYKeys[i], y - NodeHalf);
                SetValue(NodeValueKeys[i], ((int)Math.Round(yClamped)).ToString(CultureInfo.InvariantCulture));
            }
            // Park unused node slots well off-canvas (also clears any stale
            // value string the template might still display).
            for (int i = nodeCount; i < 10; i++)
            {
                SetValue(NodeXKeys[i], -10000.0);
                SetValue(NodeYKeys[i], -10000.0);
                SetValue(NodeValueKeys[i], string.Empty);
            }

            // Points the drag owner holds are dimmed (see DragOwner).
            var owner = _dragOwner;
            for (int i = 0; i < 10; i++)
                SetValue(NodeOpacityKeys[i], owner != null && i < nodeCount && !owner.CanDrag(i) ? LockedPointOpacity : 1.0);
            SetValue(AnchorEndOpacityKey, owner != null && !owner.CanDrag(EndPoint) ? LockedPointOpacity : 1.0);

            // ---- Catmull-Rom spline ----
            // `real` holds every point the visible curve actually passes
            // through, in order — the draggable nodes, optionally prefixed
            // with the plot's lower-left corner (AnchorAtOrigin) and/or
            // suffixed with its upper-right corner (AnchorAtTopRight), both
            // as genuine drawn points rather than mere tangent helpers.
            // Standard Catmull-Rom flat-tangent endpoints: `allPts` pads
            // `real` with a duplicate of its own first/last point on each
            // side purely so the p0/p3 tangent terms have something to read
            // — this reproduces the pre-existing "flat tangent at the first/
            // last drawn point" behaviour for every current curve (anchored
            // or not) and extends the same rule to the new top-right anchor.
            bool anchorStart = AnchorAtOrigin;
            bool anchorEnd = AnchorAtTopRight;
            int realCount = nodeCount + (anchorStart ? 1 : 0) + (anchorEnd ? 1 : 0);
            var real = new Point[realCount];
            int wi = 0;
            // In span mode the start anchor is the span's low end (Pedal Feel:
            // Deadzone) and the end anchor sits at EndY percent of the span
            // (unset = its top, Max Force), so both ride with those values
            // instead of being pinned to the plot's corners.
            // Unclamped span here, as the wire computes it (see
            // MBoosterCurveMath.ComputeFeelCurveEndY).
            double endY = EndY;
            double endRaw = spanMode
                ? (double.IsNaN(endY) ? SpanHigh : spanLow + (endY / 100.0) * (SpanHigh - spanLow))
                : (double.IsNaN(endY) ? YMax : endY);
            double startValue = spanMode ? Math.Max(YMin, Math.Min(YMax, spanLow)) : YMin;
            double endValue = Math.Max(YMin, Math.Min(YMax, endRaw));
            double startPixY = PadTop + (1 - (startValue - YMin) / range) * plotH;
            double endPixY = PadTop + (1 - (endValue - YMin) / range) * plotH;
            if (anchorStart) real[wi++] = new Point(PadLeft, startPixY);
            for (int i = 0; i < nodeCount; i++) real[wi++] = pts[i];
            if (anchorEnd) real[wi++] = new Point(PadLeft + 0.98 * plotW, endPixY);

            // Same two points, optionally drawn as node circles the user
            // can't drag sideways — see ShowAnchorPoints.
            bool drawAnchors = ShowAnchorPoints;
            SetAnchorPoint(drawAnchors && anchorStart, real[0], startValue,
                AnchorStartVisibleKey, AnchorStartLeftKey, AnchorStartTopKey, AnchorStartValueKey);
            SetAnchorPoint(drawAnchors && anchorEnd, real[realCount - 1], endValue,
                AnchorEndVisibleKey, AnchorEndLeftKey, AnchorEndTopKey, AnchorEndValueKey);

            var allPts = new Point[realCount + 2];
            allPts[0] = real[0];
            for (int i = 0; i < realCount; i++) allPts[i + 1] = real[i];
            allPts[realCount + 1] = real[realCount - 1];

            // EndpointRangeMode doesn't draw the origin → start lead-in (its
            // start deadzone band stands for it), but keeps the origin as the
            // tangent helper and in `segments`, so the curve's shape and the
            // markers are unchanged.
            _firstDrawnLine = EndpointRangeMode && anchorStart ? 1 : 0;
            // Cached alongside geometry construction so the live and
            // threshold markers (below) can locate their exact pixel point ON
            // the spline without re-deriving the Catmull-Rom tangents a
            // second time.
            int segCount = realCount - 1;
            var segments = new (Point p1, Point c1, Point c2, Point p2)[segCount];
            for (int i = 0; i < segCount; i++)
            {
                Point p0 = allPts[i];
                Point p1 = allPts[i + 1];
                Point p2 = allPts[i + 2];
                Point p3 = allPts[i + 3];
                Point c1 = new Point(p1.X + (p2.X - p0.X) / 6.0, p1.Y + (p2.Y - p0.Y) / 6.0);
                Point c2 = new Point(p2.X - (p3.X - p1.X) / 6.0, p2.Y - (p3.Y - p1.Y) / 6.0);
                segments[i] = (p1, c1, c2, p2);
            }

            UpdateRangeDeadzones(pts, nodeCount, plotW, plotH);

            _markerSegments = segments;
            _markerNodePts = pts;
            _markerPlotW = plotW;
            _markerAxisBottomY = PadTop + plotH;
            UpdateLines(segments);
            UpdateLiveMarker(segments, pts, plotW, PadTop + plotH);
            UpdateThresholdMarker(segments, PadTop + plotH);

            // ---- Background grid (4 interior horizontal + 4 vertical lines) ----
            // Vertical lines scale with the rightmost node fraction so they
            // stay under the dots/labels when the X axis is compressed; the
            // horizontal lines stay evenly spaced (Y axis is always linear).
            // Exception: AllowHorizontalDrag curves (Sim Input Mapping,
            // Pedal Feel, the FFB output curve) always use the full 0-100%
            // span instead — their nodes can end up anywhere along X, so
            // tying the grid to wherever the LAST node currently happens to
            // sit would shrink/shift the whole grid as it's dragged, right
            // when a stable position reference matters most. Every
            // fixed-X curve (EQ, Handbrake, Throttle, Brake, Clutch) keeps
            // its existing behaviour unchanged.
            double xScale = AllowHorizontalDrag ? 0.98 : Math.Max(0, Math.Min(1, nodeFracs[nodeCount - 1]));
            var grid = new GeometryGroup();
            for (int i = 1; i <= 4; i++)
            {
                double frac = i / 5.0;
                grid.Children.Add(new LineGeometry(
                    new Point(PadLeft, PadTop + frac * plotH),
                    new Point(PadLeft + plotW, PadTop + frac * plotH)));
                double vFrac = frac * xScale;
                grid.Children.Add(new LineGeometry(
                    new Point(PadLeft + vFrac * plotW, PadTop),
                    new Point(PadLeft + vFrac * plotW, PadTop + plotH)));
            }
            grid.Freeze();
            SetValue(GridGeometryKey, grid);

            // ---- Optional reference line (e.g. EQ neutral at 100%) ----
            double refY = ReferenceLineY;
            if (!double.IsNaN(refY) && refY >= YMin && refY <= YMax)
            {
                double yPix = PadTop + (1 - (refY - YMin) / range) * plotH;
                var refLine = new LineGeometry(
                    new Point(PadLeft, yPix),
                    new Point(PadLeft + plotW, yPix));
                refLine.Freeze();
                SetValue(ReferenceLineGeometryKey, refLine);
            }
            else
            {
                SetValue(ReferenceLineGeometryKey, null);
            }

            // ---- Optional y=x identity / nominal line (output curves only) ----
            // Always the TRUE diagonal from data (0,0) to (100,100) — same
            // 0.98 inset every node/anchor pixel position uses (so the line
            // doesn't get clipped at the plot's true right edge), but that's
            // a rendering-only margin, not a stand-in for data-space X.
            // BUG (fixed): this used to end at the rightmost NODE's own
            // fraction instead of a fixed 0.98 — harmless for curves whose
            // last node always sits at data (100,100) by construction (FFB,
            // Sim Input Mapping, Throttle/Brake/Clutch), but for a curve
            // like Pedal Feel — AnchorAtTopRight, whose last DRAGGABLE node
            // legitimately defaults short of 100% (e.g. ~98%) while the
            // curve itself still runs on to a separate fixed (100,100)
            // corner anchor — the old logic stopped the dashed reference
            // short of that corner AND pinned its Y to YMax at the node's
            // (too-far-left) X, producing a line that wasn't really y=x at
            // all and visibly diverged from the actual plotted curve near
            // the top-right (see linear.png).
            if (ShowIdentityLine)
            {
                var ident = new LineGeometry(
                    new Point(PadLeft, PadTop + plotH),
                    new Point(PadLeft + 0.98 * plotW, PadTop));
                ident.Freeze();
                SetValue(IdentityLineGeometryKey, ident);
            }
            else
            {
                SetValue(IdentityLineGeometryKey, null);
            }

            // ---- X-axis labels ----
            double[] labelFracs = ParseFractions(XLabelFractions, new[] { 0.0, 0.2, 0.4, 0.6, 0.8, 1.0 });
            string[] xLabels = ParseLabels(XAxisLabels);
            for (int i = 0; i < 10; i++)
            {
                if (i < labelFracs.Length && i < xLabels.Length && !string.IsNullOrEmpty(xLabels[i]))
                {
                    double frac = Math.Max(0, Math.Min(1, labelFracs[i]));
                    double centerX = PadLeft + frac * plotW;
                    SetValue(TickLabelXKeys[i], centerX - XLabelWidth / 2.0);
                    SetValue(XAxisLabelKeys[i], xLabels[i]);
                }
                else
                {
                    // Park unused slots off-canvas so their TextBlocks don't
                    // ghost-render even if they pick up a stray binding.
                    SetValue(TickLabelXKeys[i], -1000.0);
                    SetValue(XAxisLabelKeys[i], string.Empty);
                }
            }
            SetValue(XLabelCanvasTopKey, PadTop + plotH + XLabelTopOffset);

            // ---- Y-axis labels (evenly spaced, top=YMax to bottom=YMin; 5
            // slots for the classic styles, 6 when the style supplies six) ----
            string[] yLabels = ParseLabels(YAxisLabels);
            int yCount = Math.Min(Math.Max(yLabels.Length, 5), 6);
            for (int i = 0; i < 6; i++)
            {
                if (i < yCount)
                {
                    double frac = (double)i / (yCount - 1);
                    double yPix = PadTop + frac * plotH - 8; // 8 ≈ half line-height
                    SetValue(YLabelYKeys[i], yPix);
                    SetValue(YAxisLabelKeys[i], i < yLabels.Length ? yLabels[i] : string.Empty);
                }
                else
                {
                    SetValue(YLabelYKeys[i], -10000.0);
                    SetValue(YAxisLabelKeys[i], string.Empty);
                }
            }
            SetValue(YLabelCanvasLeftKey, 6.0); // matches existing left padding of 6
        }

        /// <summary>
        /// Position the live indicator (see <see cref="LiveX"/>) exactly ON
        /// the already-built spline: map the data-space X to a pixel X, find
        /// which segment contains it, then invert that segment's Bezier X(t)
        /// via bisection (same approach as
        /// MBoosterCurveMath.EvaluateCurveArbitraryX) to read off both the
        /// pixel X and Y at that point — i.e. the dot always sits ON the
        /// curve as currently configured, not just sliding horizontally.
        /// </summary>
        private void UpdateLiveMarker((Point p1, Point c1, Point c2, Point p2)[] segments, Point[] nodePts, double plotW, double axisBottomY)
        {
            double liveX = LiveX;
            bool placed = false;

            if (!double.IsNaN(liveX) && segments.Length > 0)
            {
                bool haveTarget;
                double targetPixelX = 0;

                if (AllowHorizontalDrag && nodePts.Length > 0)
                {
                    // Nodes are user-draggable in X (see ApplyDrag) — the
                    // fixed XAxisLabels/XLabelFractions correspondence below
                    // only matches the DEFAULT (undragged) breakpoints, so
                    // once the user configures a node's X, that mapping no
                    // longer reflects the actual plotted curve. Map liveX to
                    // a pixel X from the node's OWN current (dataX, pixelX)
                    // pairs instead — both axes are affine in a node's own
                    // fraction, so linear interpolation between two known
                    // node pairs reproduces the true mapping exactly whether
                    // or not it's been dragged from its default.
                    int n = Math.Min(nodePts.Length, 6);
                    var dataXs = new double[n];
                    for (int i = 0; i < n; i++) dataXs[i] = NodeDataX(i, nodePts.Length);
                    // A curve with a top-right end point (AnchorAtTopRight —
                    // Pedal Feel) runs PAST its last draggable node to a fixed
                    // point at data X=100, so that point is one more (dataX,
                    // pixelX) pair here. Without it the marker clamps to the
                    // last node's X — on the default breakpoints ~86% — and
                    // sticks one point short of full travel however hard the
                    // pedal is pressed. Curves without it still stop at their
                    // last node, which IS their end.
                    bool endAnchor = AnchorAtTopRight;
                    int pairs = endAnchor ? n + 1 : n;
                    double DataXAt(int i) => i < n ? dataXs[i] : 100.0;
                    double PixelXAt(int i) => i < n ? nodePts[i].X : PadLeft + 0.98 * plotW;

                    double clampedX = Math.Max(0, Math.Min(DataXAt(pairs - 1), liveX));
                    double x0 = 0, px0 = PadLeft, x1 = DataXAt(0), px1 = PixelXAt(0);
                    for (int i = 0; i < pairs - 1; i++)
                    {
                        if (clampedX >= DataXAt(i) && clampedX <= DataXAt(i + 1))
                        {
                            x0 = DataXAt(i); px0 = PixelXAt(i);
                            x1 = DataXAt(i + 1); px1 = PixelXAt(i + 1);
                            break;
                        }
                    }
                    targetPixelX = x1 > x0 ? px0 + (clampedX - x0) / (x1 - x0) * (px1 - px0) : px0;
                    haveTarget = true;
                }
                else
                {
                    double[] fracs = ParseFractions(XLabelFractions, new[] { 0.0, 0.2, 0.4, 0.6, 0.8, 1.0 });
                    string[] rawLabels = ParseLabels(XAxisLabels);
                    int n = Math.Min(fracs.Length, rawLabels.Length);
                    var values = new double[n];
                    bool parsedOk = n >= 2;
                    for (int i = 0; parsedOk && i < n; i++)
                        parsedOk = double.TryParse(rawLabels[i], NumberStyles.Float, CultureInfo.InvariantCulture, out values[i]);

                    if (parsedOk)
                    {
                        double clampedX = Math.Max(values[0], Math.Min(values[n - 1], liveX));
                        int lo = 0;
                        for (int i = 0; i < n - 1; i++)
                        {
                            if (clampedX >= values[i] && clampedX <= values[i + 1]) { lo = i; break; }
                        }
                        double t0 = values[lo], t1 = values[lo + 1];
                        double f0 = fracs[lo], f1 = fracs[lo + 1];
                        double frac = t1 > t0 ? f0 + (clampedX - t0) / (t1 - t0) * (f1 - f0) : f0;
                        targetPixelX = PadLeft + Math.Max(0, Math.Min(1, frac)) * plotW;
                    }
                    haveTarget = parsedOk;
                }

                if (haveTarget)
                {
                    int segIdx = segments.Length - 1;
                    for (int i = 0; i < segments.Length; i++)
                    {
                        if (targetPixelX <= segments[i].p2.X) { segIdx = i; break; }
                    }
                    var seg = segments[segIdx];

                    double loT = 0, hiT = 1;
                    for (int iter = 0; iter < 24; iter++)
                    {
                        double tm = (loT + hiT) / 2.0;
                        double bx = CubicBezierPoint(seg.p1.X, seg.c1.X, seg.c2.X, seg.p2.X, tm);
                        if (bx < targetPixelX) loT = tm; else hiT = tm;
                    }
                    double finalT = (loT + hiT) / 2.0;
                    double markerX = CubicBezierPoint(seg.p1.X, seg.c1.X, seg.c2.X, seg.p2.X, finalT);
                    double markerY = CubicBezierPoint(seg.p1.Y, seg.c1.Y, seg.c2.Y, seg.p2.Y, finalT);

                    SetValue(LiveMarkerVisibleKey, Visibility.Visible);
                    SetValue(LiveMarkerLeftKey, markerX - MarkerHalf);
                    SetValue(LiveMarkerTopKey, markerY - MarkerHalf);

                    var guide = new LineGeometry(new Point(markerX, axisBottomY), new Point(markerX, markerY));
                    guide.Freeze();
                    SetValue(LiveGuideLineGeometryKey, guide);
                    placed = true;
                }
            }

            if (!placed)
            {
                SetValue(LiveMarkerVisibleKey, Visibility.Collapsed);
                SetValue(LiveMarkerLeftKey, -10000.0);
                SetValue(LiveMarkerTopKey, -10000.0);
                SetValue(LiveGuideLineGeometryKey, null);
            }
        }

        // EndpointRangeMode: output holds at 0 left of the start and at the
        // end's Y right of the end — shade both full-height, each labelled
        // with its width in %. The label sits in the plot half away from its
        // own point.
        private void UpdateRangeDeadzones(Point[] nodePts, int nodeCount, double plotW, double plotH)
        {
            int last = nodeCount - 1;
            int startPct = EndpointRangeMode ? (int)Math.Round(NodeDataX(0, nodeCount)) : 0;
            int endPct = EndpointRangeMode ? (int)Math.Round(100.0 - NodeDataX(last, nodeCount)) : 0;
            double left = PadLeft, right = PadLeft + plotW;
            double top = PadTop, bottom = PadTop + plotH;

            var bands = new GeometryGroup();
            if (startPct > 0)
                bands.Children.Add(new RectangleGeometry(new Rect(new Point(left, top), new Point(nodePts[0].X, bottom))));
            if (endPct > 0)
                bands.Children.Add(new RectangleGeometry(new Rect(new Point(nodePts[last].X, top), new Point(right, bottom))));
            if (bands.Children.Count > 0) bands.Freeze();
            SetValue(RangeDeadzoneGeometryKey, bands.Children.Count > 0 ? bands : null);

            void SetLabel(int pct, double bandLeft, double bandRight, Point node,
                DependencyPropertyKey textKey, DependencyPropertyKey leftKey, DependencyPropertyKey topKey)
            {
                if (pct <= 0)
                {
                    SetValue(textKey, string.Empty);
                    SetValue(leftKey, -10000.0);
                    SetValue(topKey, -10000.0);
                    return;
                }
                double x = (bandLeft + bandRight) / 2.0 - DeadzoneLabelWidth / 2.0;
                x = Math.Max(left, Math.Min(right - DeadzoneLabelWidth, x));
                double y = node.Y > top + plotH / 2.0 ? top + plotH / 4.0 : top + plotH * 3.0 / 4.0;
                SetValue(textKey, pct.ToString(CultureInfo.InvariantCulture) + "%");
                SetValue(leftKey, x);
                SetValue(topKey, y - DeadzoneLabelHalfHeight);
            }
            SetLabel(startPct, left, nodePts[0].X, nodePts[0],
                RangeStartDeadzoneTextKey, RangeStartDeadzoneLeftKey, RangeStartDeadzoneTopKey);
            SetLabel(endPct, nodePts[last].X, right, nodePts[last],
                RangeEndDeadzoneTextKey, RangeEndDeadzoneLeftKey, RangeEndDeadzoneTopKey);
        }

        // Pedal Feel: reuse the exact spline and axis transform of the marker.
        // Unlike the yellow threshold dot, a position needs a unique crossing.
        internal double EstimateTravelPct(double kg)
        {
            double height = _markerAxisBottomY - PadTop;
            if (!SpanMode || !AnchorAtOrigin || !AnchorAtTopRight || !AllowHorizontalDrag ||
                _markerSegments == null || _markerPlotW <= 0 || height <= 0 ||
                !(SpanHigh > SpanLow) || double.IsNaN(kg) || double.IsInfinity(kg)) return double.NaN;
            if (kg < SpanLow) return 0;
            double force = Math.Min(kg, SpanHigh);
            double y = PadTop + (1 - (force - YMin) / Math.Max(1, YMax - YMin)) * height;
            var inverse = new CurveInverse(y);
            foreach (var s in _markerSegments)
                inverse.Add(s.p1.X, s.c1.X, s.c2.X, s.p2.X, s.p1.Y, s.c1.Y, s.c2.Y, s.p2.Y);
            double pct = 100 * (inverse.UniqueX - PadLeft) / (0.98 * _markerPlotW);
            if (kg > SpanHigh && pct < 100 - 1e-6) return double.NaN;
            return Math.Max(0, Math.Min(100, pct));
        }

        // Threshold dot (see ThresholdY): where the drawn curve first reaches
        // that height, leftmost when several peaks do, so editing the curve
        // moves it to wherever the line now gets there. Hidden when it never
        // does.
        private void UpdateThresholdMarker((Point p1, Point c1, Point c2, Point p2)[] segments, double axisBottomY)
        {
            bool placed = TryFirstPointReaching(ThresholdY, segments, axisBottomY - PadTop, out Point p);
            SetValue(ThresholdMarkerVisibleKey, placed ? Visibility.Visible : Visibility.Collapsed);
            SetValue(ThresholdMarkerLeftKey, placed ? p.X - MarkerHalf : -10000.0);
            SetValue(ThresholdMarkerTopKey, placed ? p.Y - MarkerHalf : -10000.0);
        }

        // First point, left to right, at or above the value — the curve's
        // start when it already begins there. Samples each segment and
        // bisects the step it crosses in: a Catmull-Rom segment's Y needn't
        // be monotonic, so one bisection over a whole segment could miss an
        // earlier crossing.
        private bool TryFirstPointReaching(double value, (Point p1, Point c1, Point c2, Point p2)[] segments, double plotH, out Point point)
        {
            point = default;
            if (double.IsNaN(value) || segments.Length == 0 || value < YMin || value > YMax) return false;
            double range = Math.Max(1, YMax - YMin);
            // Pixel Y grows downward: at or above the value is <= targetY.
            double targetY = PadTop + (1 - (value - YMin) / range) * plotH;

            const int Steps = 32;
            foreach (var seg in segments)
            {
                double prevT = 0;
                for (int i = 0; i <= Steps; i++)
                {
                    double t = (double)i / Steps;
                    if (CubicBezierPoint(seg.p1.Y, seg.c1.Y, seg.c2.Y, seg.p2.Y, t) > targetY)
                    {
                        prevT = t;
                        continue;
                    }
                    // A later segment's start is the previous one's end, which
                    // would already have matched — so this is the curve's start.
                    if (i == 0)
                    {
                        point = BezierAt(seg, 0);
                        return true;
                    }
                    double loT = prevT, hiT = t;
                    for (int iter = 0; iter < 24; iter++)
                    {
                        double tm = (loT + hiT) / 2.0;
                        if (CubicBezierPoint(seg.p1.Y, seg.c1.Y, seg.c2.Y, seg.p2.Y, tm) > targetY) loT = tm; else hiT = tm;
                    }
                    point = BezierAt(seg, hiT);
                    return true;
                }
            }
            return false;
        }

        private static Point BezierAt((Point p1, Point c1, Point c2, Point p2) seg, double t) => new Point(
            CubicBezierPoint(seg.p1.X, seg.c1.X, seg.c2.X, seg.p2.X, t),
            CubicBezierPoint(seg.p1.Y, seg.c1.Y, seg.c2.Y, seg.p2.Y, t));

        private static double CubicBezierPoint(double p0, double c1, double c2, double p1, double t)
        {
            double mt = 1 - t;
            return mt * mt * mt * p0 + 3 * mt * mt * t * c1 + 3 * mt * t * t * c2 + t * t * t * p1;
        }
    }
}
