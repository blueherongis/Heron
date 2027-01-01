// From Straight-Skeleton-Generator by Karel Crombecq, Briganti (MIT License, see LICENSE.txt in this folder)
// https://github.com/Briganti-Games/Straight-Skeleton-Generator, commit 2d26dc6fe1ff1f08f12305625ab54fd46e12d1ea
// Changed for Heron: double precision with tolerances to match, no Unity, internal types.  Heron uses it through ../StraightSkeleton.cs

using System;

namespace Heron.StraightSkeletons.Briganti
{
	internal struct Edge
	{
		public int prevVertexIndex, nextVertexIndex;


		public Edge(int prevVertexIndex, int nextVertexIndex)
		{
			this.prevVertexIndex = prevVertexIndex;
			this.nextVertexIndex = nextVertexIndex;
		}

		public int GetPoint(SplitPoint point)
		{
			if (point == SplitPoint.PrevVertex) return prevVertexIndex;
			else if (point == SplitPoint.NextVertex) return nextVertexIndex;
			else throw new ArgumentException($"Split point {point} is not allowed.");
		}

		public override string ToString()
		{
			return $"Edge from vertices {prevVertexIndex} to {nextVertexIndex}";
		}
	}
}