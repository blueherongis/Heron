// From Straight-Skeleton-Generator by Karel Crombecq, Briganti (MIT License, see LICENSE.txt in this folder)
// https://github.com/Briganti-Games/Straight-Skeleton-Generator, commit 2d26dc6fe1ff1f08f12305625ab54fd46e12d1ea
// Changed for Heron: double precision with tolerances to match, no Unity, internal types.  Heron uses it through ../StraightSkeleton.cs

using System.Collections.Generic;

namespace Heron.StraightSkeletons.Briganti
{
	internal class PolygonWithHoles
	{
		public double2[] outerContourClockwise;
		public List<double2[]> innerContoursCounterClockwise = new List<double2[]>();

		// set everything manually
		public PolygonWithHoles()
		{
		}

		// only an outer contour
		public PolygonWithHoles(double2[] outerContourClockwise)
		{
			this.outerContourClockwise = outerContourClockwise;
		}

		// outer + inner contours
		public PolygonWithHoles(double2[] outerContourClockwise, List<double2[]> innerContoursCounterClockwise)
		{
			this.outerContourClockwise = outerContourClockwise;
			this.innerContoursCounterClockwise = innerContoursCounterClockwise;
		}
	}
}