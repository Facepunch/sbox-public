using Borealis.Vulkan;
using System.IO;
using System.Runtime.InteropServices;

namespace Borealis.Source2.Compression;

/// <summary>
/// Decodes meshoptimizer vertex and triangle index buffers (format versions 0 and 1) through the native
/// <see cref="MeshoptLibrary"/>. Compiled models use these formats without index sequences or filters.
/// </summary>
/// <remarks>
/// The native library checks the encoded length but is built without assertions. Validate buffer sizes before calling it.
/// </remarks>
public static unsafe class Meshopt
{
	static readonly delegate* unmanaged< byte*, nuint, nuint, byte*, nuint, int > decodeVertexBuffer =
		(delegate* unmanaged< byte*, nuint, nuint, byte*, nuint, int >)MeshoptLibrary.Export( "meshopt_decodeVertexBuffer" );

	static readonly delegate* unmanaged< byte*, nuint, nuint, byte*, nuint, int > decodeIndexBuffer =
		(delegate* unmanaged< byte*, nuint, nuint, byte*, nuint, int >)MeshoptLibrary.Export( "meshopt_decodeIndexBuffer" );

	static readonly delegate* unmanaged< nuint, nuint, nuint > vertexBufferBound =
		(delegate* unmanaged< nuint, nuint, nuint >)MeshoptLibrary.Export( "meshopt_encodeVertexBufferBound" );
	static readonly delegate* unmanaged< nuint, nuint, nuint > indexBufferBound =
		(delegate* unmanaged< nuint, nuint, nuint >)MeshoptLibrary.Export( "meshopt_encodeIndexBufferBound" );

	internal static long EncodedBound( int count, int stride, bool index )
	{
		if ( count < 0 ) throw new InvalidDataException( "Negative meshopt element count" );
		if ( index )
		{
			if ( stride is not (2 or 4) || count % 3 != 0 ) throw new InvalidDataException( "Invalid meshopt index layout" );
			// The descriptor has no vertex count. Allow the full index range of the declared width.
			return (long)indexBufferBound( (nuint)count, stride == 2 ? 65536u : uint.MaxValue );
		}
		if ( stride <= 0 || stride > 256 || stride % 4 != 0 ) throw new InvalidDataException( "Invalid meshopt vertex layout" );
		return (long)vertexBufferBound( (nuint)count, (nuint)stride );
	}

	static readonly nint ZoneVertices = Marshal.StringToCoTaskMemUTF8( "Meshopt Decode Vertices" );
	static readonly nint ZoneIndices = Marshal.StringToCoTaskMemUTF8( "Meshopt Decode Indices" );

	/// <summary>Profiler zones around each buffer's decode (profile scopes in the engine), on whichever thread reads the model; null for none.</summary>
	internal static IDeviceProfiler Profiler { get; set; }

	/// <summary>
	/// Decode <paramref name="count"/> vertices of <paramref name="stride"/> bytes (a multiple of 4, at most 256).
	/// </summary>
	public static byte[] DecodeVertexBuffer( ReadOnlySpan<byte> source, int count, int stride )
	{
		if ( stride <= 0 || stride > 256 || stride % 4 != 0 ) throw new InvalidDataException( $"Vertex size {stride} can't be meshopt encoded" );
		if ( count < 0 ) throw new InvalidDataException( $"{count} vertices" );
		if ( source.Length < 1 ) throw new InvalidDataException( "Empty meshopt vertex buffer" );
		if ( (source[0] & 0xF0) != 0xA0 ) throw new InvalidDataException( $"Not a meshopt vertex buffer (header {source[0]:X2})" );

		// Every byte is written on success
		var output = GC.AllocateUninitializedArray<byte>( checked(count * stride) );
		int result;
		var profiler = Profiler;
		profiler?.BeginZone( ZoneVertices, 0x40A0FFFF );
		fixed ( byte* destination = output )
		fixed ( byte* encoded = source )
			result = decodeVertexBuffer( destination, (nuint)count, (nuint)stride, encoded, (nuint)source.Length );
		profiler?.EndZone();

		if ( result != 0 ) throw Failed( "vertex", source[0], result );
		return output;
	}

	/// <summary>
	/// Decode a triangle list of <paramref name="count"/> indices, each <paramref name="indexSize"/> bytes (2 or 4).
	/// </summary>
	public static byte[] DecodeIndexBuffer( ReadOnlySpan<byte> source, int count, int indexSize )
	{
		if ( count < 0 || count % 3 != 0 ) throw new InvalidDataException( $"Meshopt index buffers hold triangles; {count} indices isn't" );
		if ( indexSize is not (2 or 4) ) throw new InvalidDataException( $"Index size {indexSize} can't be meshopt encoded" );
		if ( source.Length < 1 ) throw new InvalidDataException( "Empty meshopt index buffer" );
		if ( (source[0] & 0xF0) != 0xE0 ) throw new InvalidDataException( $"Not a meshopt index buffer (header {source[0]:X2})" );

		var output = GC.AllocateUninitializedArray<byte>( checked(count * indexSize) );
		int result;
		var profiler = Profiler;
		profiler?.BeginZone( ZoneIndices, 0x40A0FFFF );
		fixed ( byte* destination = output )
		fixed ( byte* encoded = source )
			result = decodeIndexBuffer( destination, (nuint)count, (nuint)indexSize, encoded, (nuint)source.Length );
		profiler?.EndZone();

		if ( result != 0 ) throw Failed( "index", source[0], result );
		return output;
	}

	static InvalidDataException Failed( string kind, byte header, int result ) => result switch
	{
		-1 => new InvalidDataException( $"Meshopt {kind} codec version {header & 0x0F} isn't supported" ),
		-2 => new InvalidDataException( $"Meshopt {kind} buffer is truncated or malformed" ),
		-3 => new InvalidDataException( $"Meshopt {kind} buffer has data past its end" ),
		_ => new InvalidDataException( $"Meshopt {kind} buffer didn't decode ({result})" ),
	};
}
