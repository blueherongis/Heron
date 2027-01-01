// From Straight-Skeleton-Generator by Karel Crombecq, Briganti (MIT License, see LICENSE.txt in this folder)
// https://github.com/Briganti-Games/Straight-Skeleton-Generator, commit 2d26dc6fe1ff1f08f12305625ab54fd46e12d1ea
// Changed for Heron: double precision with tolerances to match, no Unity, internal types.  Heron uses it through ../StraightSkeleton.cs

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;


namespace Heron.StraightSkeletons.Briganti
{
	internal interface IStraightSkeletonLogger
	{
		void Log(string message, int depth);
	}
}