namespace Sandbox.AssetCompiler.Meshes;

/// <summary>
/// Orders the triangles of hair, which blends without being sorted while it's drawn, so that those further in are drawn
/// first. It takes a mesh to be on a head: what's flat fills it in, and the rest grows from the crown or the forehead.
/// </summary>
static class InsideOutOrder
{
	/// <summary>The upward part of the normal of a triangle less than 30 degrees from flat.</summary>
	const float Flat = 0.8660254f;

	public static uint[] Sort( ReadOnlySpan<uint> indices, ReadOnlySpan<Vector3> positions, bool twoSided )
	{
		var all = new uint[indices.Length * (twoSided ? 2 : 1)];
		indices.CopyTo( all );
		for ( var i = 0; i < all.Length - indices.Length; i++ ) all[indices.Length + i] = indices[i / 3 * 3 + 2 - i % 3];

		var (min, max) = (new Vector3( float.MaxValue ), new Vector3( float.MinValue ));
		foreach ( var index in all )
		{
			min = Vector3.Min( min, positions[(int)index] );
			max = Vector3.Max( max, positions[(int)index] );
		}

		var middle = (min.y + max.y) * 0.5f;
		var keys = new float[all.Length / 3];
		for ( var i = 0; i < keys.Length; i++ )
		{
			var (a, b, c) = (positions[(int)all[i * 3]], positions[(int)all[i * 3 + 1]], positions[(int)all[i * 3 + 2]]);
			var normal = Vector3.Cross( c - a, b - a ).Normal;
			var (low, high) = (Vector3.Min( a, Vector3.Min( b, c ) ), Vector3.Max( a, Vector3.Max( b, c ) ));
			if ( Math.Abs( normal.z ) > Flat ) keys[i] = high.z - max.z;
			else if ( normal.x > 0 ) keys[i] = (new Vector3( max.x, middle, max.z ) - high).LengthSquared;
			else keys[i] = (new Vector3( min.x, middle, max.z ) - low).LengthSquared;
		}

		var sorted = new uint[all.Length];
		var at = 0;
		foreach ( var triangle in Enumerable.Range( 0, keys.Length ).OrderBy( x => keys[x] ) )
		{
			all.AsSpan( triangle * 3, 3 ).CopyTo( sorted.AsSpan( at ) );
			at += 3;
		}
		return sorted;
	}
}
