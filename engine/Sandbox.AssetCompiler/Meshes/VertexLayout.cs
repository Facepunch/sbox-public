using Borealis.Source2.Models;
using Sandbox.AssetCompiler.Sources;

namespace Sandbox.AssetCompiler.Meshes;

/// <param name="Semantic">The name and index the GPU matches it by.</param>
/// <param name="Stream">Where it comes from, or null for the position, bones and weights.</param>
sealed record LayoutField( string Semantic, int Index, ColorFormat Format, VertexStream Stream )
{
	public int Size => Format switch
	{
		ColorFormat.R32G32B32A32_FLOAT or ColorFormat.R32G32B32A32_UINT => 16,
		ColorFormat.R32G32B32_FLOAT => 12,
		ColorFormat.R32G32_FLOAT or ColorFormat.R16G16B16A16_SINT or ColorFormat.R16G16B16A16_UINT or ColorFormat.R16G16B16A16_UNORM => 8,
		_ => 4,
	};
}

/// <summary>What a vertex of a mesh is stored as: what its material's shader reads, in the mesh's own order.</summary>
sealed class VertexLayout
{
	const int MaxFields = 16;

	/// <summary>
	/// What shaders call the streams meshes have by other names. Those the engine makes itself are bound whether or not the
	/// material says it reads them.
	/// </summary>
	static readonly (string Shader, string Semantic, int Index)[] shaderNames =
	[
		("posxyz", "position", 0),
		("normal", "normal", 0),
		("optionallycompressedtangentframe", "normal", 0),
		("lowprecisionuv", "texcoord", 0),
		("lowprecisionuv1", "texcoord", 1),
		("lowprecisionuv2", "texcoord", 2),
		("lowprecisionuv3", "texcoord", 3),
		("tangentu_signv", "tangent", 0),
		("color", "color", 0),
		("blendweight", "blendweights", 0),
		("blendindices", "blendindices", 0),
		("LightmapUVW", "texcoord", 3),
	];

	/// <summary>Streams the engine makes itself, and the texture coordinate or colour they're read as.</summary>
	static readonly (string Semantic, string Slot, int Index)[] engineStreams =
	[
		("PerVertexLighting", "color", 1),
		("curvature", "texcoord", 2),
		("LightmapUV", "texcoord", 3),
		("bentnormal", "texcoord", 3),
		("PropWorldOrigin", "texcoord", 6),
	];

	public IReadOnlyList<LayoutField> Fields { get; }

	public int Stride { get; }

	/// <summary>Normals and tangents share four bytes.</summary>
	public bool HasPackedFrame { get; }

	/// <summary>It's as the material needs it, rather than a guess because that couldn't be read.</summary>
	public bool IsMatched { get; }

	VertexLayout( IReadOnlyList<LayoutField> fields, bool hasPackedFrame, bool isMatched )
	{
		Fields = fields;
		Stride = fields.Sum( x => x.Size );
		HasPackedFrame = hasPackedFrame;
		IsMatched = isMatched;
	}

	/// <summary>Whether it stores a stream the mesh calls this.</summary>
	public bool Has( string semantic ) => Fields.Any( x => x.Stream is not null && Is( x.Stream.Semantic, semantic ) );

	/// <summary>Whether vertices of both can be in one buffer.</summary>
	public bool Equals( VertexLayout other ) =>
		HasPackedFrame == other.HasPackedFrame && Fields.Count == other.Fields.Count && Fields.Zip( other.Fields ).All( x => (x.First.Semantic, x.First.Index, x.First.Format) == (x.Second.Semantic, x.Second.Index, x.Second.Format) );

	/// <param name="signature">What the material reads, or null to keep everything.</param>
	/// <param name="full">Stores floats as they are, apart from bones and weights.</param>
	public static VertexLayout Create( VertexMesh mesh, VertexSignature signature, bool full, Action<string> warning )
	{
		var fields = new List<LayoutField> { new( "position", 0, ColorFormat.R32G32B32_FLOAT, null ) };
		var packed = false;
		foreach ( var stream in mesh.Streams.Where( x => !Is( x.Semantic, "curvature" ) ) ) Add( stream );

		if ( mesh.Influences > 0 ) fields.Add( new( "blendindices", 0, JointFormat( mesh ), null ) );

		// A single bone has all the weight
		if ( mesh.Influences > 1 ) fields.Add( new( "blendweights", 0, mesh.Influences > 4 ? ColorFormat.R16G16B16A16_UNORM : ColorFormat.R8G8B8A8_UNORM, null ) );

		foreach ( var stream in mesh.Streams.Where( x => Is( x.Semantic, "curvature" ) ) ) Add( stream );
		if ( signature is not null ) fields = Match( fields, signature, warning );
		return new( fields, packed, signature is not null );

		void Add( VertexStream stream )
		{
			var (semantic, index) = Name( stream );
			packed |= !full && Is( semantic, "normal" );
			if ( FormatOf( stream, semantic, index, full, packed ) is var format and not ColorFormat.Unknown ) fields.Add( new( semantic, index, format, stream ) );
		}
	}

