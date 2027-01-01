// From Straight-Skeleton-Generator by Karel Crombecq, Briganti (MIT License, see LICENSE.txt in this folder)
// https://github.com/Briganti-Games/Straight-Skeleton-Generator, commit 2d26dc6fe1ff1f08f12305625ab54fd46e12d1ea
// Changed for Heron: double precision with tolerances to match, no Unity, internal types.  Heron uses it through ../StraightSkeleton.cs

using System;

namespace Heron.StraightSkeletons.Briganti
{
	internal class VertexGraph
	{
		public double2[] vertices { get; private set; }
		public int nVertices { get; private set; } = 0;
		public int maxVertices { get; private set; }

		public Edge[] edges { get; private set; }
		public int nEdges { get; private set; } = 0;
		public int maxEdges { get; private set; }


		public VertexGraph()
		{
			// we initialize later
		}

		public VertexGraph(int maxVertices, int maxEdges)
		{
			Initialize(maxVertices, maxEdges);
		}

		protected void Initialize(int maxVertices, int maxEdges)
		{
			this.maxVertices = maxVertices;
			this.maxEdges = maxEdges;

			// this can be improved and the upper limit can be calculated EXACTLY - see the lemmas in Stefan Huber's PhD
			vertices = new double2[maxVertices];
			edges = new Edge[maxEdges];
		}

		public int AddVertex(double2 pos)
		{
			if (nVertices == maxVertices) IncreaseVertexCapacity(maxVertices * 2);

			// we need to calculate the convex/reflex state later when the adjacent edges are known!!
			vertices[nVertices++] = pos;
			return nVertices - 1;
		}

		public int AddEdge(int prevVertexIndex, int nextVertexIndex)
		{
			return AddEdge(new Edge(prevVertexIndex, nextVertexIndex));
		}

		public int AddEdge(Edge edge)
		{
			if (nEdges == maxEdges) IncreaseEdgeCapacity(maxEdges * 2);

			edges[nEdges++] = edge;
			return nEdges - 1;
		}

		protected virtual void IncreaseVertexCapacity(int nVertices)
		{
			int oldMaxVertices = maxVertices;
			maxVertices = nVertices;
			double2[] newVertices = new double2[maxVertices];
			Array.Copy(vertices, newVertices, oldMaxVertices);
			vertices = newVertices;
		}

		protected virtual void IncreaseEdgeCapacity(int nEdges)
		{
			int oldMaxEdges = maxEdges;
			maxEdges = nEdges;
			Edge[] newEdges = new Edge[maxEdges];
			Array.Copy(edges, newEdges, oldMaxEdges);
			edges = newEdges;
		}
	}
}