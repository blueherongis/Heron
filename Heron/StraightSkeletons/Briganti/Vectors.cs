// Stands in for the few parts of Unity's math library that this folder uses.  Written for Heron.

using System;

namespace Heron.StraightSkeletons.Briganti
{
    internal struct double2
    {
        public double x, y;
        public double2(double x, double y) { this.x = x; this.y = y; }
        public static double2 zero => default;
        public static double2 operator +(double2 a, double2 b) => new double2(a.x + b.x, a.y + b.y);
        public static double2 operator -(double2 a, double2 b) => new double2(a.x - b.x, a.y - b.y);
        public static double2 operator -(double2 a) => new double2(-a.x, -a.y);
        public static double2 operator *(double2 a, double b) => new double2(a.x * b, a.y * b);
        public static double2 operator *(double b, double2 a) => a * b;
        public static double2 operator /(double2 a, double b) => new double2(a.x / b, a.y / b);
        public override string ToString() => "(" + x + "," + y + ")";
    }

    internal static class math
    {
        public const double EPSILON = 1.1920929e-7;   // the same value as in Unity
        public static double abs(double a) => Math.Abs(a);
        public static double sqrt(double a) => Math.Sqrt(a);
        public static double sin(double a) => Math.Sin(a);
        public static double cos(double a) => Math.Cos(a);
        public static double atan2(double a, double b) => Math.Atan2(a, b);
        public static double clamp(double v, double min, double max) => Math.Max(min, Math.Min(max, v));
        public static int min(int a, int b) => Math.Min(a, b);
        public static double dot(double2 a, double2 b) => a.x * b.x + a.y * b.y;
        public static double lengthsq(double2 a) => dot(a, a);
        public static double length(double2 a) => Math.Sqrt(lengthsq(a));
        public static double distancesq(double2 a, double2 b) => lengthsq(a - b);
        public static double2 normalize(double2 a) => a * (1 / length(a));
    }
}
