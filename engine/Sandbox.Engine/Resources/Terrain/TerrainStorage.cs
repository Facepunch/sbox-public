using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Nodes;

namespace Sandbox;

/// <summary>
/// Compact terrain material encoding with base/overlay texture blending.
/// Packed format (32-bit uint)
/// </summary>
public record struct CompactTerrainMaterial
{
	/// <summary>
	/// Helper struct for cleaner bit field manipulation
	/// </summary>
	private readonly record struct BitField( int shift, int bits )
	{
		private readonly uint _mask = (1u << bits) - 1;

		/// <summary>
		/// Extract value from packed data
		/// </summary>
		public uint Extract( uint packed ) => (packed >> shift) & _mask;

		/// <summary>
		/// Insert value into packed data
		/// </summary>
		public uint Insert( uint packed, uint value )
		{
			packed &= ~(_mask << shift);
			packed |= (value & _mask) << shift;
			return packed;
		}
	}

	private uint _packed;

	// Bit offset definitions
	private static readonly BitField BaseTexture = new( shift: 0, bits: 5 );
	private static readonly BitField OverlayTexture = new( shift: 5, bits: 5 );
	private static readonly BitField Blend = new( shift: 10, bits: 8 );
	private static readonly BitField Hole = new( shift: 18, bits: 1 );
	private static readonly BitField Reserved = new( shift: 19, bits: 13 );

	public CompactTerrainMaterial( uint packed )
	{
		_packed = packed;
	}

	public CompactTerrainMaterial(
		byte baseTextureId,
		byte overlayTextureId = 0,
		byte blendFactor = 0,
		bool isHole = false )
	{
		_packed = 0;
		BaseTextureId = baseTextureId;
		OverlayTextureId = overlayTextureId;
		BlendFactor = blendFactor;
		IsHole = isHole;
		ReservedValue = 0;
	}

	/// <summary>
	/// Base texture ID (0-31)
	/// </summary>
	public byte BaseTextureId
	{
		get => (byte)BaseTexture.Extract( _packed );
		set => _packed = BaseTexture.Insert( _packed, value );
	}

	/// <summary>
	/// Overlay texture ID (0-31)
	/// </summary>
	public byte OverlayTextureId
	{
		get => (byte)OverlayTexture.Extract( _packed );
		set => _packed = OverlayTexture.Insert( _packed, value );
	}

	/// <summary>
	/// Blend factor between base and overlay (0-255).
	/// </summary>
	public byte BlendFactor
	{
		get => (byte)Blend.Extract( _packed );
		set => _packed = Blend.Insert( _packed, value );
	}

	/// <summary>
	/// Whether this pixel is marked as a hole
	/// </summary>
	public bool IsHole
	{
		get => Hole.Extract( _packed ) != 0;
		set => _packed = Hole.Insert( _packed, value ? 1u : 0u );
	}

	/// <summary>
	/// Reserved bits for future use (13 bits)
	/// </summary>
	internal ushort ReservedValue
	{
		get => (ushort)Reserved.Extract( _packed );
		set => _packed = Reserved.Insert( _packed, value );
	}

	/// <summary>
	/// Raw packed value
	/// </summary>
	public uint Packed => _packed;
}

/// <summary>
/// Stores heightmaps, control maps and materials.
/// </summary>
[Expose]
[AssetType( Name = "Terrain", Extension = "terrain", Category = "World" )]
public partial class TerrainStorage : GameResource
{
	/// <summary>
	/// Bumped whenever the maps change. The editor writes a terrain only when this moved.
	/// </summary>
	[JsonIgnore, Hide]
	public int MapsRevision { get; private set; }

	/// <summary>
	/// Records a change made in place, which the setters below don't see.
	/// </summary>
	public void MapsChanged()
	{
		MapsRevision++;
		_mapsContentId = Guid.Empty;
	}

	// The terrain's file already identifies what's in its maps. Collision made from others isn't used
	internal Guid MapsContentId => Missing is null ? _mapsContentId : Guid.Empty;
	private Guid _mapsContentId;

	protected override void OnJsonDeserialize( JsonObject node )
	{
		_wasMissing = AllMissing().ToArray();
		_listed = TerrainMaterialNames.Of( node["Materials"] );
		FitToRegions( node );

		// They say how big they are too, which is right if the file has the wrong resolution
		var maps = node["Maps"];
		node.Remove( "Maps" );
		node["Maps"] = maps;
		ReadMapsContentId( node, reloading: true );
	}

	// Either could be the ground, so they're both kept, as something that can't be read
	private protected override JsonNode Repeated( string property, JsonNode earlier, JsonNode last ) =>
		property.Equals( nameof( Maps ), StringComparison.OrdinalIgnoreCase ) && earlier?.ToJsonString() != last?.ToJsonString() ? new JsonArray( earlier, last ) : last;

	protected override void OnJsonSerialize( JsonObject node ) => ReadMapsContentId( node );

