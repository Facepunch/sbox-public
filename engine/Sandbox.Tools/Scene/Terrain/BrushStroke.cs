using System;

namespace Editor.TerrainEditor;

/// <summary>
/// Where a brush lands along a stroke. It dabs sixty times a second however fast the editor draws, whether it moves or is
/// held still, and closer together where the cursor moves so fast that would leave gaps.
/// </summary>
public sealed class BrushStroke
{
	/// <summary>Dabs a second.</summary>
	public const float Rate = 60;

	/// <summary>The most dabs one frame makes. A stroke faster than this covers has gaps.</summary>
	public const int MaxDabs = 32;

	Vector3 _last;
	double _time;

	/// <summary>Start a stroke, with its first dab.</summary>
	public void Begin( Vector3 position, List<Vector3> dabs )
	{
		_last = position;
		_time = 0;
		dabs.Add( position );
	}

	/// <summary>
	/// Move the stroke on by a frame, adding the dabs it makes. <paramref name="spacing"/> is the furthest apart they may land.
	/// </summary>
	public void Move( Vector3 position, float delta, float spacing, List<Vector3> dabs )
	{
		// A long frame is a hitch, not time the brush was held
		_time += Math.Clamp( delta, 0, 0.1f );
		int count = (int)(_time * Rate + 1e-4);
		_time = Math.Max( 0, _time - count / (double)Rate );

		count = Math.Max( count, (int)Math.Min( _last.Distance( position ) / Math.Max( spacing, 0.001f ), MaxDabs ) );
		if ( count == 0 ) return;

		for ( int i = 1; i <= count; i++ ) dabs.Add( Vector3.Lerp( _last, position, (float)i / count ) );
		_last = position;
	}
}
