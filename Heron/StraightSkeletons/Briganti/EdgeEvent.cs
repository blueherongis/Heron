// From Straight-Skeleton-Generator by Karel Crombecq, Briganti (MIT License, see LICENSE.txt in this folder)
// https://github.com/Briganti-Games/Straight-Skeleton-Generator, commit 2d26dc6fe1ff1f08f12305625ab54fd46e12d1ea
// Changed for Heron: double precision with tolerances to match, no Unity, internal types.  Heron uses it through ../StraightSkeleton.cs

namespace Heron.StraightSkeletons.Briganti
{
	internal struct EdgeEvent
	{
		public int queueId;

		public EventType eventType;
		public double eventTime;
		public double2 eventPos;
		public double2 dir;


		public void Reset()
		{
			// we never go back to being in the wavefront after being deleted from it
			if (eventType != EventType.NotInWavefront) eventType = EventType.None;
			eventTime = double.MaxValue;
		}

		public override string ToString()
		{
			if (eventType == EventType.NotInWavefront) return "";
			return $"{eventType} event at time {eventTime} and pos {eventPos}";
		}
	}
}