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

	/// <summary>The job writing this collider's cooked copy (<see cref="TerrainCollisionCache.Store"/>), which reads the shape.</summary>
	private Task _collisionCacheWrite;

	/// <summary>Waits for the cooked copy's write, which reads the shape: call before changing or removing it.</summary>
	private void FinishCollisionCacheWrite()
	{
		var write = _collisionCacheWrite;
		_collisionCacheWrite = null;
		write?.Wait();
	}

	protected override void RebuildImmediately()
	{
		FinishCollisionCacheWrite();
		base.RebuildImmediately();
	}

	internal override void OnDisabledInternal()
	{
		FinishCollisionCacheWrite();
		base.OnDisabledInternal();
	}

	internal override void OnDestroyInternal()
	{
		FinishCollisionCacheWrite();
		base.OnDestroyInternal();
	}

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
		FinishCollisionCacheWrite();
		_shape = null;

		if ( !Enabled )
			yield break;

		if ( !EnableCollision )
			yield break;

		// Read once, so the shape and _shapeResolution agree with the arrays the length checks saw
		var storage = Storage;
		if ( storage is null )
			yield break;

		var resolution = storage.Resolution;
		var heightMap = storage.HeightMap;
		var controlMap = storage.ControlMap;

		var sizeScale = storage.TerrainSize / resolution;
		var heightScale = storage.TerrainHeight / ushort.MaxValue;

		_surfaceIndices = BuildSurfaceIndices();

		_shapeResolution = resolution;
		_shapeSource = CollisionSource;
		if ( Physics is { IsValid: true } baked && targetBody._body is PhysicsBody3d body )
		{
			_shape = body.AddHeightFieldShape( baked, resolution, sizeScale, heightScale, _surfaceIndices );
			if ( _shape.IsValid() )
			{
				yield return _shape;
				yield break;
			}
		}

		// Extract base texture IDs from the compact format
		var surfaceMap = ArrayPool<byte>.Shared.Rent( controlMap.Length );
		try
		{
			// The pool can return extra capacity; only initialized entries belong to the heightfield.
			var materials = surfaceMap.AsSpan( 0, controlMap.Length );
			for ( int i = 0; i < materials.Length; i++ )
			{
				var material = new CompactTerrainMaterial( controlMap[i] );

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

			// Not baked: a cooked copy from an earlier load, else build it and keep a cooked copy for the next
			var cacheKey = TerrainCollisionCache.Applies && targetBody._body is PhysicsBody3d ? TerrainCollisionCache.Key( heightMap, materials, resolution, _surfaceIndices.Length ) : null;
			if ( cacheKey is not null && TerrainCollisionCache.TryLoad( cacheKey ) is { } cooked && targetBody._body is PhysicsBody3d cookedBody )
			{
				_shape = cookedBody.AddHeightFieldShape( cooked, resolution, sizeScale, heightScale, _surfaceIndices );
			}

			if ( !_shape.IsValid() )
			{
				_shape = targetBody.AddHeightFieldShape( heightMap, materials, resolution, resolution, sizeScale, heightScale, _surfaceIndices.Length, _surfaceIndices );
				if ( cacheKey is not null && _shape?._shape is PhysicsShape3d built )
					_collisionCacheWrite = TerrainCollisionCache.Store( cacheKey, built );
			}
		}
		finally
		{
			ArrayPool<byte>.Shared.Return( surfaceMap );
		}

		// A body that can't hold a heightfield, such as a parent Rigidbody's, gives no shape
		if ( _shape.IsValid() )
			yield return _shape;
	}

	private unsafe void UpdateColliderHeights( int x, int y, int w, int h )
	{
		FinishCollisionCacheWrite();
		if ( !_shape.IsValid() )
			return;

		if ( _shape?._shape is not PhysicsShape3d shape3d )
			return;

		var storage = Storage;
		if ( ColliderHeights( storage ) is not { } heightMap )
			return;

		fixed ( ushort* heights = &heightMap[0] )
		{
			var sizeScale = storage.TerrainSize / _shapeResolution;
			var heightScale = storage.TerrainHeight / ushort.MaxValue;

			shape3d.native.UpdateHeightShape( (IntPtr)heights, IntPtr.Zero, x, y, w, h, sizeScale, heightScale );
		}
	}

	internal bool CanUpdateCollider() => ColliderHeights( Storage ) is not null;

	// Read once: the native update trusts the checked length, and a swap between reads would break it
	ushort[] ColliderHeights( TerrainStorage storage )
	{
		return storage?.HeightMap is { } heights && storage.Resolution == _shapeResolution && heights.Length >= (long)_shapeResolution * _shapeResolution ? heights : null;
	}

	private unsafe void UpdateColliderMaterials( int x, int y, int w, int h )
	{
		FinishCollisionCacheWrite();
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
