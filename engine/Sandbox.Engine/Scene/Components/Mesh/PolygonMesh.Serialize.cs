using Sandbox.Hashing;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Sandbox;

public partial class PolygonMesh
{
	MeshBlob _mountedBlob;

	// More than any mesh's, only so that a few KB from a client can't unpack to gigabytes
	const int MaxTopologySize = 256 * 1024 * 1024;

	public static object JsonRead( ref Utf8JsonReader reader, Type typeToConvert )
	{
		if ( reader.TokenType != JsonTokenType.StartObject )
			throw new JsonException();

		var mesh = new PolygonMesh();
		var topology = mesh.Topology;
		var hasTextureCoords = false;

		while ( reader.Read() )
		{
			if ( reader.TokenType == JsonTokenType.EndObject )
			{
				if ( !hasTextureCoords )
				{
					// Legacy files stored texture axes and offsets in units of the material's first texture.
					var sizes = mesh.Materials.Select( MaterialTextureSize ).ToArray();
					mesh.ComputeFaceTextureCoordinatesFromParameters( mesh.FaceHandles, mesh.Transform, sizes, 0.25f, MaterialTextureSize( mesh.DefaultMaterial ) );
				}
				else
				{
					mesh.ComputeFaceTextureParametersFromCoordinates();
				}

				mesh.IsDirty = true;

				return mesh;
			}

			if ( reader.TokenType == JsonTokenType.PropertyName )
			{
				var propertyName = reader.GetString();
				reader.Read();

				if ( propertyName == "Data" )
				{
					var blob = reader.TokenType == JsonTokenType.String
						? MeshBlob.FromBytes( reader.GetBytesFromBase64() )
						: Json.Deserialize<MeshBlob>( ref reader );

					if ( blob is not null )
					{
						blob.ApplyTo( mesh );
						hasTextureCoords = blob.TextureCoord.Length > 0;
					}
				}

				// Earlier VMAP imports wrote these settings outside the mesh blob.
				else if ( propertyName == "HammerCollisionError" )
					mesh.CollisionTolerance = reader.GetSingle();

				else if ( propertyName == "HammerTriangulationTransform" )
					mesh.TriangulationTransform = Json.Deserialize<Transform>( ref reader );

				// Legacy: Position/Rotation are no longer written. They were world-space values
				// that got overwritten by MeshComponent on enable. Kept for backward compat with
				// old data that may not have TextureCoord and needs these to reconstruct UVs.
				else if ( propertyName == "Position" )
					mesh._transform = mesh.Transform.WithPosition( JsonSerializer.Deserialize<Vector3>( ref reader ) );

				else if ( propertyName == "Rotation" )
					mesh._transform = mesh.Transform.WithRotation( JsonSerializer.Deserialize<Rotation>( ref reader ) );

				else if ( propertyName == nameof( Positions ) )
					mesh.Positions.CopyFrom( JsonSerializer.Deserialize<Vector3[]>( ref reader ) );

				else if ( propertyName == nameof( Blends ) )
					mesh.Blends.CopyFrom( JsonSerializer.Deserialize<Color32[]>( ref reader ) );

				else if ( propertyName == nameof( Colors ) )
					mesh.Colors.CopyFrom( JsonSerializer.Deserialize<Color32[]>( ref reader ) );

				else if ( propertyName == nameof( TextureCoord ) )
				{
					mesh.TextureCoord.CopyFrom( JsonSerializer.Deserialize<Vector2[]>( ref reader ) );
					hasTextureCoords = true;
				}

				// Legacy: Texture parameters are no longer written. They are world-space derived
				// values recomputed at runtime from TextureCoord via ComputeFaceTextureParametersFromCoordinates().
				// Kept for backward compat with old data that lacks TextureCoord.
				else if ( propertyName == nameof( TextureUAxis ) )
					mesh.TextureUAxis.CopyFrom( JsonSerializer.Deserialize<Vector3[]>( ref reader ) );

				else if ( propertyName == nameof( TextureVAxis ) )
					mesh.TextureVAxis.CopyFrom( JsonSerializer.Deserialize<Vector3[]>( ref reader ) );

				else if ( propertyName == nameof( TextureScale ) )
					mesh.TextureScale.CopyFrom( JsonSerializer.Deserialize<Vector2[]>( ref reader ) );

				else if ( propertyName == nameof( TextureOffset ) )
					mesh.TextureOffset.CopyFrom( JsonSerializer.Deserialize<Vector2[]>( ref reader ) );

				else if ( propertyName == nameof( MaterialIndex ) )
					mesh.MaterialIndex.CopyFrom( JsonSerializer.Deserialize<int[]>( ref reader ) );

				else if ( propertyName == nameof( EdgeSmoothing ) )
					mesh.EdgeSmoothing.CopyFrom( JsonSerializer.Deserialize<bool[]>( ref reader ) );

				else if ( propertyName == nameof( EdgeFlags ) )
					mesh.EdgeFlags.CopyFrom( JsonSerializer.Deserialize<int[]>( ref reader ) );

				else if ( propertyName == "Materials" )
				{
					var materials = JsonSerializer.Deserialize<string[]>( ref reader );

					mesh._materialsById.Clear();
					mesh._materialIdsByName.Clear();
					mesh._materialId = 0;

					foreach ( var material in materials )
						mesh.AddMaterial( Material.Load( material ) );
				}

				else if ( propertyName == nameof( mesh.Topology ) )
				{
					if ( reader.TokenType != JsonTokenType.String )
						throw new JsonException( $"Expected a string for the '{nameof( mesh.Topology )}' property." );

					try
					{
						using var compressed = ByteStream.CreateReader( Convert.FromBase64String( reader.GetString() ) );
						using var data = compressed.Decompress( MaxTopologySize );
						using var br = new BinaryReader( new MemoryStream( data.ToArray() ) );
						topology.Deserialize( br );
					}
					catch
					{
						throw new JsonException( $"Failed to deserialize the '{nameof( mesh.Topology )}' property." );
					}
				}
				else
				{
					reader.Skip();
				}
			}
		}

