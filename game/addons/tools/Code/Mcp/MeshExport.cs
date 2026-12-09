using System.IO;

namespace Editor.Mcp;

public static partial class SceneTools
{
	/// <summary>Export editable scene meshes to OBJ, binary FBX or DMX, relative to the first mesh's origin.</summary>
	/// <param name="path">Absolute output filename ending in .obj, .fbx or .dmx.</param>
	/// <param name="ids">Game object IDs from scene_tree. Omit to use the current editor selection.</param>
	/// <param name="overwrite">Allow replacing an existing file.</param>
	[McpTool( "export_meshes" )]
	public static object ExportMeshes( string path, string[] ids = null, bool overwrite = false )
	{
		if ( !Path.IsPathFullyQualified( path ) )
			throw new ArgumentException( "Provide an absolute output filename.", nameof( path ) );

		if ( !overwrite && File.Exists( path ) )
			throw new IOException( $"File already exists: {path}. Choose another path or set overwrite to true." );

		var meshes = ids is null ? MeshExportDialog.SelectedMeshes() : ids.Distinct().SelectMany( id =>
		{
			var obj = FindByGuid( id );
			var components = obj.Components.GetAll<MeshComponent>( FindMode.EverythingInSelf )
				.Where( x => x.Mesh?.FaceHandles.Any() == true ).ToArray();
			if ( components.Length == 0 )
				throw new ArgumentException( $"'{obj.Name}' has no editable mesh faces." );
			return components;
		} ).Distinct().ToArray();

		var count = EditorUtility.ExportMeshComponents( meshes, path, overwrite );
		return new { Path = Path.GetFullPath( path ), MeshCount = count };
	}
}
