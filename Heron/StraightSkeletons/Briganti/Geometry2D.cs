// From Straight-Skeleton-Generator by Karel Crombecq, Briganti (MIT License, see LICENSE.txt in this folder)
// https://github.com/Briganti-Games/Straight-Skeleton-Generator, commit 2d26dc6fe1ff1f08f12305625ab54fd46e12d1ea
// Changed for Heron: double precision with tolerances to match, no Unity, internal types.  Heron uses it through ../StraightSkeleton.cs

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace Heron.StraightSkeletons.Briganti
{
	internal class Geometry2D
	{
		public const double EPS_LOWPRECISION = 0.0001d;
		public const double EPS = 0.000001d;
		public const double EPS_HIGHPRECISION = 0.00000001d;
		public static double EPSSQ => EPS * EPS;
		public static double EPSSQ_LOWPRECISION => EPS_LOWPRECISION * EPS_LOWPRECISION;

		public static bool GetLineIntersection(double2 p0, double2 p1, double2 q0, double2 q1, out double t0, out double t1)
		{
			// http://stackoverflow.com/questions/563198/how-do-you-detect-where-two-line-segments-intersect

			// calculate the direction vectors
			double2 r = p1 - p0;
			double2 s = q1 - q0;

			// calculate the 2D cross product between the dir vectors
			double dirCross = Cross2D(r, s);

			// no intersection - they are colinear or parallel
			if (math.abs(dirCross) < math.EPSILON)
			{
				t0 = double.PositiveInfinity;
				t1 = double.PositiveInfinity;
				return false;
			}

			// calculate the u-value
			t0 = Cross2D(q0 - p0, s) / dirCross;
			t1 = Cross2D(q0 - p0, r) / dirCross;
			return true;
		}


		public static bool IsParallelLines(double2 p0, double2 p1, double2 q0, double2 q1)
		{
			// http://stackoverflow.com/questions/563198/how-do-you-detect-where-two-line-segments-intersect

			// calculate the direction vectors
			double2 r = p1 - p0;
			double2 s = q1 - q0;

			// calculate the 2D cross product between the dir vectors
			double dirCross = Cross2D(r, s);

			// no intersection - they are colinear or parallel
			if (math.abs(dirCross) < EPS)
			{
				return true;
			}

			return false;
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static double Cross2D(double2 v, double2 w)
		{
			return v.x * w.y - v.y * w.x;
		}


		// returns t0 for the line p0 -> p1
		public static bool GetLineSegmentIntersection(double2 p0, double2 p1, double2 q0, double2 q1, ref double t0, ref double t1)
		{
			GetLineIntersection(p0, p1, q0, q1, out t0, out t1);
			if (t0 < 0.0d || t0 > 1.0d || t1 < 0.0d || t1 > 1.0d) return false;
			return true;
		}

		public static bool IsCounterClockwise2D(IList<double2> points)
		{
			// https://www.element84.com/blog/determining-the-winding-of-a-polygon-given-as-a-set-of-ordered-points
			// https://stackoverflow.com/questions/1165647/how-to-determine-if-a-list-of-polygon-points-are-in-clockwise-order
			double sum = 0.0d;
			for (int i = 0; i < points.Count; ++i)
			{
				sum += (points[(i + 1) % points.Count].x - points[i].x) * (points[(i + 1) % points.Count].y + points[i].y);
			}

			return sum < 0;
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static double Det(double2 prev, double2 curr, double2 next)
		{
			double2 a = prev;
			double2 b = curr;
			double2 c = next;
			return (b.x - a.x) * (c.y - b.y) - (c.x - b.x) * (b.y - a.y);
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static bool IsRelfexVertex(double2 prev, double2 curr, double2 next)
		{
			return Det(prev, curr, next) >= -Geometry2D.EPS;
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static double2 Rotate90Degrees(double2 v)
		{
			return new double2(-v.y, v.x);
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static double2 RotateMinus90Degrees(double2 v)
		{
			return new double2(v.y, -v.x);
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static double2 Rotate90Degrees(double2 v, bool positiveDirection)
		{
			if (positiveDirection)
			{
				return new double2(-v.y, v.x);
			}
			else
			{
				return new double2(v.y, -v.x);
			}
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static double2 Rotate90DegreesClockwise(double2 v) => RotateMinus90Degrees(v);

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static double2 Rotate90DegreesCounterClockwise(double2 v) => Rotate90Degrees(v);





		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static double GetAngle(double2 v)
		{
			return math.atan2(v.y, v.x);
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static double Angle(double2 from, double2 to)
		{
			// sqrt(a) * sqrt(b) = sqrt(a * b) -- valid for real numbers
			double denominator = (double)math.sqrt(math.lengthsq(from) * math.lengthsq(to));
			if (denominator < EPS)
				return 0d;

			double dot = math.clamp(math.dot(from, to) / denominator, -1d, 1d);
			return (double)Math.Acos(dot);
		}

		// Returns the signed angle in degrees between /from/ and /to/. Always returns the smallest possible angle
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static double SignedAngle(double2 from, double2 to)
		{
			double unsigned_angle = Angle(from, to);
			double sign = from.x * to.y - from.y * to.x >= 0 ? 1 : -1;
			return unsigned_angle * sign;
		}

		// project a point on a line
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static double2 ProjectPointOnLine(double2 p1, double2 p2, double2 p, out double t)
		{
			// http://paulbourke.net/geometry/pointline/

			double2 p3 = p;
			double u = ((p3.x - p1.x) * (p2.x - p1.x) + (p3.y - p1.y) * (p2.y - p1.y)) / math.lengthsq(p2 - p1);
			double2 proj = new(p1.x + u * (p2.x - p1.x), p1.y + u * (p2.y - p1.y));
			t = u;
			return proj;
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static double2 Rotate(double2 v, double angle)
		{
			double x = v.x;
			double y = v.y;
			double sin = math.sin(angle);
			double cos = math.cos(angle);
			return new double2(x * cos - y * sin, x * sin + y * cos);
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static int CompareTo(double2 v1, double2 v2)
		{
			// arbitrary ordening to make sure that 2 semi-identical points end up next to each other after sorting
			if (math.abs(v1.x - v2.x) < EPS) {
				if (math.abs(v1.y - v2.y) < EPS)
				{
					return 0;
				}
				else return v1.y.CompareTo(v2.y);
			}
			else return v1.x.CompareTo(v2.x);
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static int CompareToLowPrecision(double2 v1, double2 v2)
		{
			// arbitrary ordening to make sure that 2 semi-identical points end up next to each other after sorting
			if (math.abs(v1.x - v2.x) < EPS_LOWPRECISION)
			{
				if (math.abs(v1.y - v2.y) < EPS_LOWPRECISION)
				{
					return 0;
				}
				else return v1.y.CompareTo(v2.y);
			}
			else return v1.x.CompareTo(v2.x);
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static bool IsToRightOfLine(double2 p1, double2 p2, double2 p)
		{
			double2 a = p1;
			double2 b = p2;
			double2 c = p;
			bool inNormalDir = ((b.x - a.x) * (c.y - a.y) - (b.y - a.y) * (c.x - a.x)) <= Geometry2D.EPS;
			return inNormalDir;
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public static bool IsStrictlyToRightOfLine(double2 p1, double2 p2, double2 p)
		{
			double2 a = p1;
			double2 b = p2;
			double2 c = p;
			bool inNormalDir = ((b.x - a.x) * (c.y - a.y) - (b.y - a.y) * (c.x - a.x)) < -Geometry2D.EPS;
			return inNormalDir;
		}
	}
}