		throw new JsonException( "JSON object did not end correctly." );
	}

	public static void JsonWrite( object value, Utf8JsonWriter writer )
	{
		if ( value is not PolygonMesh mesh )
			throw new NotImplementedException();

		writer.WriteStartObject();

		// Position, Rotation, TextureUAxis, TextureVAxis, TextureScale, TextureOffset are not
		// serialized because they are world-space dependent and derived at runtime.
		// MeshComponent sets Mesh.Transform = WorldTransform on enable/transform change, which
		// triggers ComputeFaceTextureParametersFromCoordinates() to recompute them from TextureCoord.
		writer.WritePropertyName( "Data" );

		var blob = mesh._mountedBlob ?? MeshBlob.FromMesh( mesh );
		if ( BlobDataSerializer.IsActive )
			Json.Serialize( writer, blob );
		else
			writer.WriteBase64StringValue( blob.ToBytes() );

		if ( mesh._materialsById.Count > 0 )
		{
			writer.WritePropertyName( "Materials" );
			writer.WriteStartArray();
			for ( int i = 0; i < mesh._materialsById.Count; i++ )
				writer.WriteStringValue( SavedName( mesh._materialsById[i] ) );
			writer.WriteEndArray();
		}

		writer.WriteEndObject();
	}

	/// <summary>
	/// A material as a mesh saves it: its resource path, which doesn't depend on the casing it was first loaded with
	/// (its name does, so a prefab and its instance could save the same mesh differently).
	/// </summary>
	static string SavedName( Material material ) => material.ResourcePath is { Length: > 0 } path ? path : material.Name;