	static bool Is( string a, string b ) => string.Equals( a, b, StringComparison.OrdinalIgnoreCase );

	/// <summary>A digit at the end of a stream's name is which one of them it is.</summary>
	static (string, int) Name( VertexStream stream ) =>
		stream.Semantic.Length > 1 && char.IsAsciiDigit( stream.Semantic[^1] ) ? (stream.Semantic[..^1], stream.Semantic[^1] - '0') : (stream.Semantic, stream.Index);

	static ColorFormat FormatOf( VertexStream stream, string semantic, int index, bool full, bool packedFrame )
	{
		var floats = stream.Components switch
		{
			1 => ColorFormat.R32_FLOAT,
			2 => ColorFormat.R32G32_FLOAT,
			3 => ColorFormat.R32G32B32_FLOAT,
			4 => ColorFormat.R32G32B32A32_FLOAT,
			_ => ColorFormat.Unknown,
		};
		if ( Is( semantic, "LightmapUV" ) ) return ColorFormat.R16G16_UNORM;
		if ( full || stream.FullPrecision ) return floats;
		if ( Is( semantic, "normal" ) ) return ColorFormat.R10G10B10A2_UNORM;
		if ( Is( semantic, "tangent" ) ) return packedFrame ? ColorFormat.Unknown : floats;
		if ( Is( semantic, "PerVertexLighting" ) || Is( semantic, "VertexPaintTintColor" ) ) return ColorFormat.R8G8B8A8_UNORM;
		if ( index <= 1 && (Is( semantic, "color" ) || Is( semantic, "VertexPaintBlendParams" )) ) return ColorFormat.R8G8B8A8_UNORM;
		if ( index <= 3 && Is( semantic, "texcoord" ) ) return ColorFormat.R16G16_FLOAT;
		return floats;
	}

	static ColorFormat JointFormat( VertexMesh mesh )
	{
		var size = mesh.Influences;
		var used = Math.Min( size, VertexPacker.MaxInfluences );
		var most = 0;
		for ( var i = size - used; i < mesh.Joints.Length; i++ )
		{
			if ( i % size >= size - used ) most = Math.Max( most, mesh.Joints[i] );
		}
		// Source 2 packs eight indices into a ushort4 or uint4 and eight byte weights into a ushort4.
		if ( most <= byte.MaxValue ) return size > 4 ? ColorFormat.R16G16B16A16_UINT : ColorFormat.R8G8B8A8_UINT;
		if ( most > short.MaxValue ) throw new CompileException( $"The mesh is skinned to {most + 1} bones, and can't be to more than {short.MaxValue + 1}" );
		if ( size > 4 ) return ColorFormat.R32G32B32A32_UINT;
		return size > 2 ? ColorFormat.R16G16B16A16_SINT : ColorFormat.R16G16_SINT;
	}

	/// <summary>Keeps the fields the material reads, named as it names them.</summary>
	static List<LayoutField> Match( List<LayoutField> fields, VertexSignature signature, Action<string> warning )
	{
		var claims = new VertexInput[fields.Count];
		var matched = new LayoutField[fields.Count];
		var count = 0;
		foreach ( var input in signature.Inputs )
		{
			if ( input.Semantic.Length == 0 || count == MaxFields || engineStreams.Any( x => Is( x.Semantic, input.Semantic ) ) ) continue;

			var (semantic, index) = ContentName( input.Semantic );
			var found = fields.FindIndex( x => x.Index == index && Is( x.Semantic, semantic ) );
			if ( found < 0 ) continue;
			if ( claims[found] is { } other )
			{
				warning( $"The material reads {semantic}{index} of the mesh as both {other.Name} and {input.Name}: {input.Name} gets nothing" );
				continue;
			}
			claims[found] = input;
			matched[found] = fields[found] with { Semantic = input.Slot, Index = input.SlotIndex };
			count++;
		}

		for ( var i = 0; i < fields.Count && count < MaxFields; i++ )
		{
			var (_, slot, index) = engineStreams.FirstOrDefault( x => Is( x.Semantic, fields[i].Semantic ) );
			if ( slot is null || matched[i] is not null ) continue;
			if ( matched.Any( x => x is not null && x.Index == index && Is( x.Semantic, slot ) ) )
			{
				warning( $"The material reads something else where the mesh's {fields[i].Semantic} would be ({slot}{index}), so it's left out" );
				continue;
			}
			matched[i] = fields[i] with { Semantic = slot, Index = index };
			count++;
		}
		return [.. matched.Where( x => x is not null )];
	}

	static (string, int) ContentName( string input )
	{
		foreach ( var (shader, semantic, index) in shaderNames )
		{
			if ( Is( shader, input ) ) return (semantic, index);
		}
		return char.IsAsciiDigit( input[^1] ) ? (input[..^1], input[^1] - '0') : (input, 0);
	}
}
