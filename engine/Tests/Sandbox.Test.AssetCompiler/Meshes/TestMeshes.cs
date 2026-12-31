using Borealis.Source2.Models;
using Sandbox.AssetCompiler;
using Sandbox.AssetCompiler.Meshes;

namespace TestAssetCompiler;

/// <summary>Compiles meshes outside of a model, and reads the vertices of what that makes.</summary>
static class TestMeshes
{
	sealed class Compiler( Action<CompileContext> compile ) : TypeCompiler
	{
		public override string Identifier => "CompileModel";
		public override string Extension => "vmdl";
		public override IReadOnlyList<(string, uint)> Versions => [("Model Version", 1)];
		public override void Compile( CompileContext context ) => compile( context );
	}

	/// <summary>Materials aren't there, so meshes keep everything they have. Warnings about that aren't among those given.</summary>
	public static CompiledMesh Compile( MeshDescription description, List<string> warnings = null )
	{
		using var content = new TestContent();
		content.Write( "models/thing.vmdl", "" );
		CompiledMesh made = null;
		var session = content.Compile( content.FullPath( "models/thing.vmdl" ), null, new Compiler( context => made = new MeshCompiler( context ).Compile( description ) ) );
		if ( session.Messages.FirstOrDefault( x => x.Severity == CompileSeverity.Error ) is { } error ) throw new CompileException( error.Text );
		warnings?.AddRange( session.Messages.Select( x => x.Text ).Where( x => !x.Contains( "material" ) ) );
		return made;
	}

	public sealed record Draw( string Material, Vector3[] Positions, uint[] Indices, Dictionary<string, (ColorFormat Format, byte[][] Values)> Fields )
	{
		/// <summary>Twice the area of a triangle, in the direction it faces.</summary>
		public Vector3 Facing( int triangle )
		{
			var (a, b, c) = (Positions[Indices[triangle * 3]], Positions[Indices[triangle * 3 + 1]], Positions[Indices[triangle * 3 + 2]]);
			return Vector3.Cross( b - a, c - a );
		}

		public float[][] Floats( string field ) => Array.ConvertAll( Fields[field].Values, x => System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>( x ).ToArray() );
	}

	/// <summary>Each draw of a mesh with the vertices of the buffer it's in.</summary>
	public static Draw[] Read( CompiledMesh mesh )
	{
		var block = mesh.Buffers;
		var draws = mesh.Data.GetArray( "m_sceneObjects" ) is [var scene] ? scene.GetArray( "m_drawCalls" ) : [];
		return [.. draws.Select( draw =>
		{
			var buffer = draw.Get( "m_indexBuffer" ).GetInt( "m_hBuffer" );
			var (vertices, vertexCount, stride, header) = Buffer( 0, buffer );
			var (indices, indexCount, size, _) = Buffer( 8, buffer );
			var fields = new Dictionary<string, (ColorFormat, byte[][])>( StringComparer.OrdinalIgnoreCase );
			var table = Pointer( header + 8 );
			var starts = Enumerable.Range( 0, Int( header + 12 ) ).Select( i => table + i * 56 ).ToArray();
			for ( var i = 0; i < starts.Length; i++ )
			{
				var name = System.Text.Encoding.ASCII.GetString( block, starts[i], 32 ).TrimEnd( '\0' );
				var (from, to) = (Int( starts[i] + 40 ), i + 1 < starts.Length ? Int( starts[i + 1] + 40 ) : stride);
				fields[$"{name}{Int( starts[i] + 32 )}"] = ((ColorFormat)Int( starts[i] + 36 ), [.. Enumerable.Range( 0, vertexCount ).Select( x => vertices[(x * stride + from)..(x * stride + to)] )]);
			}
			var numbers = Enumerable.Range( 0, indexCount ).Select( i => size == 2 ? BitConverter.ToUInt16( indices, i * 2 ) : BitConverter.ToUInt32( indices, i * 4 ) ).ToArray();
			var positions = Array.ConvertAll( fields["position0"].Item2, x => new Vector3( BitConverter.ToSingle( x, 0 ), BitConverter.ToSingle( x, 4 ), BitConverter.ToSingle( x, 8 ) ) );
			return new Draw( draw.GetString( "m_material" ), positions, numbers[draw.GetInt( "m_nStartIndex" )..(draw.GetInt( "m_nStartIndex" ) + draw.GetInt( "m_nIndexCount" ))], fields );
		} )];

		int Int( int at ) => BitConverter.ToInt32( block, at );
		int Pointer( int at ) => at + Int( at );

		(byte[] Data, int Count, int Stride, int Header) Buffer( int list, int index )
		{
			var at = Pointer( list ) + index * 24;
			var (count, stride) = (Int( at ), Int( at + 4 ));
			var data = block[Pointer( at + 16 )..(Pointer( at + 16 ) + Int( at + 20 ))];
			if ( data.Length == count * stride ) return (data, count, stride, at);
			if ( list == 0 ) return (MeshoptDecoder.Vertices( data, count, stride ), count, stride, at);
			var indices = MeshoptDecoder.Triangles( data, count );
			return ([.. indices.SelectMany( x => stride == 2 ? BitConverter.GetBytes( (ushort)x ) : BitConverter.GetBytes( x ) )], count, stride, at);
		}
	}
}
