using System.IO;

namespace Editor;

public static class MeshExportDialog
{
	[Menu( "Editor", "File/Export/Selected Meshes...", "file_upload" )]
	public static void ExportSelection() => Show( SelectedMeshes() );

	internal static MeshComponent[] SelectedMeshes()
	{
		var selection = SceneEditorSession.Active?.Selection;
		if ( selection is null ) return [];

		return selection.OfType<GameObject>().SelectMany( x => x.Components.GetAll<MeshComponent>( FindMode.EverythingInSelf ) )
			.Concat( selection.OfType<MeshComponent>() ).Distinct().ToArray();
	}

	internal static void Show( MeshComponent[] meshes )
	{
		meshes = meshes.Where( x => x.IsValid() && x.Mesh?.FaceHandles.Any() == true ).ToArray();
		if ( meshes.Length == 0 )
		{
			EditorUtility.DisplayDialog( "Export Selected Meshes", "Select an editable mesh with at least one face. For a model, use Convert To Mesh in Object Mode first." );
			return;
		}

		var dialog = new FileDialog( null );
		dialog.Title = meshes.Length == 1 ? "Export Selected Mesh" : $"Export {meshes.Length} Selected Meshes";
		dialog.SetFindFile();
		dialog.SetModeSave();
		dialog.DefaultSuffix = "fbx";
		dialog.SetNameFilter( "Binary FBX (*.fbx);;Wavefront OBJ (*.obj);;Valve DMX (*.dmx)" );
		var name = meshes.Length == 1 ? meshes[0].GameObject.Name : "Selected Meshes";
		dialog.SelectFile( string.Join( "_", name.Split( Path.GetInvalidFileNameChars() ) ) );
		if ( !dialog.Execute() ) return;

		try
		{
			EditorUtility.ExportMeshComponents( meshes, dialog.SelectedFile );
		}
		catch ( System.Exception e )
		{
			EditorUtility.DisplayDialog( "Mesh Export Failed", e.Message );
		}
	}
}
