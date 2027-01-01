// From Straight-Skeleton-Generator by Karel Crombecq, Briganti (MIT License, see LICENSE.txt in this folder)
// https://github.com/Briganti-Games/Straight-Skeleton-Generator, commit 2d26dc6fe1ff1f08f12305625ab54fd46e12d1ea
// Changed for Heron: double precision with tolerances to match, no Unity, internal types.  Heron uses it through ../StraightSkeleton.cs

namespace Heron.StraightSkeletons.Briganti
{
	internal enum EventType
	{
		None,
		Edge,
		Nook,
		VertexSplit,
		NotInWavefront,
	}

	internal static class EventTypeExtensions
	{
		public static bool IsBatchEvent(this EventType eventType)
		{
			return eventType == EventType.Edge || eventType == EventType.VertexSplit;
		}

		public static bool IsValid(this EventType eventType)
		{
			return eventType != EventType.None && eventType != EventType.NotInWavefront;
		}
	}


	internal struct Vertex
	{
		public double2 pos;

		public Vertex(double2 pos)
		{
			this.pos = pos;
		}

		public override string ToString()
		{
			return $"{pos}";
		}
	}
}