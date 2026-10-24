using Sandbox.Hashing;
using Sandbox.Network;
using System.Buffers;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace Sandbox;

/// <summary>
/// Owns the data captured from a scene. Materialization only reads detached bytes and strings;
/// scene callbacks, sync tables and blob serializers have already run on the main thread.
/// </summary>
internal sealed class SnapshotCapture
{
	internal SnapshotMsg Snapshot = SnapshotMsg.Create();
	internal Func<SnapshotBaseline> ReadBaseline;

	// Shared by all recipients of a resync. Each capture adds only its own visible objects.
	sealed record SceneData( Lazy<string> Json, BlobDataSerializer.CapturedBlob[] Blobs, List<string> Sources )
	{
		internal readonly Lazy<byte[]> Packed = new( () => BlobDataSerializer.PackBlobs( Blobs ) );
	}

	SceneData scene;
	BlobDataSerializer.CapturedBlob[] objectBlobs;
	Dictionary<byte[], Lazy<byte[]>> deferred;

	internal void DeferStrings( byte[] data, List<(int Offset, string Text)> strings )
	{
		(deferred ??= new()).Add( data, new Lazy<byte[]>( () =>
		{
			var buffer = new ArrayBufferWriter<byte>( data.Length + strings.Sum( s => s.Text.Length ) );
			using var writer = new Utf8JsonWriter( buffer );
			int start = 0;
			foreach ( var (offset, text) in strings )
			{
				buffer.Write( data.AsSpan( start, offset - start ) );
				writer.Reset( buffer );
				writer.WriteStringValue( text );
				writer.Flush();
				start = offset + 2;
			}
			buffer.Write( data.AsSpan( start ) );
			return buffer.WrittenSpan.ToArray();
		} ) );
	}

	internal SnapshotCapture( SnapshotCapture shared = null )
	{
		scene = shared?.scene;
	}

	internal void CaptureScene( byte[] data, BlobDataSerializer.BlobContext blobs )
	{
		Lazy<byte[]> expanded = null;
		deferred?.Remove( data, out expanded );
		var json = new Lazy<string>( () => Encoding.UTF8.GetString( expanded?.Value ?? data ) );
		scene = new SceneData( json, blobs.Detach(), blobs.Sources );
	}

	// The scene can be shared by several resyncs. Visible objects and the files they
	// reference belong to one recipient only.
	internal void CaptureObjectBlobs( BlobDataSerializer.BlobContext blobs )
	{
		objectBlobs = blobs.Detach();
		Snapshot.BlobSources = blobs.Sources.Count == 0 ? scene.Sources : scene.Sources.Union( blobs.Sources ).ToList();
	}

	internal byte[][] Encode<T>( BytePack serializer, Func<SnapshotMsg, T> envelope, NetFlags flags, string peer = null )
	{
		var stream = ByteStream.Create( 1024 );
		try
		{
			stream.Write( InternalMessageType.Packed );
			serializer.SerializeTo( ref stream, envelope( Materialize() ) );
			var message = stream.ToSpan();
			Connection.RecordSentSnapshot( message, peer );
			var encoded = Connection.EncodeSnapshot( message, ReadBaseline?.Invoke(), count: false );
			if ( (flags & NetFlags.Reliable) == 0 || encoded.Length <= Connection.MaxChunkSize )
				return [encoded];

			// Keep the full message for a possible relay and split direct sends on this worker.
			var chunks = Connection.CreatePackets( encoded, flags );
			var result = new byte[chunks.Length + 1][];
			result[0] = encoded;
			chunks.CopyTo( result, 1 );
			return result;
		}
		finally
		{
			stream.Dispose();
		}
	}

	internal SnapshotMsg Materialize()
	{
		var result = Snapshot;
		if ( deferred is { Count: > 0 } )
		{
			var objects = new List<object>( Snapshot.NetworkObjects );
			for ( int i = 0; i < objects.Count; i++ )
			{
				var create = (ObjectCreateMsg)objects[i];
				if ( deferred.TryGetValue( create.JsonData, out var expanded ) )
					objects[i] = create with { JsonData = expanded.Value };
			}
			result = result with { NetworkObjects = objects };
		}
		result.SceneData = scene.Json.Value;
		result.BlobData = objectBlobs is { Length: > 0 }
			? BlobDataSerializer.PackBlobs( scene.Blobs.UnionBy( objectBlobs, b => b.Id ).ToArray() )
			: scene.Packed.Value;
		return result;
	}
}

/// <summary>
/// Immutable scene bytes shared by the host and a joiner. Zstandard can copy any
/// matching run from here, including when objects have moved or been deleted.
/// </summary>
internal sealed class SnapshotBaseline
{
	internal const int WindowLog = 23;
	readonly byte[] data;
	internal int Length => data.Length;
	internal ulong Hash { get; }

	internal SnapshotBaseline( byte[] bytes )
	{
		data = bytes;
		Hash = XxHash3.HashToUInt64( bytes );
	}

	internal ZstandardDictionary CreateDictionary( int level = 0 ) => ZstandardDictionary.Create( data, level );

	// Capture only the local mount and path. The worker never touches a live SceneFile.
	// Zstd accepts arbitrary bytes, so a bounded prefix of the compiled scene works
	// without parsing its JSON or reading an entire large terrain blob.
	internal static Func<SnapshotBaseline> Reader( SceneFile scene, ulong? expectedHash = null )
	{
		if ( expectedHash == 0 || string.IsNullOrEmpty( scene?.ResourcePath ) || FileSystem.Mounted is not { } files )
			return null;

		var path = scene.ResourcePath + "_c";
		return () =>
		{
			try
			{
				if ( !files.FileExists( path ) ) return null;
				using var stream = files.OpenRead( path );
				var size = (int)Math.Min( stream.Length, 1 << WindowLog );
				if ( size < 16 * 1024 ) return null;

				var bytes = new byte[size];
				stream.ReadExactly( bytes );
				var baseline = new SnapshotBaseline( bytes );
				if ( baseline.Hash == 0 || (expectedHash.HasValue && baseline.Hash != expectedHash) ) return null;
				return baseline;
			}
			catch ( Exception )
			{
				// The file may have been unmounted or replaced since capture.
				return null;
			}
		};
	}
}