	/// <summary>
	/// Heavy <see cref="PolygonMesh"/> data (topology + per-element streams) serialized as a
	/// single binary blob instead of verbose JSON arrays. The payload is a self describing list
	/// of named sections, so individual streams can be added or removed in future versions
	/// without breaking existing files: unknown sections are skipped on read and missing ones
	/// keep their default (empty) value.
	/// </summary>
	private sealed class MeshBlob : BlobData
	{
		public override int Version => 1;

		// Read on first use: a blob written by a context it's read back from carries only its bytes
		protected override bool LoadOnDemand => true;

		float CollisionTolerance;
		Transform? TriangulationTransform;

		public byte[] Topology { get; set; } = Array.Empty<byte>();
		public Vector3[] Positions { get; set; } = Array.Empty<Vector3>();
		public Vector3[] CornerNormals { get; set; } = [];
		public Color32[] SecondaryBlends { get; set; } = Array.Empty<Color32>();
		public Color32[] Blends { get; set; } = Array.Empty<Color32>();
		public Color32[] Colors { get; set; } = Array.Empty<Color32>();
		public Vector2[] TextureCoord { get; set; } = Array.Empty<Vector2>();
		public int[] MaterialIndex { get; set; } = Array.Empty<int>();
		public int[] EdgeFlags { get; set; } = Array.Empty<int>();
		byte[] SubdivisionLevels;
		Dictionary<int, SubdivisionDetail> Detail;

		const string SectionTopology = "topology";
		const string SectionPositions = "positions";
		const string SectionBlends = "blends";
		const string SectionColors = "colors";
		const string SectionTextureCoord = "texcoord";
		const string SectionMaterialIndex = "materialindex";
		const string SectionEdgeFlags = "edgeflags";

		const int SectionCount = 7;

		// Set for writing: Serialize reads the mesh's streams in place instead of copies.
		// The array properties below are only filled by reading.
		PolygonMesh _source;

		public static MeshBlob FromMesh( PolygonMesh mesh ) => new() { _source = mesh };

		internal override bool ReferenceOnly => true;
		private protected override bool HashesContent => true;

		// IsDirty is cleared by rendering and some edits only touch individual streams.
		// Cover every stream written by Serialize, including the optional sections.
		private protected override ulong HashContent()
		{
			static ulong Add<T>( ulong hash, ReadOnlySpan<T> data ) where T : unmanaged =>
				XxHash3.HashToUInt64( MemoryMarshal.AsBytes( data ), (long)hash );

			var mesh = _source;
			var hash = mesh.Topology.HashTopology();
			hash = Add<float>( hash, [mesh.CollisionTolerance] );
			if ( mesh.TriangulationTransform is { } t )
			{
				hash = Add<Vector3>( hash, [t.Position, t.Scale] );
				hash = Add<Rotation>( hash, [t.Rotation] );
			}
			hash = Add<Vector3>( hash, mesh.CornerNormals is null ? default : mesh.CornerNormals.AsSpan() );
			hash = Add<Color32>( hash, mesh.SecondaryBlends is null ? default : mesh.SecondaryBlends.AsSpan() );
			hash = Add( hash, mesh.Positions.AsSpan() );
			hash = Add( hash, mesh.Blends.AsSpan() );
			hash = Add( hash, mesh.Colors.AsSpan() );
			hash = Add( hash, mesh.TextureCoord.AsSpan() );
			hash = Add( hash, mesh.MaterialIndex.AsSpan() );
			if ( mesh._subdivisionLevels is not null ) hash = Add( hash, mesh._subdivisionLevels.AsSpan() );
			if ( mesh._detail is not null )
			{
				for ( int face = 0; face < mesh.Topology.FaceCount; face++ )
				{
					if ( !mesh._detail.TryGetValue( face, out var data ) || !mesh.FaceHandleFromIndex( face ).IsValid ) continue;
					hash = Add<int>( hash, [face] );
					hash = Add<byte>( hash, data.Segments );
					hash = Add<Vector3>( hash, data.Offsets );
					hash = Add<Color32>( hash, data.Colors );
					hash = Add<Color32>( hash, data.Blends );
				}
			}
			return Add( hash, mesh.EdgeFlags.AsSpan() );
		}

