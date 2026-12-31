using System.Collections.Generic;

namespace Azom.UI.DjsonImport
{
    /// <summary>Element kinds the converter can emit. One per mzdash <c>type</c>
    /// observed in ground truth (<c>~/dashes</c>); nothing else renders on the wheel.</summary>
    public enum IrKind
    {
        Screen,
        Layer,
        Rectangle,
        Ellipse,
        Text,
        Image,
        LinearGauge,
        CircularGauge,
        /// <summary>The wheel's own track map, drawn from the plugin's track data.</summary>
        Map,
        /// <summary>The wheel's own radar.</summary>
        Radar,
    }

    /// <summary>A fill: solid <c>#AARRGGBB</c>, or a linear gradient.
    /// SimHub and mzdash use the SAME channel order, so hex strings copy through
    /// verbatim — there is no byte swap (verified against every ground-truth root
    /// node: <c>#00000000</c> is transparent, <c>#FF000000</c> opaque black).</summary>
    public sealed class IrColor
    {
        public string Hex { get; set; } = "#00000000";
        public bool IsGradient { get; set; }
        public List<IrGradientStop> Stops { get; } = new List<IrGradientStop>();

        public static IrColor Solid(string hex) => new IrColor { Hex = hex };
        public static IrColor Transparent() => new IrColor { Hex = "#00000000" };
    }

    public sealed class IrGradientStop
    {
        public string Hex { get; set; } = "#FF000000";
        /// <summary>0..1 along the gradient axis.</summary>
        public double Position { get; set; }
    }

    /// <summary>Per-side border widths + per-corner radii. mzdash models these
    /// natively (<c>borderStyle.bordersTop</c> …, <c>radiusTopLeft</c> …), so
    /// SimHub's <c>BorderStyle</c> maps across 1:1 with no approximation.</summary>
    public sealed class IrBorder
    {
        public IrColor Color { get; set; } = IrColor.Transparent();
        public double Top { get; set; }
        public double Bottom { get; set; }
        public double Left { get; set; }
        public double Right { get; set; }
        public double RadiusTopLeft { get; set; }
        public double RadiusTopRight { get; set; }
        public double RadiusBottomLeft { get; set; }
        public double RadiusBottomRight { get; set; }

        public bool IsUniformWidth => Top == Bottom && Bottom == Left && Left == Right;
        public bool IsUniformRadius => RadiusTopLeft == RadiusTopRight
            && RadiusTopRight == RadiusBottomLeft && RadiusBottomLeft == RadiusBottomRight;
    }

    /// <summary>Opacity/rotation/blur/blink/shadow. All native in mzdash's
    /// <c>effect</c> block — SimHub's ShadowDepth/ShadowBlur/ShadowColor and the
    /// BuiltIn gear-blink settings land here rather than being dropped.</summary>
    public sealed class IrEffect
    {
        /// <summary>0..100, matching mzdash. SimHub's 0..1 opacity is scaled on import.</summary>
        public double Opacity { get; set; } = 100;
        public double Rotation { get; set; }
        public double BlurRadius { get; set; }
        public bool BlinkEnabled { get; set; }
        public double BlinkDelay { get; set; } = 250;
        public double ShadowBlur { get; set; }
        public double ShadowDepth { get; set; }
        public double ShadowDirection { get; set; }
        public IrColor ShadowColor { get; set; } = IrColor.Transparent();
    }

    public sealed class IrText
    {
        public string Text { get; set; } = "";
        public string FontFamily { get; set; } = "Lato";
        public double FontSize { get; set; } = 20;
        public int FontWeight { get; set; } = 400;
        public IrColor Color { get; set; } = IrColor.Solid("#FFFFFFFF");
        /// <summary>mzdash spelling: AlignLeft / AlignCenter / AlignRight.</summary>
        public string HorizontalAlignment { get; set; } = "AlignLeft";
        /// <summary>mzdash spelling: AlignTop / AlignCenter / AlignBottom.</summary>
        public string VerticalAlignment { get; set; } = "AlignCenter";
        public double PaddingTop { get; set; }
        public double PaddingBottom { get; set; }
        public double PaddingLeft { get; set; }
        public double PaddingRight { get; set; }
        public bool WrapText { get; set; }
        /// <summary>Shrink already applied to <see cref="FontSize"/> for a wheel font wider
        /// than the source's; a bound font size needs the same.</summary>
        public double WidthCorrection { get; set; } = 1;
    }

    /// <summary>Linear and circular gauge geometry. <c>CircularGauge.qml</c> is a
    /// native mzdash widget (26 instances in ground truth), so SimHub's
    /// CircularGaugeItem/DialGaugeItem need no pre-rendered image.</summary>
    public sealed class IrGauge
    {
        public double Minimum { get; set; }
        public double Maximum { get; set; } = 100;
        public double Value { get; set; }
        public IrColor GaugeColor { get; set; } = IrColor.Solid("#FFFFFFFF");
        public IrColor BackgroundColor { get; set; } = IrColor.Transparent();

        // LinearGauge
        public bool Vertical { get; set; }
        /// <summary><c>MD5/…</c> paths for the gauge's fill and backdrop images, or empty.</summary>
        public string GaugeImage { get; set; } = "";
        public string BackgroundImage { get; set; } = "";
        /// <summary>mzdash spelling: AlignLeft / AlignRight / AlignTop / AlignBottom.</summary>
        public string Alignment { get; set; } = "AlignLeft";

        // CircularGauge
        public double StartAngle { get; set; } = 300;
        public double SweepAngle { get; set; } = 360;
        public double StrokeThickness { get; set; } = 4.5;
    }

