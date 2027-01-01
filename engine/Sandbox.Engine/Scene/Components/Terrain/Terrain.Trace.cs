namespace Sandbox;

public partial class Terrain
{
	internal bool TraceHeightField( Vector3 worldStart, Vector3 worldEnd, out Vector3 position, out Vector3 normal, out float fraction )
	{
		position = default;
		normal = WorldTransform.Rotation.Up;
		fraction = 1f;

		var delta = worldEnd - worldStart;
		var distance = delta.Length;
		if ( distance <= 0f )
			return false;

		var direction = delta / distance;

		// A hit in a hole carries on from just behind it. A trace along the ground can cross many holes' cells
		float travelled = 0f;
		for ( int i = 0; i < 1024; i++ )
		{
			var ray = new Ray( worldStart + direction * travelled, direction );
			if ( !RayIntersects( ray, distance - travelled, out var local, out var localNormal, out var part ) )
				break;

			travelled += part * (distance - travelled);
			if ( CollisionMaterial( local ).IsHole )
			{
				travelled += UnitsPerTexel * 0.01f;
				if ( travelled >= distance ) break;
				continue;
			}

			position = WorldTransform.PointToWorld( local );
			normal = WorldTransform.NormalToWorld( localNormal );
			fraction = travelled / distance;
			return true;
		}

		fraction = 1f;
		return false;
	}

	/// <summary>The surface at a terrain-local position: its material's, or the terrain's where that has none.</summary>
	internal Surface SurfaceAt( Vector3 local )
	{
		var material = CollisionMaterial( local );
		return Storage?.Materials.ElementAtOrDefault( material.BaseTextureId )?.Surface ?? Surface;
	}

	// The control texel of the collision cell a terrain-local position is in. Cells run between texel centres.
	internal CompactTerrainMaterial CollisionMaterial( Vector3 local )
	{
		var storage = Storage;
		if ( storage is null || (storage.Tiles is null && storage.WholeMaps.Control is not { Length: > 0 }) )
			return default;

		var (x, y) = CollisionCell( local );
		return storage.ControlAt( x, y );
	}

	private (int X, int Y) CollisionCell( Vector3 local )
	{
		local -= MapOrigin;
		int last = Math.Max( Storage.Resolution - 2, 0 );
		return (Math.Clamp( (int)MathF.Floor( local.x / UnitsPerTexel - 0.5f ), 0, last ), Math.Clamp( (int)MathF.Floor( local.y / UnitsPerTexel - 0.5f ), 0, last ));
	}

	// Whether the collision cell at a terrain-local position is a region's
	private bool IsGround( Vector3 local )
	{
		var (x, y) = CollisionCell( local );
		return Storage.IsGround( x, y );
	}

	// The tiles of stored heights a segment crosses, nearest first, each cast against as a heightfield of its own. Those have a row of the
	// next ones' ground around them, so rounding can't lose a segment between two. The segment is in the collision's space, where y is
	// up and rows go towards -z. The fraction is of the whole segment
	static bool CastTiles( TerrainMap<ushort> heights, Vector3 start, Vector3 end, float sizeScale, float heightScale, out Vector3 position, out Vector3 normal, out float fraction )
	{
		position = default;
		normal = default;
		fraction = 1f;
		if ( !(sizeScale > 0) )
			return false;

		// In tiles across the map, cut to where there's ground
		double size = TerrainTiles.Texels * (double)sizeScale, last = (heights.Resolution - 1) / (double)TerrainTiles.Texels;
		double startX = start.x / size, startY = -start.z / size;
		double alongX = end.x / size - startX, alongY = -end.z / size - startY;
		double enter = 0, leave = 1;
		if ( !Clip( startX, alongX, last, ref enter, ref leave ) || !Clip( startY, alongY, last, ref enter, ref leave ) )
			return false;

		int count = heights.Tiles( 0 );
		int x = Math.Clamp( (int)(startX + alongX * enter), 0, count - 1 ), y = Math.Clamp( (int)(startY + alongY * enter), 0, count - 1 );

		// Where it crosses into the next tile over, either way
		double nextX = alongX == 0 ? double.PositiveInfinity : (x + (alongX > 0 ? 1 : 0) - startX) / alongX;
		double nextY = alongY == 0 ? double.PositiveInfinity : (y + (alongY > 0 ? 1 : 0) - startY) / alongY;

		while ( true )
		{
			double until = Math.Min( Math.Min( nextX, nextY ), leave );

			// How low and high it goes over this tile, and some for rounding
			double from = start.y + (end.y - start.y) * enter, to = start.y + (end.y - start.y) * until;
			double slack = 1 + Math.Abs( end.y - start.y ) * 1e-5;
			var (low, high) = heights.Range( x, y );
			double bottom = Math.Min( low * heightScale, high * heightScale ), top = Math.Max( low * heightScale, high * heightScale );

			if ( heights.IsGround( x * TerrainTiles.Texels, y * TerrainTiles.Texels ) && Math.Min( from, to ) <= top + slack && Math.Max( from, to ) >= bottom - slack )
			{
				var ground = heights.Lookup( x, y );
				var corner = new Vector3( ground.Left * sizeScale, 0, -ground.Top * sizeScale );
				if ( ground.Columns > 1 && ground.Rows > 1 && Box3dWorld.CastHeightField( start - corner, end - corner, ground.Texels, ground.Columns, ground.Rows, sizeScale, heightScale, out position, out normal, out fraction ) )
				{
					position += corner;
					return true;
				}
			}

			if ( until >= leave )
				return false;

			enter = until;
			if ( nextX < nextY )
			{
				x += Math.Sign( alongX );
				nextX += Math.Abs( 1 / alongX );
			}
			else
			{
				y += Math.Sign( alongY );
				nextY += Math.Abs( 1 / alongY );
			}

			if ( x < 0 || y < 0 || x >= count || y >= count )
				return false;
		}

		// A little past the edges, where the cast decides
		static bool Clip( double from, double along, double last, ref double enter, ref double leave )
		{
			const double past = 0.001 / TerrainTiles.Texels;
			if ( along == 0 )
				return from >= -past && from <= last + past;

			double a = (-past - from) / along, b = (last + past - from) / along;
			enter = Math.Max( enter, Math.Min( a, b ) );
			leave = Math.Min( leave, Math.Max( a, b ) );
			return enter <= leave;
		}
	}
}