		public void ApplyTo( PolygonMesh mesh )
		{
			// Earlier VMAP imports can supply these settings outside Data, in either order.
			bool hasOverrides = mesh.CollisionTolerance != 0 || mesh.TriangulationTransform.HasValue;
			EnsureLoaded();

			using ( var ms = new MemoryStream( Topology ) )
			using ( var br = new BinaryReader( ms ) )
			{
				mesh.Topology.Deserialize( br );
			}

			mesh.Positions.CopyFrom( Positions );
			if ( CollisionTolerance > 0 ) mesh.CollisionTolerance = CollisionTolerance;
			if ( TriangulationTransform.HasValue ) mesh.TriangulationTransform = TriangulationTransform;
			mesh.Blends.CopyFrom( Blends );
			if ( CornerNormals.Length > 0 ) mesh.EnsureCornerNormals().CopyFrom( CornerNormals );
			if ( SecondaryBlends.Length > 0 ) mesh.EnsureSecondaryBlends().CopyFrom( SecondaryBlends );
			mesh.Colors.CopyFrom( Colors );
			mesh.TextureCoord.CopyFrom( TextureCoord );
			mesh.MaterialIndex.CopyFrom( MaterialIndex );
			mesh.EdgeFlags.CopyFrom( EdgeFlags );
			if ( SubdivisionLevels is not null )
			{
				if ( SubdivisionLevels.Length != mesh.Topology.FaceCount ) throw new JsonException( "Invalid subdivision face count" );
				mesh.SubdivisionLevels.CopyFrom( SubdivisionLevels );
			}
			if ( Detail is not null )
			{
				foreach ( var (index, data) in Detail )
				{
					var face = mesh.FaceHandleFromIndex( index );
					int level = mesh.GetSubdivisionLevel( face );
					if ( level == 0 ) throw new JsonException( "Missing subdivision face" );
					int sides = mesh.Topology.ComputeNumEdgesInFace( face );
					if ( data.Segments is { } segments )
					{
						if ( segments.Length < 3 || segments.Sum( x => (int)x ) != sides ||
							segments.Any( x => x == 0 || x > 1 << MaxSubdivisionLevel || (x & (x - 1)) != 0 ) )
							throw new JsonException( "Invalid subdivision boundary" );
						sides = segments.Length;
					}
					var grid = new SubdivisionGrid( sides, level );
					if ( grid.VertexCount != data.Count ) throw new JsonException( "Invalid subdivision sample count" );
					var copy = mesh.EditDetail( face, data.Count );
					copy.Segments = data.Segments?.ToArray();
					copy.Offsets = data.Offsets?.ToArray();
					copy.Colors = data.Colors?.ToArray();
					copy.Blends = data.Blends?.ToArray();
				}
			}

			// Bind a fresh writer to the live mesh. The loaded arrays stay on the reader.
			if ( !hasOverrides && StoredId is { } id )
			{
				mesh._mountedBlob = FromMesh( mesh );
				mesh._mountedBlob.Keep( id, null );
			}
		}

