using Sandbox.AssetCompiler.Sources;

namespace Sandbox.AssetCompiler.ModelTools;

/// <summary>
/// Writes polygons as a model file for other programs: FBX, OBJ or DMX, each of which <see cref="SourceFile"/> reads back
/// as what was written. Skins and morph targets aren't written.
/// </summary>
public static class MeshExport
{
	public static bool CanWrite( string extension ) => extension.ToLowerInvariant() is ".fbx" or ".obj" or ".dmx";

	/// <summary>Writes a file from where a stream is. FBX files need one that can seek.</summary>
	/// <param name="extension">Of the format to write (".fbx").</param>
	/// <param name="meshes">
	/// Each has its name, polygons, materials' paths, and streams called "normal", "texcoord" and "color". They're all in the
	/// same space, with the engine's axes, in inches.
	/// </param>
	public static void Write( Stream stream, string extension, IReadOnlyList<SourceMesh> meshes )
	{
		foreach ( var mesh in meshes ) Check( mesh );
		switch ( extension.ToLowerInvariant() )
		{
			case ".fbx":
				FbxExport.Write( stream, meshes );
				break;
			case ".obj":
				ObjExport.Write( stream, meshes );
				break;
			case ".dmx":
				DmxExport.Write( stream, meshes );
				break;
			default:
				throw new ArgumentException( $"{extension} files can't be written", nameof( extension ) );
		}
	}

	static void Check( SourceMesh mesh )
	{
		if ( mesh.FaceSizes.Sum() != mesh.Corners.Length ) throw new ArgumentException( $"{mesh.Name} has faces with corners it doesn't have" );
		if ( mesh.FaceMaterials.Length != mesh.FaceSizes.Length ) throw new ArgumentException( $"{mesh.Name} doesn't have a material for each face" );
		if ( Array.Exists( mesh.Corners, x => (uint)x >= mesh.Positions.Length ) ) throw new ArgumentException( $"{mesh.Name} has faces with vertices it doesn't have" );
		if ( Array.Exists( mesh.FaceMaterials, x => (uint)x >= mesh.Materials.Count ) ) throw new ArgumentException( $"{mesh.Name} has faces with materials it doesn't have" );
		foreach ( var stream in mesh.Streams )
		{
			var count = stream.Values.Length / stream.Components;
			if ( stream.Corners.Length != mesh.Corners.Length || Array.Exists( stream.Corners, x => (uint)x >= count ) ) throw new ArgumentException( $"{mesh.Name} has corners without a {stream.Semantic}" );
		}
	}

	/// <summary>A stream of a mesh if it has the right number of components, or null.</summary>
	internal static SourceStream Stream( SourceMesh mesh, string semantic, int components, int index = 0 ) =>
		mesh.FindStream( semantic, index ) is { } stream && stream.Components == components ? stream : null;
}
