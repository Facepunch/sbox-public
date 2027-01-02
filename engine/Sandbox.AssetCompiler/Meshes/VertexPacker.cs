using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Borealis.Source2.Models;
using Sandbox.AssetCompiler.Sources;

namespace Sandbox.AssetCompiler.Meshes;

/// <summary>Writes vertices as their layout stores them.</summary>
static class VertexPacker
{
	public const int MaxInfluences = 8;

	/// <summary>The largest 16-bit float.</summary>
	const float MaxHalf = 65504;

	/// <param name="output">Room for all of the mesh's vertices.</param>
	public static void Pack( VertexMesh mesh, VertexLayout layout, Span<byte> output )
	{
		var offset = 0;
		foreach ( var field in layout.Fields )
		{
			Pack( mesh, field, output[offset..], layout.Stride );
			offset += field.Size;
		}
	}

	static void Pack( VertexMesh mesh, LayoutField field, Span<byte> output, int stride )
	{
		switch (field.Stream, field.Format)
		{
			case (null, ColorFormat.R32G32B32_FLOAT ):
				PackFloats( MemoryMarshal.Cast<Vector3, float>( mesh.Positions ), 3, output, stride );
				break;
			case (null, ColorFormat.R8G8B8A8_UNORM or ColorFormat.R16G16B16A16_UNORM ):
				PackWeights( mesh, output, stride );
				break;
			case (null, var format ):
				PackJoints( mesh, format, output, stride );
				break;
			case (var stream, ColorFormat.R10G10B10A2_UNORM ):
				// Without which way the texture goes across it, a tangent isn't enough
				PackFrames( stream, mesh.Find( "tangent" ) is { Components: 4 } tangents ? tangents : null, output, stride );
				break;
			case (var stream, ColorFormat.R16G16_FLOAT ):
				PackHalves( stream, output, stride );
				break;
			case (var stream, ColorFormat.R16G16_UNORM ):
				PackShorts( stream, output, stride );
				break;
			case (var stream, ColorFormat.R8G8B8A8_UNORM ):
				PackBytes( stream, output, stride );
				break;
			case ({ Type: SourceStreamType.Integer } stream, _ ):
				PackFloats( Array.ConvertAll( stream.Values, x => BitConverter.Int32BitsToSingle( (int)x ) ), stream.Components, output, stride );
				break;
			case (var stream, _ ):
				PackFloats( stream.Values, stream.Components, output, stride );
				break;
		}
	}

	static void PackFloats( ReadOnlySpan<float> values, int components, Span<byte> output, int stride )
	{
		var bytes = MemoryMarshal.AsBytes( values );
		var size = components * sizeof( float );
		for ( int from = 0, to = 0; from < bytes.Length; from += size, to += stride ) bytes.Slice( from, size ).CopyTo( output[to..] );
	}

	static void PackFrames( VertexStream normals, VertexStream tangents, Span<byte> output, int stride )
	{
		for ( int i = 0, at = 0; i < normals.Values.Length / normals.Components; i++, at += stride )
		{
			// The packing divides by its length
			System.Numerics.Vector3 normal = normals.Vector3( i );
			if ( !(normal.LengthSquared() > 0) ) normal = System.Numerics.Vector3.UnitZ;

			var packed = tangents is null
				? TangentFrame.PackOctDiamond( normal, System.Numerics.Vector3.Zero, 1 ) & 0xFFFFF
				: TangentFrame.PackOctDiamond( normal, tangents.Vector3( i ), tangents.Values[i * 4 + 3] );
			BinaryPrimitives.WriteUInt32LittleEndian( output[at..], packed );
		}
	}

	static void PackHalves( VertexStream stream, Span<byte> output, int stride )
	{
		for ( int i = 0, at = 0; i < stream.Values.Length; i += stream.Components, at += stride )
		{
			for ( var k = 0; k < Math.Min( stream.Components, 2 ); k++ )
			{
				var value = stream.Values[i + k];
				BinaryPrimitives.WriteHalfLittleEndian( output[(at + k * 2)..], float.IsNaN( value ) ? Half.Zero : (Half)Math.Clamp( value, -MaxHalf, MaxHalf ) );
			}
		}
	}

	static void PackShorts( VertexStream stream, Span<byte> output, int stride )
	{
		for ( int i = 0, at = 0; i < stream.Values.Length; i += stream.Components, at += stride )
		{
			for ( var k = 0; k < Math.Min( stream.Components, 2 ); k++ )
				BinaryPrimitives.WriteUInt16LittleEndian( output[(at + k * 2)..], (ushort)Math.Clamp( ushort.MaxValue * stream.Values[i + k], 0, ushort.MaxValue ) );
		}
	}

	static void PackBytes( VertexStream stream, Span<byte> output, int stride )
	{
		var isColor = stream.Semantic.StartsWith( "color", StringComparison.OrdinalIgnoreCase );
		for ( int i = 0, at = 0; i < stream.Values.Length; i += stream.Components, at += stride )
		{
			output.Slice( at, 4 ).Clear();
			if ( isColor ) output[at + 3] = byte.MaxValue;
			for ( var k = 0; k < Math.Min( stream.Components, 4 ); k++ ) output[at + k] = (byte)(Math.Clamp( stream.Values[i + k], 0, 1 ) * byte.MaxValue + 0.5f);
		}
	}

	/// <summary>The heaviest bone is first, and slots without one repeat the last there is, which has no weight then.</summary>
	static void PackJoints( VertexMesh mesh, ColorFormat format, Span<byte> output, int stride )
	{
		var size = mesh.Influences;
		var used = Math.Min( size, MaxInfluences );
		var slots = format == ColorFormat.R16G16_SINT ? 2 : size > 4 ? 8 : 4;
		for ( int i = 0, at = 0; i < mesh.VertexCount; i++, at += stride )
		{
			for ( var k = 0; k < slots; k++ )
			{
				var joint = mesh.Joints[(i + 1) * size - 1 - Math.Min( k, used - 1 )];
				if ( format is ColorFormat.R8G8B8A8_UINT or ColorFormat.R16G16B16A16_UINT ) output[at + k] = (byte)joint;
				else BinaryPrimitives.WriteInt16LittleEndian( output[(at + k * 2)..], (short)joint );
			}
		}
	}

	/// <summary>
	/// Bytes that add up to 255: the lighter ones are rounded, and the heaviest is what's left. The lightest bones of a vertex
	/// with too many are dropped, and the others take their weight.
	/// </summary>
	static void PackWeights( VertexMesh mesh, Span<byte> output, int stride )
	{
		var size = mesh.Influences;
		var used = Math.Min( size, MaxInfluences );
		var slots = size > 4 ? 8 : 4;
		for ( int i = 0, at = 0; i < mesh.VertexCount; i++, at += stride )
		{
			var weights = mesh.Weights.AsSpan( (i + 1) * size - used, used );
			var sum = 0f;
			foreach ( var weight in weights ) sum += Math.Max( weight, 0 );

			var left = (int)byte.MaxValue;
			for ( var k = 1; k < slots; k++ )
			{
				var weight = k < used && sum > 0 ? Math.Min( (int)MathF.Floor( 255 * Math.Max( weights[used - 1 - k], 0 ) / sum + 0.5f ), left ) : 0;
				output[at + k] = (byte)weight;
				left -= weight;
			}
			output[at] = (byte)left;
		}
	}
}