		public override void Serialize( ref Writer writer )
		{
			ref var stream = ref writer.Stream;
			var mesh = _source ?? throw new InvalidOperationException( "Mesh blobs are only written from a mesh" );
			mesh.CleanupUnusedMaterials();
			// Undo and tool copies must keep the original indices held by selections.
			var (vertices, edges, faces) = mesh.Topology.GetSlots( BlobDataSerializer.IsPersistent );
			var cornerNormals = edges.Count == 0 || mesh.CornerNormals is null ? default : mesh.CornerNormals.AsSpan();
			var secondaryBlends = edges.Count == 0 || mesh.SecondaryBlends is null ? default : mesh.SecondaryBlends.AsSpan();

			var levels = mesh._subdivisionLevels is null ? default : mesh._subdivisionLevels.AsSpan();
			bool subdivided = levels.ContainsAnyExcept( (byte)0 );
			bool hasDetail = subdivided && mesh._detail is { Count: > 0 };
			stream.Write( SectionCount + (subdivided ? 1 : 0) + (hasDetail ? 1 : 0)
				+ (secondaryBlends.Length > 0 ? 1 : 0) + (cornerNormals.Length > 0 ? 1 : 0)
				+ (mesh.CollisionTolerance > 0 ? 1 : 0) + (mesh.TriangulationTransform.HasValue ? 1 : 0) );
			if ( mesh.CollisionTolerance > 0 )
			{
				stream.Write( "collisiontolerance" );
				stream.Write( sizeof( float ) );
				stream.Write( mesh.CollisionTolerance );
			}
			if ( mesh.TriangulationTransform is { } t )
			{
				stream.Write( "triangulationtransform" );
				stream.Write( 10 * sizeof( float ) );
				stream.Write( t.Position );
				stream.Write( t.Rotation );
				stream.Write( t.Scale );
			}
			if ( cornerNormals.Length > 0 ) WriteSection( ref stream, "cornernormals", cornerNormals, edges );
			if ( secondaryBlends.Length > 0 ) WriteSection( ref stream, "secondaryblends", secondaryBlends, edges );

			if ( subdivided ) WriteSection( ref stream, "subdivisionlevels", levels, faces );
			if ( hasDetail )
			{
				stream.Write( SectionSubdivisionDetail );
				int start = stream.Position;
				stream.Write( 0 );
				// Write in face order so brush order cannot change the saved bytes.
				for ( int index = 0; index < levels.Length; index++ )
				{
					if ( levels[index] == 0 || !mesh._detail.TryGetValue( index, out var data ) ) continue;
					var face = mesh.FaceHandleFromIndex( index );
					if ( !face.IsValid || data.Count != mesh.GridFor( face, levels[index] ).VertexCount ) continue;
					if ( data.Segments is { } segments && segments.Sum( x => (int)x ) != mesh.Topology.ComputeNumEdgesInFace( face ) ) continue;

					int slot = faces[index];
					WriteChannel( ref stream, slot, data.Count, Channel.Segments, data.Segments );
					WriteChannel( ref stream, slot, data.Count, Channel.Offsets, data.Offsets );
					WriteChannel( ref stream, slot, data.Count, Channel.Colors, data.Colors );
					WriteChannel( ref stream, slot, data.Count, Channel.Blends, data.Blends );
				}
				int end = stream.Position;
				stream.Position = start;
				stream.Write( end - start - sizeof( int ) );
				stream.Position = end;
			}

			stream.Write( SectionTopology );
			mesh.Topology.Serialize( ref stream, vertices, edges, faces );

			WriteSection( ref stream, SectionPositions, mesh.Positions.AsSpan(), vertices );
			WriteSection( ref stream, SectionBlends, mesh.Blends.AsSpan(), edges );
			WriteSection( ref stream, SectionColors, mesh.Colors.AsSpan(), edges );
			WriteSection( ref stream, SectionTextureCoord, mesh.TextureCoord.AsSpan(), edges );
			WriteSection( ref stream, SectionMaterialIndex, mesh.MaterialIndex.AsSpan(), faces );
			WriteSection( ref stream, SectionEdgeFlags, mesh.EdgeFlags.AsSpan(), edges );
		}