    /// <summary>What the wheel's track map takes over from the source's.</summary>
    public sealed class IrMap
    {
        public IrColor TrackColor { get; set; } = IrColor.Solid("#FFFFFFFF");
        public IrColor AlternateColor { get; set; } = IrColor.Solid("#FFFFFFFF");
        public IrColor BorderColor { get; set; } = IrColor.Transparent();
        public double TrackWidth { get; set; } = 5;
        public double BorderWidth { get; set; }
        public bool StartLine { get; set; } = true;
        public IrColor StartLineColor { get; set; } = IrColor.Solid("#FFFFFFFF");
        public IrMapDots Player { get; set; } = new IrMapDots();
        public IrMapDots Opponents { get; set; } = new IrMapDots();
    }

    public sealed class IrMapDots
    {
        public IrColor Color { get; set; } = IrColor.Solid("#FFFFFFFF");
        public IrColor BorderColor { get; set; } = IrColor.Solid("#FF000000");
        public IrColor LabelColor { get; set; } = IrColor.Solid("#FF000000");
        public double Radius { get; set; } = 10;
        public double FontSize { get; set; } = 14;
    }

    /// <summary>One entry in an mzdash node's <c>binding</c> map.
    /// <see cref="Target"/> is the dotted path into the node's own property blocks
    /// (<c>text.text</c>, <c>general.visible</c>, <c>linearGauge.value</c>, …).
    /// The wire form is always a 2-element <c>methods</c> chain, the second step
    /// formatting the first's output as <c>_result</c>.</summary>
    public sealed class IrBinding
    {
        public string Target { get; set; } = "";
        /// <summary>methods[0] — JavaScript evaluated on the wheel.</summary>
        public string Expression { get; set; } = "";
        /// <summary>methods[1] — a JS expression over <c>_result</c>. <c>"_result"</c>
        /// is the identity and the most common value in ground truth.</summary>
        public string Format { get; set; } = "_result";

        /// <summary>Linear map from source-canvas units to wheel units, for a bound
        /// position or size: the emitted value is <c>Expression * Scale + Offset</c>.</summary>
        public double Scale { get; set; } = 1;
        public double Offset { get; set; }

        /// <summary>Puts the value as it is now into the element, for a binding that can't be
        /// carried to the screen.</summary>
        public System.Action<IrNode, IrBinding>? Settle { get; set; }
    }

    /// <summary>A condition for showing something: JavaScript the wheel evaluates, or a
    /// formula SimHub does.</summary>
    public sealed class IrCondition
    {
        public string Js { get; set; } = "";
        public PlacedFormula? Formula { get; set; }
        /// <summary>False when it isn't met now and belongs to one of several things at the same
        /// place, so the design-time look leaves this one out.</summary>
        public bool ShownAtRest { get; set; } = true;
        /// <summary>The live properties the formula read.</summary>
        public IReadOnlyCollection<string> Reads { get; set; } = System.Array.Empty<string>();
    }

    /// <summary>Format-neutral element tree. The djson reader fills it, the canvas
    /// fitter transforms it in place, and the mzdash writer serialises it — so
    /// neither end needs to know about the other's schema.</summary>
    public sealed class IrNode
    {
        public IrKind Kind { get; set; }
        public string Name { get; set; } = "";

        public double X { get; set; }
        public double Y { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }
        public bool Visible { get; set; } = true;
        public bool Locked { get; set; }

        public IrColor Background { get; set; } = IrColor.Transparent();
        public IrColor BorderColor { get; set; } = IrColor.Transparent();
        public double BorderWidth { get; set; }
        public double BorderRadius { get; set; }
        public IrBorder Border { get; set; } = new IrBorder();
        public IrEffect Effect { get; set; } = new IrEffect();

        /// <summary>Set when <see cref="Kind"/> is <see cref="IrKind.Text"/>.</summary>
        public IrText? Text { get; set; }
        /// <summary>Set when <see cref="Kind"/> is <see cref="IrKind.Map"/>.</summary>
        public IrMap? Map { get; set; }
        /// <summary>Set for Linear/Circular gauge kinds.</summary>
        public IrGauge? Gauge { get; set; }
        /// <summary>Set when <see cref="Kind"/> is <see cref="IrKind.Image"/>:
        /// the mzdash-relative <c>MD5/&lt;md5&gt;.&lt;ext&gt;</c> path.</summary>
        public string? ImageSrc { get; set; }

        public List<IrBinding> Bindings { get; } = new List<IrBinding>();
        /// <summary>What has to be true for this and everything in it to show, on top of
        /// <see cref="Visible"/>. <see cref="IrFlattener"/> turns them into bindings.</summary>
        public List<IrCondition> Conditions { get; } = new List<IrCondition>();
        /// <summary>For a screen: shown while driving.</summary>
        public bool InGame { get; set; }
        public List<IrNode> Children { get; } = new List<IrNode>();
    }

    /// <summary>A converted dashboard: the screens, plus the image resources the
    /// element tree references.</summary>
    public sealed class IrDashboard
    {
        public string Name { get; set; } = "";
        public List<IrNode> Screens { get; } = new List<IrNode>();

        /// <summary>Index of the page the wheel should open on. SimHub marks its screens
        /// as in-game / idle / pit; the in-game one is what a driver expects to see, and
        /// it is often not the first in the file.</summary>
        public int DefaultScreen { get; set; }
        /// <summary>mzdash <c>imageResources</c> — <c>MD5/&lt;md5&gt;.&lt;ext&gt;</c> paths.</summary>
        public List<string> ImageResources { get; } = new List<string>();
    }
}
