using System.Buffers;

namespace Sandbox;

public partial class Terrain
{
	private bool _enableCollision = true;

	[Property, Category( "Physics" )]
	public bool EnableCollision
	{
		get => _enableCollision;
		set
		{
			_enableCollision = value;
			Rebuild();
		}
	}

	private PhysicsShape _shape;
	private int _shapeResolution;
	private (int Revision, float Size, float Height) _shapeSource;
	private int[] _surfaceIndices;

	/// <summary>
	/// The surface for each material slot a texel can use. Slots without a material use the terrain's surface.
	/// </summary>
	private int[] BuildSurfaceIndices()
	{
		// Texels store the base material in 5 bits
		var indices = new int[32];

		for ( int i = 0; i < indices.Length; i++ )
			indices[i] = (Storage.Materials.ElementAtOrDefault( i )?.Surface ?? Surface)?.Index ?? -1;

		return indices;
	}

	/// <summary>
	/// The collider's surfaces are baked in when it's built, so rebuild it when the materials give different ones.
	/// </summary>
	private void UpdateColliderSurfaces()
	{
		if ( !_shape.IsValid() || Storage is null )
			return;

		if ( BuildSurfaceIndices().AsSpan().SequenceEqual( _surfaceIndices ) )
			return;

		Rebuild();
	}

	internal override Transform GetTargetTransform()
	{
		var transform = WorldTransform;
		if ( Storage is null )
			return transform;

		var scale = Storage.TerrainSize / Storage.Resolution;
		var offset = new Transform( new Vector3( 0.5f, 0.5f ) * scale, Rotation.From( 0, 90, 90 ) );
		return transform.ToWorld( offset );
	}

	protected override IEnumerable<PhysicsShape> CreatePhysicsShapes( PhysicsBody targetBody, Transform local )
	{
		_shape = null;

		if ( !Enabled )
			yield break;

		if ( !EnableCollision )
			yield break;

		if ( Storage is null )
			yield break;

		var sizeScale = Storage.TerrainSize / Storage.Resolution;
		var heightScale = Storage.TerrainHeight / ushort.MaxValue;

		_surfaceIndices = BuildSurfaceIndices();

		_shapeResolution = Storage.Resolution;
		_shapeSource = CollisionSource;
		if ( Physics is { IsValid: true } baked && targetBody._body is PhysicsBody3d body )
		{
			_shape = body.AddHeightFieldShape( baked, Storage.Resolution, sizeScale, heightScale, _surfaceIndices );
			if ( _shape.IsValid() )
			{
				yield return _shape;
				yield break;
			}
		}

		// Extract base texture IDs from the compact format
		var surfaceMap = ArrayPool<byte>.Shared.Rent( Storage.ControlMap.Length );
		try
		{
			// The pool can return extra capacity; only initialized entries belong to the heightfield.
			var materials = surfaceMap.AsSpan( 0, Storage.ControlMap.Length );
			for ( int i = 0; i < materials.Length; i++ )
			{
				var material = new CompactTerrainMaterial( Storage.ControlMap[i] );

				// If marked as a hole, use 255
				if ( material.IsHole )
				{
					materials[i] = 255;
				}
				else
				{
					// Use the base texture ID
					materials[i] = material.BaseTextureId;
				}
			}

			_shape = targetBody.AddHeightFieldShape( Storage.HeightMap, materials, Storage.Resolution, Storage.Resolution, sizeScale, heightScale, _surfaceIndices.Length, _surfaceIndices );
		}
		finally
		{
			ArrayPool<byte>.Shared.Return( surfaceMap );
		}

		yield return _shape;
	}

	private unsafe void UpdateColliderHeights( int x, int y, int w, int h )
	{
		if ( !_shape.IsValid() )
			return;

		if ( _shape?._shape is not PhysicsShape3d shape3d )
			return;

		if ( !CanUpdateCollider() )
			return;

		fixed ( ushort* heights = &Storage.HeightMap[0] )
		{
			var sizeScale = Storage.TerrainSize / Storage.Resolution;
			var heightScale = Storage.TerrainHeight / ushort.MaxValue;

			shape3d.native.UpdateHeightShape( (IntPtr)heights, IntPtr.Zero, x, y, w, h, sizeScale, heightScale );
		}
	}

	internal bool CanUpdateCollider()
	{
		return Storage?.HeightMap is { } heights && Storage.Resolution == _shapeResolution && heights.Length >= (long)_shapeResolution * _shapeResolution;
	}

	private unsafe void UpdateColliderMaterials( int x, int y, int w, int h )
	{
		if ( !_shape.IsValid() )
			return;

		if ( _shape?._shape is not PhysicsShape3d shape3d )
			return;

		// Extract base texture IDs from the compact format for the specified region
		var materials = new byte[w * h];

		for ( int offsetY = 0; offsetY < h; offsetY++ )
		{
			for ( int offsetX = 0; offsetX < w; offsetX++ )
			{
				int sourceIndex = (x + offsetX) + (y + offsetY) * Storage.Resolution;
				int destIndex = offsetX + offsetY * w;

				var material = new CompactTerrainMaterial( Storage.ControlMap[sourceIndex] );

				// If marked as a hole, use 255
				if ( material.IsHole )
				{
					materials[destIndex] = 255;
				}
				else
				{
					// Use the base texture ID
					materials[destIndex] = material.BaseTextureId;
				}
			}
		}

		fixed ( byte* pMaterials = materials )
		{
			var sizeScale = Storage.TerrainSize / Storage.Resolution;
			var heightScale = Storage.TerrainHeight / ushort.MaxValue;

			shape3d.native.UpdateHeightShape( IntPtr.Zero, (IntPtr)pMaterials, x, y, w, h, sizeScale, heightScale );
		}
	}
}
