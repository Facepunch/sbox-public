using System.IO;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sandbox;

public partial class TerrainStorage
{
	// The control map of the biggest terrain
	private const int MaxMapSize = MaxResolution * MaxResolution * sizeof( uint );

	/// <summary>Inflate a stored map directly into its final array. Older assets can have an inaccurate element count.</summary>
	internal static T[] DecompressMap<T>( byte[] compressed, int count ) where T : unmanaged
	{
		// Only trust plausible sizes for the initial allocation. Deflate expands at most 1032 times.
		var size = (long)count * Unsafe.SizeOf<T>();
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
	/// Both whole maps, as terrains had them before they were in regions. They're read, and written as they were for copies, but
	/// never made any more.
	/// </summary>
	private sealed class TerrainMapBlob : BlobData
	{
		/// <summary>The data this should be, which wasn't found.</summary>
		public Guid? Lost { get; init; }
		internal override Guid? MissingId => Lost;
		internal override byte[] MissingData => _unread;
		private byte[] _unread;

		public Guid? Id => StoredId;

		/// <summary>
		/// These as if they were missing, when they can't be read. What refers to them does so still, and finds them if they're put right. Copies
		/// have their data too, as there may be nowhere else to find it.
		/// </summary>
		public TerrainMapBlob Unread() => new() { Lost = Id ?? BlobDataSerializer.DeriveContentGuid( PendingData ), _unread = PendingData };

		// 1 has each map deflated. 2 has them in tiles (TerrainMapTiles). Either is as good as the other, so it's whichever it has
		public override int Version => PendingData is { } data ? BitConverter.ToInt32( data ) : 2;
		private protected override int OldestKeptVersion => 1;
		private protected override bool RefusesDamaged => true;
		private protected override bool HashesContent => true;

		// Every terrain asset loads at startup, but only the ones a scene uses need their maps
		protected override bool LoadOnDemand => true;

		/// <summary>Maps that are deflated already, each <paramref name="length"/> elements once they're inflated.</summary>
		public static TerrainMapBlob FromCompressed( byte[] heightMap, byte[] splatMap, int length )
		{
			var stream = ByteStream.Create( heightMap.Length + splatMap.Length + 64 );
			try
			{
				stream.Write( 1 ); // version
				stream.Write( 2 ); // map_count
				WriteMap( ref stream, "heightmap", sizeof( ushort ), length, heightMap );
				WriteMap( ref stream, "splatmap", sizeof( uint ), length, splatMap );

				var blob = new TerrainMapBlob();
				if ( !blob.TryDeferLoad( stream.ToArray() ) )
					throw new InvalidOperationException( "TerrainMapBlob always loads on demand" );

				return blob;
			}
			finally
			{
				stream.Dispose();
			}
		}

		static void WriteMap( ref ByteStream stream, string name, byte elementSize, int length, byte[] compressed )
		{
			stream.Write( name );
			stream.Write( elementSize );
			stream.Write( length );
			stream.Write( compressed.Length );
			stream.Write( compressed );
		}

		private (ArraySegment<byte> Data, int Count) _heights, _control;

		// The id of an old file's data can't tell if it's damaged. If this can't find both maps, they're missing rather than flat
		protected override void ReadSummary( ref Reader reader )
		{
			for ( int maps = reader.Stream.Read<int>(); maps > 0; maps-- )
			{
				var name = reader.Stream.Read<string>();
				reader.Stream.Read<byte>(); // elementSize
				int count = reader.Stream.Read<int>(), length = reader.Stream.Read<int>(), start = reader.Stream.Position;
				if ( count < 0 || length < 0 || length > PendingData.Length - start )
					throw new InvalidDataException( "Terrain maps are cut short" );

				var map = (new ArraySegment<byte>( PendingData, start, length ), count);
				if ( name == "heightmap" ) _heights = map;
				else if ( name == "splatmap" ) _control = map;
				reader.Stream.Position = start + length;
			}

			if ( _heights.Data.Array is null || _control.Data.Array is null )
				throw new InvalidDataException( "Terrain has no heightmap or splatmap" );
		}

		/// <summary>Unpack the maps. Nothing keeps them. They're empty if they're missing.</summary>
		public (ushort[] Heights, uint[] Control) Read( int resolution ) => PendingData is null ? ([], []) : (Load<ushort>( _heights, resolution ), Load<uint>( _control, resolution ));

		/// <summary>
		/// How big a terrain with these is, a side, if a file says it's <paramref name="resolution"/>. They're only unpacked to see if that isn't how big
		/// they say they are.
		/// </summary>
		public int FindResolution( int resolution )
		{
			if ( PendingData is null || (IsSize( _heights.Count, resolution ) && IsSize( _control.Count, resolution )) ) return resolution;

			try
			{
				int heights = Unpack<ushort>( _heights ).Length, side = (int)Math.Sqrt( heights );
				return !IsSize( heights, resolution ) && side * side == heights && IsSize( Unpack<uint>( _control ).Length, side ) ? side : resolution;
			}
			catch ( Exception )
			{
				// Reading them says what's wrong
				return resolution;
			}
		}

		// The first terrains were a texel wider
		private static bool IsSize( int texels, int resolution ) => texels == resolution * resolution || texels == (resolution + 1) * (resolution + 1);

		private static T[] Unpack<T>( (ArraySegment<byte> Data, int Count) map ) where T : unmanaged
		{
			var stored = map.Data.ToArray();
			return TerrainMapTiles<T>.IsTiled( stored ) ? new TerrainMapTiles<T>( stored, 0, stored.Length ).ToArray() : DecompressMap<T>( stored, map.Count );
		}

		private static T[] Load<T>( (ArraySegment<byte> Data, int Count) map, int resolution ) where T : unmanaged
		{
			// One that's damaged can still inflate, to less. The count can be wrong when nothing else is, but then it's the terrain's size. If there's
			// more than the terrain has room for, some would be lost
			var texels = Unpack<T>( map );
			bool isAll = IsSize( texels.Length, resolution ) || (texels.Length == map.Count && texels.Length < resolution * resolution);
			return isAll ? texels : throw new InvalidDataException( $"Terrain map has {texels.Length} texels, not its {map.Count} or the terrain's {resolution} x {resolution}" );
		}

		// It's only ever its stored bytes
		public override void Serialize( ref Writer writer ) => throw new NotSupportedException();
		public override void Deserialize( ref Reader reader ) => throw new NotSupportedException();

		// For the JSON upgraders too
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
