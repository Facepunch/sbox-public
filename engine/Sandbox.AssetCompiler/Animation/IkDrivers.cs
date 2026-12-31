using System.Numerics;

namespace Sandbox.AssetCompiler.Animation;

/// <summary>
/// Animates the bones that tell the engine about IK chains. They aren't anywhere: across is how far the chain's end is from
/// where it's locked next, and up is how much it's locked.
/// </summary>
static class IkDrivers
{
	/// <param name="moves">The movement that was taken out of the clip, which the chain's end still goes along with.</param>
	public static void Write( ModelClipBuild clip, ModelAnimation model, IReadOnlyList<MotionSegment> moves )
	{
		var chains = model.IkChains.Where( x => !string.IsNullOrEmpty( x.DriverBone ) ).ToArray();
		if ( chains.Length == 0 ) return;

		foreach ( var item in clip.Clip.IkLocks )
		{
			if ( !chains.Any( x => x.Name.Equals( item.Chain, StringComparison.OrdinalIgnoreCase ) ) ) clip.Warning( $"There's no IK chain called \"{item.Chain}\" to lock" );
		}
		foreach ( var chain in chains )
		{
			var driver = model.Skeleton.Find( chain.DriverBone );
			var end = model.Skeleton.Find( chain.EndBone );
			if ( driver < 0 || end < 0 )
			{
				if ( driver >= 0 ) clip.Warning( $"The end of the IK chain \"{chain.Name}\", \"{chain.EndBone}\", isn't in the model" );
				continue;
			}
			Write( clip, clip.Clip.IkLocks.Where( x => x.Chain.Equals( chain.Name, StringComparison.OrdinalIgnoreCase ) ), driver, end, moves );
		}
	}

	static void Write( ModelClipBuild clip, IEnumerable<ModelIkLock> given, int driver, int end, IReadOnlyList<MotionSegment> moves )
	{
		var tracks = clip.Tracks;
		var count = tracks.FrameCount;
		var last = count - 1;
		int Inside( int frame ) => Math.Clamp( frame, 0, last );
		var locks = given.Where( x => x.EndFrame >= 0 && x.StartFrame <= last )
			.Select( x => (Start: Inside( x.StartFrame ), Tail: Inside( x.TailFrame ), End: Inside( x.EndFrame )) ).OrderBy( x => x.Start ).ToArray();

		// Where the end is on the ground, with the character moving. Past the end of the clip is the next time around
		Vector3 PlaceAt( int frame )
		{
			var place = tracks.WorldAt( end, frame % count ).Position;
			if ( moves.Count == 0 || last == 0 ) return place;
			return place + MotionExtractor.At( moves, frame % last ).Position + moves[^1].Position * (frame / last);
		}

		var next = locks.Length > 0 ? locks[0].Start : 0;
		void Set( int frame, float locked )
		{
			var move = PlaceAt( next ) - PlaceAt( frame );
			tracks.Bones[driver][frame] = new( new( move.x, move.y, locked ), Quaternion.Identity );
		}

		var at = 0;
		for ( var i = 0; i < locks.Length; i++ )
		{
			var (start, tail, stop) = locks[i];
			if ( count == 1 )
			{
				Set( 0, 1 );
				at = 1;
				break;
			}

			for ( ; at < start; at++ ) Set( at, 0 );
			for ( ; at < tail; at++ )
			{
				next = i + 1 < locks.Length ? locks[i + 1].Start : clip.Clip.IsLooping ? locks[0].Start + count : last;
				Set( at, 1 );
			}
			for ( ; at < stop; at++ ) Set( at, 1 - (at - tail) / (float)(stop - tail) );
		}

		// After the last lock, until the clip starts again
		var locked = 0f;
		next = last;
		if ( clip.Clip.IsLooping && locks.Length > 0 && at < count )
		{
			// One that goes on past the end is the same as the one at the start, so what's next is the one after
			var first = locks.Length >= 2 && locks[^1].End == last && locks[0].Start == 0 ? locks[1].Start : locks[0].Start;
			next = first + count;
			locked = first == 0 ? 1 : 0;
		}
		for ( ; at < count; at++ ) Set( at, locked );
	}
}