		public override void Deserialize( ref Reader reader )
		{
			ref var stream = ref reader.Stream;

			int sectionCount = stream.Read<int>();

			for ( int i = 0; i < sectionCount; i++ )
			{
				var name = stream.Read<string>();
				int byteLength = ReadLength( ref stream, stream.Length );

				switch ( name )
				{
					case "collisiontolerance" or "hammercollisionerror" when byteLength == sizeof( float ):
						CollisionTolerance = stream.Read<float>();
						break;
					case "triangulationtransform" or "hammertriangulationtransform" when byteLength == 10 * sizeof( float ):
						TriangulationTransform = new Transform( stream.Read<Vector3>(), stream.Read<Rotation>(), stream.Read<Vector3>() );
						break;
					case SectionSubdivisionDetail or "subdivisiondetail":
						ReadDetail( ref stream, stream.Position + byteLength, name == "subdivisiondetail" );
						break;
					case string section when section.StartsWith( "subdivisiondetail.", StringComparison.Ordinal ):
						throw new JsonException( $"Unsupported mesh subdivision format '{section}'" );
					case "subdivisionlevels":
						if ( SubdivisionLevels is not null ) throw new JsonException( "Duplicate subdivision levels" );
						SubdivisionLevels = ReadBytes( ref stream, byteLength );
						if ( SubdivisionLevels.AsSpan().ContainsAnyExceptInRange( (byte)0, (byte)MaxSubdivisionLevel ) )
							throw new JsonException( "Invalid mesh subdivision level" );
						break;
					case SectionTopology: Topology = ReadBytes( ref stream, byteLength ); break;
					case SectionPositions: Positions = ReadSection<Vector3>( ref stream, byteLength ); break;
					case "cornernormals": CornerNormals = ReadSection<Vector3>( ref stream, byteLength ); break;
					case "secondaryblends": SecondaryBlends = ReadSection<Color32>( ref stream, byteLength ); break;
					case SectionBlends: Blends = ReadSection<Color32>( ref stream, byteLength ); break;
					case SectionColors: Colors = ReadSection<Color32>( ref stream, byteLength ); break;
					case SectionTextureCoord: TextureCoord = ReadSection<Vector2>( ref stream, byteLength ); break;
					case SectionMaterialIndex: MaterialIndex = ReadSection<int>( ref stream, byteLength ); break;
					case SectionEdgeFlags: EdgeFlags = ReadSection<int>( ref stream, byteLength ); break;
					default: stream.Position += byteLength; break;
				}
			}
		}

		// Keep the sample layout version separate from the mesh blob. Channel identifiers
		// are permanent. New optional channels can be skipped using their byte length.
		const string SectionSubdivisionDetail = "subdivisiondetail.v1";
		enum Channel : byte { Offsets = 1, Colors = 2, Blends = 3, Segments = 4 }

		static void WriteChannel<T>( ref ByteStream stream, int face, int count, Channel channel, T[] values ) where T : unmanaged
		{
			if ( values is null ) return;
			stream.Write( face );
			stream.Write( count );
			stream.Write( (byte)channel );
			stream.Write( checked(values.Length * Unsafe.SizeOf<T>()) );
			stream.Write( values.AsSpan() );
		}

		void ReadDetail( ref ByteStream stream, int end, bool legacy )
		{
			if ( Detail is not null ) throw new JsonException( "Duplicate subdivision detail" );
			Detail = [];
			while ( stream.Position < end )
			{
				if ( end - stream.Position < 2 * sizeof( int ) + 1 )
					throw new JsonException( "Truncated subdivision record" );

				int index = stream.Read<int>();
				int count = stream.Read<int>();
				byte id = stream.Read<byte>();
				if ( index < 0 || count <= 0 ) throw new JsonException( "Invalid subdivision record" );
				if ( !Detail.TryGetValue( index, out var data ) )
					Detail.Add( index, data = new( count ) );
				else if ( data.Count != count || legacy )
					throw new JsonException( "Inconsistent subdivision record" );

				// Early editor saves used a bit mask and a fixed sequence of channels.
				if ( legacy )
				{
					if ( id is 0 or > 15 ) throw new JsonException( "Invalid subdivision channels" );
					if ( (id & 8) != 0 ) data.Segments = ReadBytes( ref stream, ReadLength( ref stream, end ) );
					if ( (id & 1) != 0 ) data.Offsets = ReadSamples<Vector3>( ref stream, count, end );
					if ( (id & 2) != 0 ) data.Colors = ReadSamples<Color32>( ref stream, count, end );
					if ( (id & 4) != 0 ) data.Blends = ReadSamples<Color32>( ref stream, count, end );
					continue;
				}

				int length = ReadLength( ref stream, end );
				switch ( (Channel)id )
				{
					case Channel.Offsets: data.Offsets = ReadSamples( ref stream, count, end, length, data.Offsets ); break;
					case Channel.Colors: data.Colors = ReadSamples( ref stream, count, end, length, data.Colors ); break;
					case Channel.Blends: data.Blends = ReadSamples( ref stream, count, end, length, data.Blends ); break;
					case Channel.Segments:
						if ( data.Segments is not null ) throw new JsonException( "Duplicate subdivision boundary" );
						data.Segments = ReadBytes( ref stream, length );
						break;
					default: stream.Position += length; break;
				}
			}
		}

