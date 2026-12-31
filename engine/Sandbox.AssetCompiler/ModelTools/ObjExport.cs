using System.Globalization;
using System.Text;
using Sandbox.AssetCompiler.Sources;

namespace Sandbox.AssetCompiler.ModelTools;

/// <summary>
/// Writes meshes as an OBJ file, each a group whose materials are named by their paths. Y is up, as everything has it in
/// these. There's no material library, and nowhere for colours.
/// </summary>
static class ObjExport
{
	public static void Write( Stream stream, IReadOnlyList<SourceMesh> meshes )
	{
		using var writer = new StreamWriter( stream, new UTF8Encoding( false ), leaveOpen: true ) { NewLine = "\n" };
		writer.WriteLine( "# OBJ" );

		// Numbers go on from one mesh to the next, and start at 1
		var (firstPosition, firstCoordinate, firstNormal) = (1, 1, 1);
		foreach ( var mesh in meshes )
		{
			writer.WriteLine();
			writer.WriteLine( $"g {NameOf( mesh )}" );
			foreach ( var position in mesh.Positions ) Line( $"v {position.y} {position.z} {position.x}" );

			var coordinates = MeshExport.Stream( mesh, "texcoord", 2 );
			for ( var i = 0; i < coordinates?.Values.Length; i += 2 ) Line( $"vt {coordinates.Values[i]} {1 - coordinates.Values[i + 1]}" );
			var normals = MeshExport.Stream( mesh, "normal", 3 );
			for ( var i = 0; i < normals?.Values.Length; i += 3 ) Line( $"vn {normals.Values[i + 1]} {normals.Values[i + 2]} {normals.Values[i]}" );

			var starts = new int[mesh.FaceSizes.Length];
			for ( var face = 1; face < starts.Length; face++ ) starts[face] = starts[face - 1] + mesh.FaceSizes[face - 1];
			foreach ( var faces in Enumerable.Range( 0, starts.Length ).GroupBy( x => mesh.FaceMaterials[x] ).OrderBy( x => x.Key ) )
			{
				writer.WriteLine( $"usemtl {mesh.Materials[faces.Key]}" );
				foreach ( var face in faces )
				{
					writer.Write( 'f' );
					for ( var corner = starts[face]; corner < starts[face] + mesh.FaceSizes[face]; corner++ )
					{
						writer.Write( string.Create( CultureInfo.InvariantCulture, $" {firstPosition + mesh.Corners[corner]}" ) );
						if ( coordinates is null && normals is null ) continue;

						writer.Write( '/' );
						if ( coordinates is not null ) writer.Write( firstCoordinate + coordinates.Corners[corner] );
						if ( normals is null ) continue;

						writer.Write( '/' );
						writer.Write( firstNormal + normals.Corners[corner] );
					}
					writer.WriteLine();
				}
			}
			firstPosition += mesh.Positions.Length;
			firstCoordinate += coordinates?.Values.Length / 2 ?? 0;
			firstNormal += normals?.Values.Length / 3 ?? 0;
		}

		void Line( FormattableString line ) => writer.WriteLine( line.ToString( CultureInfo.InvariantCulture ) );
	}

	/// <summary>A space would make it in two groups.</summary>
	static string NameOf( SourceMesh mesh ) => string.IsNullOrWhiteSpace( mesh.Name ) ? "mesh" : string.Join( '_', mesh.Name.Split( (char[])null, StringSplitOptions.RemoveEmptyEntries ) );
}
