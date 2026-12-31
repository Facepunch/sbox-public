using System;
using System.IO;
using Sandbox.AssetCompiler.ModelTools;

namespace Editor;

public static partial class EditorUtility
{
	/// <summary>
	/// Import an OBJ, FBX or DMX source file into a new editable mesh in model space.
	/// Accepts an absolute filename or an asset-relative path. Returns null if the file cannot be imported.
	/// </summary>
	public static PolygonMesh CreatePolygonMeshFromMeshFile( string path )
	{
		if ( string.IsNullOrWhiteSpace( path ) || !MeshExport.CanWrite( Path.GetExtension( path ) ) )
			return null;

		var filename = Path.IsPathFullyQualified( path ) ? path : AssetSystem.FindByPath( path )?.AbsolutePath;
		if ( !File.Exists( filename ) || TryReadSourceFile( filename ) is not { } scene )
			return null;

		var source = ModelSource.Polygons( scene, x => x.Resolve( name => AssetCompilers.Mounts.Find( name ) is not null ) );
		return source.FaceSizes.Length == 0 ? null : PolygonMeshSource.FromSource( source, x => FindMaterial( x.ToString() ) );

		// Either by its path, or beside the file
		Material FindMaterial( string name )
		{
			if ( string.IsNullOrWhiteSpace( name ) ) return null;

			var material = name.EndsWith( ".vmat_c", StringComparison.OrdinalIgnoreCase ) ? name[..^2]
				: name.EndsWith( ".vmat", StringComparison.OrdinalIgnoreCase ) ? name
				: $"{name}.vmat";
			var asset = AssetSystem.FindByPath( material ) ?? AssetSystem.FindByPath( Path.Combine( Path.GetDirectoryName( filename ) ?? "", material ) );
			return asset?.LoadResource<Material>();
		}
	}
}
