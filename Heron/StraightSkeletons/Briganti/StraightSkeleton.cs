// From Straight-Skeleton-Generator by Karel Crombecq, Briganti (MIT License, see LICENSE.txt in this folder)
// https://github.com/Briganti-Games/Straight-Skeleton-Generator, commit 2d26dc6fe1ff1f08f12305625ab54fd46e12d1ea
// Changed for Heron: double precision with tolerances to match, no Unity, internal types.  Heron uses it through ../StraightSkeleton.cs

using System;
using System.Linq;


namespace Heron.StraightSkeletons.Briganti
{
	internal class StraightSkeleton : VertexGraph
	{
		public double[] vertexTimes { get; private set; }

		public double maxVertexTime { get; private set; } = double.MinValue;
		public double maxAllowedTime { get; private set; }

		public StraightSkeleton(int maxVertices, int maxEdges, double maxAllowedTime) : base(maxVertices, maxEdges)
		{
			this.maxAllowedTime = maxAllowedTime;
			this.vertexTimes = new double[maxVertices];
		}

		public int AddVertex(double2 pos, double time)
		{
			int vertexIndex = base.AddVertex(pos);
			vertexTimes[vertexIndex] = time;
			maxVertexTime = Math.Max(maxVertexTime, time);
			return vertexIndex;
		}

		protected override void IncreaseVertexCapacity(int nVertices)
		{
			base.IncreaseVertexCapacity(nVertices);

			int oldLength = vertexTimes.Length;

			double[] newVertexTimes = new double[nVertices];
			Array.Copy(vertexTimes, newVertexTimes, oldLength);
			vertexTimes = newVertexTimes;
		}

		
	}
}