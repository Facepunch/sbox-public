using System.Runtime.InteropServices;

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

		var offset = new Transform( MapOrigin + new Vector3( 0.5f, 0.5f ) * UnitsPerTexel, Rotation.From( 0, 90, 90 ) );
		return transform.ToWorld( offset );
	}

	protected override IEnumerable<PhysicsShape> CreatePhysicsShapes( PhysicsBody targetBody, Transform local )
	{
		_shape = null;

		if ( !Enabled )
			yield break;

		if ( !EnableCollision )
			yield break;

		var storage = Storage;
		if ( storage is null )
			yield break;

		var resolution = storage.Resolution;
		var sizeScale = storage.TerrainSize / resolution;
		var heightScale = storage.TerrainHeight / ushort.MaxValue;

		_surfaceIndices = BuildSurfaceIndices();

		_shapeResolution = resolution;
		_shapeSource = CollisionSource;
		if ( Physics is { IsValid: true } baked )
		{
			_shape = targetBody._body.AddHeightFieldShape( baked, resolution, sizeScale, heightScale, _surfaceIndices );
			if ( _shape.IsValid() )
			{
				yield return _shape;
				yield break;
			}
		}

		_shape = AddHeightField( targetBody, storage, resolution, sizeScale, heightScale );

		// A body that can't hold a heightfield, such as a parent Rigidbody's, gives no shape
		if ( _shape.IsValid() )
			yield return _shape;
	}

	// What the collision has for a texel: its base material, or 255 for a hole
	private static byte CollisionIndex( uint packed )
	{
		var material = new CompactTerrainMaterial( packed );
		return material.IsHole ? (byte)255 : material.BaseTextureId;
	}

	// The shape copies what it's made from
	private unsafe PhysicsShape AddHeightField( PhysicsBody body, TerrainStorage storage, int resolution, float sizeScale, float heightScale )
	{
		var whole = new RectInt( 0, 0, resolution, resolution );
		storage.LevelGaps( whole );
		var maps = storage.Source;

		int count = resolution * resolution;
		ushort* heights = null;
		byte* indices = null;
		try
		{
			heights = (ushort*)NativeMemory.Alloc( (nuint)count, sizeof( ushort ) );
			indices = (byte*)NativeMemory.Alloc( (nuint)count );
			maps.Heights.ReadMap( heights );
			ReadCollisionIndices( maps.Control, whole, indices );
			return body.AddHeightFieldShape( new ReadOnlySpan<ushort>( heights, count ), new ReadOnlySpan<byte>( indices, count ), resolution, resolution, sizeScale, heightScale, _surfaceIndices.Length, _surfaceIndices );
		}
		finally
		{
			NativeMemory.Free( heights );
			NativeMemory.Free( indices );
		}
	}

	private static unsafe void ReadCollisionIndices( TerrainMap<uint> control, RectInt region, byte* indices )
	{
		// A lambda can't have a pointer
		nint to = (nint)indices;
		control.ForEachRow( region, ( first, texels ) =>
		{
			for ( int i = 0; i < texels.Length; i++ ) ((byte*)to)[first + i] = CollisionIndex( texels[i] );
		} );
	}

	internal bool CanUpdateCollider() => ColliderSource() is not null;

	// The maps, if the shape was made from ones this big
	private TerrainMapSource ColliderSource() => Storage is { } storage && storage.Resolution == _shapeResolution
		&& storage.Source is var maps && Complete( maps.Heights ) && Complete( maps.Control ) ? maps : null;

	private static bool Complete<T>( TerrainMap<T> map ) where T : unmanaged => map.Whole is null || map.Whole.Length >= (long)map.Resolution * map.Resolution;

	private unsafe void UpdateCollider( SyncFlags flags, RectInt region )
	{
		if ( !_shape.IsValid() || region.Width <= 0 || region.Height <= 0 )
			return;

		if ( ColliderSource() is not { } maps )
			return;

		int count = region.Width * region.Height;
		ushort* heights = null;
		byte* indices = null;
		try
		{
			if ( flags.HasFlag( SyncFlags.Height ) )
			{
				heights = (ushort*)NativeMemory.Alloc( (nuint)count, sizeof( ushort ) );
				maps.Heights.Read( region, heights );
			}

			if ( flags.HasFlag( SyncFlags.Control ) )
			{
				indices = (byte*)NativeMemory.Alloc( (nuint)count );
				ReadCollisionIndices( maps.Control, region, indices );
			}

			_shape._shape.UpdateHeightShape( (IntPtr)heights, (IntPtr)indices, region.Left, region.Top, region.Width, region.Height, UnitsPerTexel, Storage.TerrainHeight / ushort.MaxValue );
		}
		finally
		{
			NativeMemory.Free( heights );
			NativeMemory.Free( indices );
		}
	}
}
