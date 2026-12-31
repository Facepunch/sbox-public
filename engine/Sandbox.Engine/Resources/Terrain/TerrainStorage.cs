using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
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
	[JsonInclude, JsonPropertyName( "Maps" )] private TerrainMapBlob Maps { get; set; }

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
		MapsContentId = Guid.Empty;
	}

	// The terrain file already identifies its map contents. Reuse that identity to reject stale collision.
	internal Guid MapsContentId { get; private set; }

	protected override void OnJsonDeserialize( JsonObject node ) => ReadMapsContentId( node, reloading: true );
	protected override void OnJsonSerialize( JsonObject node ) => ReadMapsContentId( node );

	internal override void WriteJsonReference( Utf8JsonWriter writer )
	{
		base.WriteJsonReference( writer );
		if ( BlobDataSerializer.IsActive && EmbeddedResource is { ResourceCompiler: "embed", Data: { } data } )
			ReadMapsContentId( data );
	}

	void ReadMapsContentId( JsonObject node, bool reloading = false )
	{
		if ( !reloading && Maps?.MissingId is not null )
			return;

		var contentId = node["Maps"] is JsonObject maps && Guid.TryParse( (string)maps["$blob"], out var id ) ? id : Guid.Empty;
		if ( MapsContentId != contentId && (reloading || MapsContentId != Guid.Empty) )
			MapsRevision++;

		MapsContentId = contentId;
	}

	[JsonIgnore, Hide]
	public ushort[] HeightMap
	{
		get => Maps.HeightMap;
		set { Maps.HeightMap = value; MapsChanged(); }
	}

	[JsonIgnore, Hide]
	public UInt32[] ControlMap
	{
		get => Maps.SplatMap;
		set { Maps.SplatMap = value; MapsChanged(); }
	}

	[JsonInclude]
	public int Resolution { get; private set; }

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

	protected override void PostLoad()
	{
		if ( Maps is { HeightMapLength: > 0, SplatMapLength: > 0 } )
			return;

		var missing = Maps is null ? MapsContentId : Guid.Empty;
		SetResolution( Resolution > 0 ? Resolution : 512 );

		if ( missing == Guid.Empty )
			return;

		Maps.MissingId = missing;
		InvalidateLoadHash();
		Log.Warning( $"Missing terrain maps {missing} for '{ResourcePath}'. Using empty maps." );
	}

	protected override void PostReload() => PostLoad();

	internal override bool SaveToDisk( string filename, string jsonString )
	{
		if ( Maps?.MissingId is not { } missing )
			return base.SaveToDisk( filename, jsonString );

		BinaryData = null;
		Log.Warning( $"Can't save '{filename}' with missing terrain maps {missing}. Restore the terrain data or reset the maps first." );
		return false;
	}

	/// <summary>
	/// Replace both terrain maps with empty maps at the given resolution.
	/// </summary>
	public void SetResolution( int resolution )
	{
		Maps = new();
		Resolution = resolution;

		HeightMap = new ushort[Resolution * Resolution];
		ControlMap = new UInt32[Resolution * Resolution];

		// Initialize compact control map with material 0
		var compactMaterial = new CompactTerrainMaterial( 0 );
		ControlMap.AsSpan().Fill( compactMaterial.Packed );
	}

	// The control map of a 16384 terrain
	const int MaxMapSize = 1024 * 1024 * 1024;

	/// <summary>Inflate a stored map directly into its final array. Older assets can have an inaccurate element count.</summary>
	internal static T[] DecompressMap<T>( byte[] compressed, int count ) where T : unmanaged
	{
		// Only trust plausible sizes for the initial allocation. Deflate expands at most 1032 times.
		var size = (long)count * System.Runtime.CompilerServices.Unsafe.SizeOf<T>();
		if ( size > 0 && size <= MaxMapSize && size <= compressed.LongLength * 1032 )
		{
			using var source = new MemoryStream( compressed, writable: false );
			using var inflater = new DeflateStream( source, CompressionMode.Decompress );
			var map = GC.AllocateUninitializedArray<T>( count );
			var bytes = MemoryMarshal.AsBytes( map.AsSpan() );
			if ( inflater.ReadAtLeast( bytes, bytes.Length, throwOnEndOfStream: false ) == bytes.Length && inflater.ReadByte() == -1 )
				return map;
		}

		return TerrainMapBlob.Decompress<T>( compressed ).ToArray();
	}

	/// <summary>
	/// Stores heightmaps and control maps. Serializes as a binary blob for efficiency,
	/// with fallback reading of the legacy base64+deflate JSON format for existing files.
	/// </summary>
	private class TerrainMapBlob : BlobData
	{
		// Only the fallback maps carry this. Reloading real maps or resetting them allows saves again.
		internal Guid? MissingId { get; set; }

		public override int Version => 1;

		// Every terrain asset loads at startup, but only the ones a scene uses need their maps:
		// inflated, each costs Resolution² elements. Keep the stored data until first access.
		protected override bool LoadOnDemand => true;

		ushort[] _heightMap = Array.Empty<ushort>();
		uint[] _splatMap = Array.Empty<uint>();
		int _storedHeightMapLength, _storedSplatMapLength;

		// Deserialize assigns the fields directly - it runs inside EnsureLoaded
		public ushort[] HeightMap
		{
			get { EnsureLoaded(); return _heightMap; }
			set { EnsureLoaded(); _heightMap = value; }
		}

		public uint[] SplatMap
		{
			get { EnsureLoaded(); return _splatMap; }
			set { EnsureLoaded(); _splatMap = value; }
		}

		// Compressing the maps is most of a join snapshot with a big terrain, hashing them a small part of that. Edits in
		// place change the hash whether or not they're reported.
		private protected override bool HashesContent => true;

		private protected override ulong HashContent()
		{
			var heights = Sandbox.Hashing.XxHash3.HashToUInt64( MemoryMarshal.AsBytes( _heightMap.AsSpan() ) );
			return Sandbox.Hashing.XxHash3.HashToUInt64( MemoryMarshal.AsBytes( _splatMap.AsSpan() ), (long)heights );
		}

		/// <summary>Element counts, without loading the maps.</summary>
		public int HeightMapLength => IsLoaded ? _heightMap?.Length ?? 0 : _storedHeightMapLength;
		public int SplatMapLength => IsLoaded ? _splatMap?.Length ?? 0 : _storedSplatMapLength;

		/// <summary>
		/// A blob holding already deflate-compressed maps, each <paramref name="length"/> elements once
		/// inflated - stored as is and only inflated when first used.
		/// </summary>
		public static TerrainMapBlob FromCompressed( byte[] heightMap, byte[] splatMap, int length )
		{
			var stream = ByteStream.Create( heightMap.Length + splatMap.Length + 64 );
			try
			{
				var blob = new TerrainMapBlob();
				stream.Write( blob.Version );
				stream.Write( 2 ); // map_count
				WriteMap( ref stream, "heightmap", sizeof( ushort ), length, heightMap );
				WriteMap( ref stream, "splatmap", sizeof( uint ), length, splatMap );

				if ( !blob.TryDeferLoad( stream.ToArray() ) )
					throw new InvalidOperationException( "TerrainMapBlob always loads on demand" );

				return blob;
			}
			finally
			{
				stream.Dispose();
			}
		}

		// BlobData — binary serialization into the _d sidecar / scene_d file
		public override void Serialize( ref Writer writer )
		{
			writer.Stream.Write( 2 ); // map_count
			WriteMap( ref writer.Stream, "heightmap", sizeof( ushort ), _heightMap.Length, Compress<ushort>( _heightMap ) );
			WriteMap( ref writer.Stream, "splatmap", sizeof( uint ), _splatMap.Length, Compress<uint>( _splatMap ) );
		}

		static void WriteMap( ref ByteStream stream, string name, byte elementSize, int length, byte[] compressed )
		{
			stream.Write( name );
			stream.Write( elementSize );
			stream.Write( length );
			stream.Write( compressed.Length );
			stream.Write( compressed );
		}

		protected override void ReadSummary( ref Reader reader )
		{
			int mapCount = reader.Stream.Read<int>();

			for ( int i = 0; i < mapCount; i++ )
			{
				var name = reader.Stream.Read<string>();
				reader.Stream.Read<byte>(); // elementSize
				int length = reader.Stream.Read<int>();
				int compressedLength = reader.Stream.Read<int>();
				reader.Stream.EnsureCanRead( compressedLength );
				reader.Stream.Position += compressedLength;

				if ( name == "heightmap" ) _storedHeightMapLength = length;
				else if ( name == "splatmap" ) _storedSplatMapLength = length;
			}
		}

		public override void Deserialize( ref Reader reader )
		{
			int mapCount = reader.Stream.Read<int>();

			for ( int i = 0; i < mapCount; i++ )
			{
				var name = reader.Stream.Read<string>();
				reader.Stream.Read<byte>(); // elementSize (informational)
				var count = reader.Stream.Read<int>();
				int compressedLength = reader.Stream.Read<int>();
				reader.Stream.EnsureCanRead( compressedLength );
				var compressed = new byte[compressedLength];
				reader.Stream.Read( compressed, 0, compressedLength );

				switch ( name )
				{
					case "heightmap":
						_heightMap = DecompressMap<ushort>( compressed, count );
						break;
					case "splatmap":
						_splatMap = DecompressMap<uint>( compressed, count );
						break;
						// Unknown map type: skip (forward compatibility)
				}
			}
		}

		// Compression helpers — also used by JsonUpgrader methods in TerrainStorage.Upgrade.cs
		internal static Span<T> Decompress<T>( byte[] compressedData ) where T : unmanaged
		{
			using var compressedStream = new MemoryStream( compressedData );
			using var decompressedStream = new MemoryStream();
			using ( var deflateStream = new DeflateStream( compressedStream, CompressionMode.Decompress ) )
			{
				var buffer = new byte[80 * 1024];
				int read;
				while ( (read = deflateStream.Read( buffer )) > 0 )
				{
					if ( decompressedStream.Length + read > MaxMapSize )
						throw new InvalidDataException( $"Terrain map unpacks to more than {MaxMapSize} bytes" );

					decompressedStream.Write( buffer, 0, read );
				}
			}

			return MemoryMarshal.Cast<byte, T>( decompressedStream.GetBuffer().AsSpan( 0, (int)decompressedStream.Length ) );
		}

		internal static byte[] Compress<T>( Span<T> data ) where T : struct
		{
			using var memoryStream = new MemoryStream();
			using ( var deflateStream = new DeflateStream( memoryStream, CompressionMode.Compress ) )
			{
				deflateStream.Write( MemoryMarshal.AsBytes( data ) );
			}

			return memoryStream.ToArray();
		}
	}
}
