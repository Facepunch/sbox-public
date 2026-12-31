using System;
using System.IO;
using Sandbox.AssetCompiler.ModelTools;

namespace Editor;

public static partial class EditorUtility
{
	/// <summary>
	/// Export scene meshes as OBJ, FBX or DMX, relative to the first mesh's world position.
	/// </summary>
	public static int ExportMeshComponents( IReadOnlyList<MeshComponent> components, string path, bool overwrite = true )
	{
		ArgumentNullException.ThrowIfNull( components );
		ArgumentException.ThrowIfNullOrWhiteSpace( path );
		var extension = Path.GetExtension( path );
		if ( !MeshExport.CanWrite( extension ) ) throw new ArgumentException( "Choose an OBJ, FBX or DMX file.", nameof( path ) );

		var meshes = components.Where( x => x.IsValid() && x.Mesh is { } mesh && mesh.FaceHandles.Any() ).ToArray();
		if ( meshes.Length == 0 ) throw new ArgumentException( "Select at least one mesh with faces.", nameof( components ) );

		var origin = meshes[0].WorldPosition;
		var sources = Array.ConvertAll( meshes, x =>
			PolygonMeshSource.ToSource( x.Mesh, x.GameObject.Name.ReplaceLineEndings( " " ), x.WorldTransform, origin, material => material?.ResourcePath ?? PolygonMeshSource.Unpainted ) );

		// What's there is only replaced by a file that's whole
		var temp = Path.Combine( Path.GetDirectoryName( Path.GetFullPath( path ) )!, Guid.NewGuid().ToString( "N" ) + extension );
		try
		{
			using ( var stream = File.Create( temp ) ) MeshExport.Write( stream, extension, sources );
			File.Move( temp, path, overwrite );
			return meshes.Length;
		}
		finally
		{
			File.Delete( temp );
		}
	}
}
