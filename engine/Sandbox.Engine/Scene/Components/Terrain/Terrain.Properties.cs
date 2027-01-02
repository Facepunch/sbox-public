using static Sandbox.ModelRenderer;

namespace Sandbox;

public partial class Terrain
{
	private TerrainStorage _storage;

	[Property]
	public TerrainStorage Storage
	{
		get => _storage;
		set
		{
			if ( _storage == value ) return;

			_storage?.MaterialSettings?.OnChanged -= OnTerrainChanged;
			_storage = value;
			_storage?.MaterialSettings?.OnChanged += OnTerrainChanged;

			Create( rebuildCollider: true );
		}
	}

	/// <summary>
	/// Override the terrain rendering with your own material shader.
	/// This needs to be explicitly set up to work with the Terrain Shader API.
	/// </summary>
	private Material _materialOverride;
	[Property]
	public Material MaterialOverride
	{
		get => _materialOverride;
		set
		{
			_materialOverride = value;

			if ( _so.IsValid() )
			{
				CreateClipmapSceneObject();
			}
		}
	}

	RenderAttributes _attributes;

	/// <summary>
	/// Attributes that are applied to the terrain based on the current material and shader.
	/// If the terrain is disabled, the changes are deferred until it is enabled again.
	/// Attributes are not saved to disk, and are not cloned when copying the terrain.
	/// </summary>
	public RenderAttributes Attributes
	{
		get
		{
			if ( _so.IsValid() )
			{
				return _so.Attributes;
			}
			_attributes ??= new RenderAttributes();
			return _attributes;
		}
	}

	/// <summary>
	/// Backup the specified RenderAttributes so we can restore them later with <see cref="RestoreRenderAttributes(RenderAttributes)"/>
	/// </summary>
	void BackupRenderAttributes( RenderAttributes attributes )
	{
		if ( attributes is null || !_so.IsValid() )
			return;

		_attributes ??= new RenderAttributes();
		attributes.MergeTo( _attributes );
	}

	/// <summary>
	/// Restore any attributes that were previously backed up with <see cref="BackupRenderAttributes(RenderAttributes)"/>
	/// </summary>
	void RestoreRenderAttributes( RenderAttributes attributes )
	{
		if ( _attributes is not null )
		{
			_attributes.MergeTo( attributes );
		}

		_attributes = null;
	}

	// A scene has the size its terrain had when it was saved. One in a file of its own has its size there too, and that can have changed since
	// with another scene. What a host sends is as it is now
	bool SizeIsOld => Storage.EmbeddedResource is null && !string.IsNullOrEmpty( Storage.ResourcePath ) && GameObject is { IsDeserializing: true } && !Networking.IsClient;

	/// <summary>
	/// Uniform world size of the width and length of the terrain, from its first region to its last.
	/// </summary>
	[Property, Hide]
	public float TerrainSize
	{
		get => Storage is null ? 0.0f : Storage.TerrainSize;
		set
		{
			if ( Storage is null || SizeIsOld )
				return;

			Storage.TerrainSize = value;
			SizeChanged();
		}
	}

	/// <summary>
	/// World size of the maximum height of the terrain.
	/// </summary>
	[Property, Hide]
	public float TerrainHeight
	{
		get => Storage is null ? 0.0f : Storage.TerrainHeight;
		set
		{
			if ( Storage is null || SizeIsOld )
				return;

			Storage.TerrainHeight = value;
			SizeChanged();
		}
	}

	private float _lodPixelErrorProperty = 1.0f;
	private int _subdivisionFactorProperty = 1;

	// Clamp before comparing, so out-of-range assignments compare against the stored value and don't
	// rebuild the clipmap twice.
	void SetClipmapProperty( ref int field, int value, int min, int max )
	{
		value = value.Clamp( min, max );
		if ( field == value )
			return;

		field = value;

		// Only a clipmap that exists is rebuilt: these are set while the component deserializes, before its storage is
		// (enabling makes the clipmap from them then)
		if ( _so.IsValid() )
			CreateClipmapSceneObject();
	}

	/// <summary>
	/// Has no effect. Detail follows <see cref="LodPixelError"/>.
	/// </summary>
	[Obsolete( "Terrain picks its detail by LodPixelError. This property has no effect." ), Hide]
	public int ClipMapLodLevels { get; set; } = 6;

	/// <summary>
	/// Has no effect. Detail follows <see cref="LodPixelError"/>.
	/// </summary>
	[Obsolete( "Terrain picks its detail by LodPixelError. This property has no effect." ), Hide]
	public int ClipMapLodExtentTexels { get; set; } = 256;

	/// <summary>
	/// How far the terrain may drift from its full-detail shape, in pixels on screen, before a finer mesh replaces it.
	/// 1 looks the same as full detail. 2-4 draws fewer vertices, with small pops as you move. Below 1 adds detail you
	/// will rarely see. Flat ground stays coarse and cliffs keep their detail at any distance.
	/// </summary>
	[Property, Advanced, Category( "LOD" ), Range( 0.25f, 8.0f ), Title( "LOD Pixel Error" ), DefaultValue( 1.0f )]
	public float LodPixelError
	{
		get => _lodPixelErrorProperty;
		set => _lodPixelErrorProperty = value.Clamp( 0.25f, 8.0f );
	}

	private int _triangleBudgetProperty = 16_000_000;

	/// <summary>
	/// Roughly how many triangles the terrain may have around a camera, of which it usually sees a quarter. A big rough map
	/// can need more for <see cref="LodPixelError"/>: the detail that shows least is left out then. The default is never too
	/// few for a 2048 map. Those <see cref="SubdivisionFactor"/> adds near the camera don't count.
	/// </summary>
	[Property, Advanced, Category( "LOD" ), Title( "Triangle Budget" ), DefaultValue( 16_000_000 )]
	public int TriangleBudget
	{
		get => _triangleBudgetProperty;
		set => _triangleBudgetProperty = value.Clamp( 100_000, 1_000_000_000 );
	}

	/// <summary>
	/// How many times to subdivide the mesh where displacement shows (1 = one vertex per heightmap texel). Higher adds
	/// displacement detail around the camera at the cost of more vertices.
	/// </summary>
	[Property, Advanced, Category( "LOD" ), Range( 1, 4 ), Title( "Subdivision Factor" )]
	public int SubdivisionFactor
	{
		get => _subdivisionFactorProperty;
		set => SetClipmapProperty( ref _subdivisionFactorProperty, value, 1, 4 );
	}

	/// <summary>
	/// How many of the finest LOD levels can get the subdivided mesh when SubdivisionFactor > 1.
	/// </summary>
	internal const int SubdivisionLodCount = 4;

	private ModelRenderer.ShadowRenderType _renderType = ModelRenderer.ShadowRenderType.Off;

	[Title( "Cast Shadows" ), Property, Category( "Lighting" )]
	public ModelRenderer.ShadowRenderType RenderType
	{
		get => _renderType;
		set
		{
			_renderType = value;

			if ( !_so.IsValid() )
				return;

			_so.Flags.ExcludeGameLayer = RenderType == ShadowRenderType.ShadowsOnly;
			_so.Flags.CastShadows = RenderType != ShadowRenderType.Off;
		}
	}
}