	internal override void WriteJsonReference( Utf8JsonWriter writer )
	{
		base.WriteJsonReference( writer );
		if ( EmbeddedResource is { ResourceCompiler: "embed", Data: { } data } )
			ReadMapsContentId( data );
	}

	void ReadMapsContentId( JsonObject node, bool reloading = false )
	{
		var contentId = BlobDataSerializer.IdOf( node["Maps"] ) ?? Guid.Empty;
		if ( contentId == Guid.Empty && BlobDataSerializer.PropertiesOf( node["Maps"] as JsonObject ).Select( x => $"{x.Key} {BlobDataSerializer.IdOf( x.Value ) ?? Guid.Empty}" ).ToArray() is { Length: > 0 } regions )
			contentId = BlobDataSerializer.DeriveContentGuid( System.Text.Encoding.UTF8.GetBytes( $"{node["Resolution"]} {string.Join( ' ', regions )}" ) );

		// The same maps have another id once they're saved in regions
		bool same = _mapsContentId == contentId || (!reloading && WasMapsId( _mapsContentId ));
		if ( !same && (reloading || _mapsContentId != Guid.Empty) )
			MapsRevision++;

		if ( !same && reloading )
			_loadedOtherMaps = true;

		_mapsContentId = contentId;
	}

	/// <summary>Whether what was made from the maps with this id was made from these ones: an older engine may have stored them whole then.</summary>
	internal bool IsMapsId( Guid id ) => MapsContentId != Guid.Empty ? id == MapsContentId || WasMapsId( id ) : id == Guid.Empty;

	private bool WasMapsId( Guid id ) => _old is null && !HasGaps
		&& _regions.All( x => InMaps( x.Key ) is var at && x.Value.CutFrom == new TerrainRegion.Origin( id, Resolution, at.Left, at.Top ) );

	/// <summary>
	/// Uniform world size of the width and length of the terrain.
	/// </summary>
	public float TerrainSize { get; set; }

	/// <summary>
	/// World size of the maximum height of the terrain.
	/// </summary>
	public float TerrainHeight { get; set; }

	public List<TerrainMaterial> Materials { get; set; } = new();

	public class TerrainMaterialSettings
	{
		public event Action OnChanged;

		/// <summary>
		/// Materials meet along the shapes in their height maps: rock pokes out through the sand around it.
		/// </summary>
		[Group( "Height Blend" ), Property]
		public bool HeightBlendEnabled
		{
			get => field;
			set
			{
				if ( field == value ) return;
				field = value;
				OnChanged?.Invoke();
			}
		} = true;

		/// <summary>
		/// 0 blends materials evenly, as they're painted, and 1 cuts from one to the other where the higher one ends.
		/// </summary>
		[Group( "Height Blend" ), Property, Range( 0, 1 )]
		public float HeightBlendSharpness
		{
			get => field;
			set
			{
				if ( field == value ) return;
				field = value;
				OnChanged?.Invoke();
			}
		} = 0.87f;

		/// <summary>
		/// Texture sampling state used for rendering the terrain.
		/// </summary>
		[Property, Advanced]
		public Rendering.SamplerState Sampler
		{
			get => field;
			set
			{
				if ( field == value ) return;
				field = value;
				OnChanged?.Invoke();
			}
		} = new() { Filter = Rendering.FilterMode.Anisotropic, MaxAnisotropy = 8 };
	}

	public TerrainMaterialSettings MaterialSettings { get; set; } = new();

	public TerrainStorage()
	{
		SetResolution( 512 );
		TerrainSize = 20000;
		TerrainHeight = 10000;
	}

	// Since the last load, the maps have been replaced with ones from a file
	private bool _loadedOtherMaps;

	// What wasn't found the last time
	private Guid[] _wasMissing = [];

	protected override void PostLoad()
	{
		_loadedOtherMaps = false;
		if ( Lost is not { } missing )
			return;

		InvalidateLoadHash();
		Log.Warning( $"Missing terrain maps {missing} for '{ResourcePath}'. The ground's flat there." );
	}

	protected override void PostReload()
	{
		// Maps that have been found, or lost, have the same ids as they had
		var missing = AllMissing().ToArray();
		bool found = !_wasMissing.SequenceEqual( missing );
		_wasMissing = missing;
		if ( found ) MapsRevision++;

		bool changed = found || _loadedOtherMaps;
		PostLoad();
		if ( !changed )
			return;

		// They're drawn and collided with as they were when the terrain was made
		foreach ( var scene in Scene.AllLive.ToArray() )
		{
			foreach ( var terrain in scene.GetAllComponents<Terrain>().Where( x => x.Storage == this ).ToArray() )
				terrain.Create( rebuildCollider: true );
		}
	}

	internal override bool SaveToDisk( string filename, string jsonString )
	{
		if ( Lost is not { } missing )
			return base.SaveToDisk( filename, jsonString );

		BinaryData = null;
		Log.Warning( $"Can't save '{filename}' with missing terrain maps {missing}. Restore the terrain data or reset the maps first." );
		return false;
	}
}
