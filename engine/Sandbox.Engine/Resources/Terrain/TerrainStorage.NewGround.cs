using System.Threading.Tasks;

namespace Sandbox;

public partial class TerrainStorage
{
	// The texels along a side or at a corner of a region that's beside a new one
	private readonly record struct Beside( int X, int Y, TerrainRegion Region )
	{
		// How far a texel of the new region is past it, either way
		public int Over( int x, int y )
		{
			int overX = X < 0 ? x + 1 : X > 0 ? RegionSize - x : 0, overY = Y < 0 ? y + 1 : Y > 0 ? RegionSize - y : 0;
			return overX * overX + overY * overY;
		}

		// Its texel next to one of the new region's
		public T Edge<T>( TerrainRegionMap<T> map, int x, int y ) where T : unmanaged =>
			map.Edge( X < 0 ? RegionSize - 1 : X > 0 ? 0 : x, Y < 0 ? RegionSize - 1 : Y > 0 ? 0 : y );
	}

	/// <summary>
	/// Ground for a new region that carries on from what's around it: level with each side where they meet, evening out further in. It's
	/// all the material most of those have.
	/// </summary>
	private TerrainRegion NewRegion( Vector2Int position )
	{
		var around = new List<Beside>();
		for ( int y = -1; y <= 1; y++ )
			for ( int x = -1; x <= 1; x++ )
				if ( _regions.TryGetValue( position + new Vector2Int( x, y ), out var region ) ) around.Add( new( x, y, region ) );

		if ( around.Count == 0 ) return new();

		// By how far along a side, the sum of its heights before there, to average some of them. A corner has its one height all along
		var sums = around.Select( beside =>
		{
			var sum = new long[RegionSize + 1];
			for ( int i = 0; i < RegionSize; i++ ) sum[i + 1] = sum[i] + beside.Edge( beside.Region.Heights, i, i );
			return sum;
		} ).ToArray();

		var heights = new ushort[RegionSize * RegionSize];
		Parallel.For( 0, RegionSize, y =>
		{
			for ( int x = 0; x < RegionSize; x++ )
			{
				double height = 0, weights = 0;
				for ( int i = 0; i < around.Count; i++ )
				{
					var beside = around[i];
					int over = beside.Over( x, y ), reach = (int)Math.Sqrt( over ) - 1;
					int along = beside.X == 0 ? x : y;
					int from = Math.Max( along - reach, 0 ), to = Math.Min( along + reach + 1, RegionSize );
					double weight = 1.0 / over;
					height += weight * (sums[i][to] - sums[i][from]) / (to - from);
					weights += weight;
				}

				heights[y * RegionSize + x] = (ushort)Math.Round( height / weights );
			}
		} );

		var materials = new int[32];
		foreach ( var beside in around )
			for ( int i = 0; i < RegionSize; i++ ) materials[new CompactTerrainMaterial( beside.Edge( beside.Region.Control, i, i ) ).BaseTextureId]++;

		var control = new uint[RegionSize * RegionSize];
		control.AsSpan().Fill( new CompactTerrainMaterial( (byte)Array.IndexOf( materials, materials.Max() ) ).Packed );
		return new( heights, control );
	}
}
