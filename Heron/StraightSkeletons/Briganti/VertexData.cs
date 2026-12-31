// From Straight-Skeleton-Generator by Karel Crombecq, Briganti (MIT License, see LICENSE.txt in this folder)
// https://github.com/Briganti-Games/Straight-Skeleton-Generator, commit 2d26dc6fe1ff1f08f12305625ab54fd46e12d1ea
// Changed for Heron: double precision with tolerances to match, no Unity, internal types.  Heron uses it through ../StraightSkeleton.cs

namespace Heron.StraightSkeletons.Briganti
{
	internal enum SplitPoint
	{
		PrevVertex,
		Edge,
		NextVertex,
	}

	internal struct VertexData
	{
		public double2 velocity;
		public WavefrontVertexType type;
		public double creationTime;

		public int prevVertexIndex;
		public int nextVertexIndex;

		public int prevEdgeIndex;
		public int nextEdgeIndex;

		public bool inWavefront;

		// this is set by the reflex vertex itself
		public SplitPoint splitPoint;
		public bool partOfSplitEvent;
		public double2 splitPos;
		public double splitTime;
		public int splitEdge;
		public int queueId;

		// this is set after assigning the vertex to an edge event
		//public int nextSplitReflexVertexIndex;
		

		public void UpdateConnections(int prevVertexIndex, int nextVertexIndex, int prevEdgeIndex, int nextEdgeIndex)
		{
			this.prevVertexIndex = prevVertexIndex;
			this.nextVertexIndex = nextVertexIndex;
			this.prevEdgeIndex = prevEdgeIndex;
			this.nextEdgeIndex = nextEdgeIndex;
			this.inWavefront = true;
		}

		public override string ToString()
		{
			if (!inWavefront) return "";
			if (partOfSplitEvent) return $"Split event at time {splitTime} and pos {splitPos} of edge {splitEdge}";
			return $"{type} vertex with velocity {velocity} created at {creationTime}, prev vertex {prevVertexIndex}, next vertex {nextVertexIndex}, still active {inWavefront}";
		}
	}
}
