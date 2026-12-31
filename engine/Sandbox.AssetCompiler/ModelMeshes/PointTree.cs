namespace Sandbox.AssetCompiler.ModelMeshes;

/// <summary>Finds which points are nearest to a place, by halving them along one axis after another.</summary>
sealed class PointTree
{
	const int LeafSize = 8;

	readonly Vector3[] points;

	/// <summary>
	/// The points of the whole tree. The middle one of any range splits it: those before it are lower along the range's axis.
	/// </summary>
	readonly int[] order;

	readonly byte[] axes;

	/// <param name="points">Where they are.</param>
	/// <param name="used">The ones to look through.</param>
	public PointTree( Vector3[] points, int[] used )
	{
		(this.points, order, axes) = (points, used, new byte[used.Length]);
		Split( 0, used.Length );
	}

	void Split( int start, int end )
	{
		if ( end - start <= LeafSize ) return;

		var (min, max) = (new Vector3( float.MaxValue ), new Vector3( float.MinValue ));
		foreach ( var point in order.AsSpan( start..end ) ) (min, max) = (Vector3.Min( min, points[point] ), Vector3.Max( max, points[point] ));
		var size = max - min;
		var axis = size.x >= size.y && size.x >= size.z ? 0 : size.y >= size.z ? 1 : 2;

		var keys = new float[end - start];
		for ( var i = 0; i < keys.Length; i++ ) keys[i] = points[order[start + i]][axis];
		keys.AsSpan().Sort( order.AsSpan( start..end ) );

		var middle = (start + end) / 2;
		axes[middle] = (byte)axis;
		if ( end - start > 10000 )
		{
			Parallel.Invoke( () => Split( start, middle ), () => Split( middle + 1, end ) );
			return;
		}
		Split( start, middle );
		Split( middle + 1, end );
	}

	/// <summary>Finds the nearest point, with any others exactly as near.</summary>
	public void FindNearest( Vector3 place, List<int> found )
	{
		found.Clear();
		var best = float.MaxValue;
		Search( 0, order.Length );

		void Search( int start, int end )
		{
			if ( end - start <= LeafSize )
			{
				foreach ( var point in order.AsSpan( start..end ) ) Try( point );
				return;
			}

			var middle = (start + end) / 2;
			var away = place[axes[middle]] - points[order[middle]][axes[middle]];
			Try( order[middle] );
			if ( away < 0 ) Search( start, middle );
			else Search( middle + 1, end );
			if ( away * away > best ) return;
			if ( away < 0 ) Search( middle + 1, end );
			else Search( start, middle );
		}

		void Try( int point )
		{
			var distance = points[point].DistanceSquared( place );
			if ( distance > best ) return;
			if ( distance < best ) found.Clear();
			best = distance;
			found.Add( point );
		}
	}
}
