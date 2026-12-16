using Borealis.Source2.Compression;
using Borealis.Source2.Resources;
using System.Buffers;
using System.IO;
using System.Linq;

namespace Borealis.Source2.Models;

public sealed partial class ModelFile
{
	// Buffer descriptors carry either inline bytes or a reference to a separate payload block.
	static (MeshVertexBuffer[], MeshIndexBuffer[]) ReadMeshBuffers( ResourceFile file, IReadOnlyList<(string Type, int Offset, int Size)> blocks,
		Dictionary<string, object> mesh, string name, Reread reread )
	{
		(int Count, int Stride, byte[] Bytes, Func<byte[]> Again) Read( Dictionary<string, object> descriptor, bool index )
		{
			int count = (int)Kv.Number( descriptor.Get( "m_nElementCount" ) );
			int stride = (int)Kv.Number( descriptor.Get( "m_nElementSizeInBytes" ) );
			if ( descriptor.Get( "m_pData" ) is byte[] bytes )
			{
				if ( bytes.Length != checked(count * stride) ) throw new InvalidDataException( $"Invalid inline buffer length in {name}" );
				return (count, stride, bytes, null);
			}
			var (offset, length) = BlockRange( blocks, descriptor.Get( "m_nBlockIndex" ), index ? "MIDX" : "MVTX", name );
			bool compressed = descriptor.Get( "m_bMeshoptCompressed" ) is true;
			bool zstd = descriptor.Get( "m_bCompressedZSTD" ) is true;
			if ( descriptor.Get( "m_bMeshoptIndexSequence" ) is true ) throw new InvalidDataException( $"Unsupported index sequence in {name}" );

			var payload = new SplitBuffer( count, stride, offset, length, index, compressed, zstd );
			return (count, stride, payload.Decode( file.Data ), payload.Reload( reread ));
		}

		var vertices = Kv.Objects( mesh.Get( "m_vertexBuffers" ) ).Select( v =>
		{
			var b = Read( v, false );
			var fields = Kv.Objects( v.Get( "m_inputLayoutFields" ) ).Select( f =>
			{
				var slotType = f.Get( "m_nSlotType" );
				var perInstance = slotType is "RENDER_SLOT_PER_INSTANCE" || Kv.Number( slotType ) == 1;
				var semantic = f["m_pSemanticName"] is byte[] text ? VertexField.SemanticName( text.AsSpan().TrimEnd( (byte)0 ) ) : VertexField.SemanticName( (string)f["m_pSemanticName"] );
				return new VertexField( semantic, (int)Kv.Number( f.Get( "m_nSemanticIndex" ) ), (ColorFormat)(int)Kv.Number( f.Get( "m_Format" ) ),
					(int)Kv.Number( f.Get( "m_nOffset" ) ), (int)Kv.Number( f.Get( "m_nSlot" ) ), perInstance, (int)Kv.Number( f.Get( "m_nInstanceStepRate" ) ) );
			} ).ToArray();
			return new MeshVertexBuffer( b.Count, b.Stride, fields, b.Bytes ) { Again = b.Again };
		} ).ToArray();
		var indices = Kv.Objects( mesh.Get( "m_indexBuffers" ) ).Select( v =>
		{
			var b = Read( v, true );
			return new MeshIndexBuffer( b.Count, b.Stride, b.Bytes ) { Again = b.Again };
		} ).ToArray();
		return (vertices, indices);
	}

	readonly record struct SplitBuffer( int count, int stride, int offset, int length, bool index, bool compressed, bool zstd )
	{
		public Func<byte[]> Reload( Reread file )
		{
			if ( file is null ) return null;
			var buffer = this;
			return () => buffer.Decode( file.Bytes() );
		}

		public byte[] Decode( byte[] bytes )
		{
			var size = checked(count * stride);
			ReadOnlySpan<byte> data = bytes.AsSpan( offset, length );
			if ( zstd )
			{
				var capacity = Zstd.FrameContentSize( data );
				var limit = compressed ? Meshopt.EncodedBound( count, stride, index ) : size;
				if ( capacity > limit ) throw new InvalidDataException( "Zstandard frame exceeds the split buffer bound" );
				var length = checked((int)(capacity < 0 ? limit : capacity));
				if ( compressed )
				{
					// The meshopt stream is scratch: unpacked into a pooled array, garbage only the decoded buffer leaves
					var unpacked = ArrayPool<byte>.Shared.Rent( length );
					try
					{
						var stream = unpacked.AsSpan( 0, Zstd.Decompress( data, unpacked.AsSpan( 0, length ) ) );
						return Decode( stream );
					}
					finally
					{
						ArrayPool<byte>.Shared.Return( unpacked );
					}
				}

				var decoded = GC.AllocateUninitializedArray<byte>( length );
				var written = Zstd.Decompress( data, decoded );
				if ( written == size && written == decoded.Length ) return decoded;
				data = decoded.AsSpan( 0, written );
			}
			if ( compressed ) return Decode( data );
			if ( data.Length != size ) throw new InvalidDataException( "Invalid split buffer length" );
			return data.ToArray();
		}

		byte[] Decode( ReadOnlySpan<byte> stream ) => index ? Meshopt.DecodeIndexBuffer( stream, count, stride ) : Meshopt.DecodeVertexBuffer( stream, count, stride );
	}
}