		static int ReadLength( ref ByteStream stream, int end )
		{
			if ( end - stream.Position < sizeof( int ) ) throw new JsonException( "Missing section length" );
			int length = stream.Read<int>();
			if ( (uint)length > end - stream.Position ) throw new JsonException( "Invalid mesh section length" );
			return length;
		}

		static T[] ReadSamples<T>( ref ByteStream stream, int count, int end, int? declaredLength = null, T[] previous = null ) where T : unmanaged
		{
			long length = (long)count * Unsafe.SizeOf<T>();
			if ( previous is not null || length > end - stream.Position || (declaredLength.HasValue && declaredLength != length) )
				throw new JsonException( "Invalid subdivision samples" );
			return ReadSection<T>( ref stream, (int)length );
		}

		static void WriteSection<T>( ref ByteStream stream, string name, ReadOnlySpan<T> data, HalfEdgeMesh.Mesh.Slots slots ) where T : unmanaged
		{
			stream.Write( name );
			stream.Write( slots.Count * Unsafe.SizeOf<T>() );
			if ( slots.Map is null )
			{
				stream.Write( data );
				return;
			}

			for ( int i = 0; i < data.Length; i++ )
				if ( slots.Map[i] >= 0 ) stream.Write( data[i] );
		}

		static byte[] ReadBytes( ref ByteStream stream, int byteLength )
		{
			if ( byteLength <= 0 ) return Array.Empty<byte>();

			var bytes = new byte[byteLength];
			stream.Read( bytes, 0, byteLength );
			return bytes;
		}

		static T[] ReadSection<T>( ref ByteStream stream, int byteLength ) where T : unmanaged
		{
			if ( byteLength <= 0 ) return Array.Empty<T>();

			int size = Unsafe.SizeOf<T>();
			if ( byteLength % size != 0 )
				throw new JsonException( $"Mesh blob section is {byteLength} bytes, not a multiple of {typeof( T ).Name} ({size} bytes)" );

			var result = new T[byteLength / size];
			stream.Read( MemoryMarshal.AsBytes( result.AsSpan() ) );
			return result;
		}

		public byte[] ToBytes()
		{
			var stream = ByteStream.Create( 4096 );
			try
			{
				stream.Write( Version );
				var writer = new Writer { Stream = stream };
				Serialize( ref writer );
				stream = writer.Stream;
				return stream.ToArray();
			}
			finally
			{
				stream.Dispose();
			}
		}

		public static MeshBlob FromBytes( byte[] data )
		{
			var blob = new MeshBlob();
			var stream = ByteStream.CreateReader( data );
			try
			{
				int dataVersion = stream.Read<int>();
				var reader = new Reader { Stream = stream, DataVersion = dataVersion };

				if ( dataVersion < blob.Version )
					blob.Upgrade( ref reader, dataVersion );
				else
					blob.Deserialize( ref reader );
			}
			finally
			{
				stream.Dispose();
			}

			return blob;
		}
	}
}
