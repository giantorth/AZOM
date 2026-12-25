using System;

namespace MozaControls
{
    // Intersect a horizontal line with the editor's cubic Bezier segments.
    // Count shared nodes once. A plateau or two distinct hits has no inverse.
    internal struct CurveInverse
    {
        private const double Epsilon = 1e-8;
        private readonly double _target;
        private double? _x;

        internal CurveInverse(double target) { _target = target; _x = null; }
        internal double UniqueX => _x ?? double.NaN;

        internal void Add(double x0, double x1, double x2, double x3,
            double y0, double y1, double y2, double y3)
        {
            double target = _target;
            if (target < Math.Min(Math.Min(y0, y1), Math.Min(y2, y3)) - Epsilon ||
                target > Math.Max(Math.Max(y0, y1), Math.Max(y2, y3)) + Epsilon) return;

            // Endpoints alone miss interior extrema (including a tangent hit).
            // Split at the roots of Y'(t)/3 = a*t² + b*t + c before bisecting.
            double a = y3 - 3 * y2 + 3 * y1 - y0;
            double b = 2 * (y2 - 2 * y1 + y0);
            double c = y1 - y0;
            double discriminant = b * b - 4 * a * c;
            double start = 0;
            double? result = _x;
            if (Math.Abs(a) < Epsilon)
            {
                if (Math.Abs(b) > Epsilon) Visit(-c / b);
            }
            else if (discriminant > 0)
            {
                double middle = -b / (2 * a);
                double delta = Math.Sqrt(discriminant) / (2 * Math.Abs(a));
                Visit(middle - delta);
                Visit(middle + delta);
            }
            Visit(1);
            _x = result;

            void Visit(double end)
            {
                if (end <= start || end > 1) return;
                double lo = start, hi = end;
                start = end;
                double left = Cubic(y0, y1, y2, y3, lo) - target;
                double right = Cubic(y0, y1, y2, y3, hi) - target;
                double t;
                if (Math.Abs(left) <= Epsilon && Math.Abs(right) <= Epsilon)
                {
                    result = double.NaN;
                    return;
                }
                if (Math.Abs(left) <= Epsilon) t = lo;
                else if (Math.Abs(right) <= Epsilon) t = hi;
                else
                {
                    if ((left < 0) == (right < 0)) return;
                    for (int i = 0; i < 36; i++)
                    {
                        double mid = (lo + hi) / 2;
                        if ((Cubic(y0, y1, y2, y3, mid) < target) == (left < 0)) lo = mid;
                        else hi = mid;
                    }
                    t = (lo + hi) / 2;
                }
                double x = Cubic(x0, x1, x2, x3, t);
                result = !result.HasValue || Math.Abs(result.Value - x) <= Epsilon ? x : double.NaN;
            }
        }

        private static double Cubic(double p, double q, double r, double s, double t)
        {
            double u = 1 - t;
            return u * u * u * p + 3 * u * t * (u * q + t * r) + t * t * t * s;
        }
    }
}
