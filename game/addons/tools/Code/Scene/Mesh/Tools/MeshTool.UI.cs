using HalfEdgeMesh;

namespace Editor.MeshEditor;

partial class MeshTool
{
	public override Widget CreateToolFooter()
	{
		var materialProperty = this.GetSerialized().GetProperty( nameof( ActiveMaterial ) );
		return new ActiveMaterialWidget( materialProperty );
	}

	public override Widget CreateShortcutsWidget() => new MeshToolShortcutsWidget( this );

	internal void ApplyMaterial()
	{
		if ( CurrentTool is not (ObjectSelection or FaceTool) )
		{
			EditorShortcuts.PassShortcut = true;
			return;
		}

		var material = ActiveMaterial;
		if ( !material.IsValid() ) return;

		var selectedFaces = CurrentTool is FaceTool
			? Selection.OfType<MeshFace>().Where( f => f.IsValid ).ToLookup( f => f.Component, f => f.Handle )
			: null;

		var components = selectedFaces?.Select( group => group.Key )
			?? Selection.OfType<GameObject>().Where( go => go.IsValid() ).Select( go => go.GetComponent<MeshComponent>() );

		IEnumerable<FaceHandle> Faces( MeshComponent component )
		{
			var mesh = component.Mesh;
			var faces = selectedFaces?[component] ?? mesh.FaceHandles;
			return mesh.HasHiddenFaces ? faces.Where( face => !mesh.IsFaceHidden( face ) ) : faces;
		}

		var meshes = components
			.Where( c => c.IsValid() && c.Active && c.Mesh is not null && !c.GameObject.Tags.Has( "hidden" ) )
			.Where( c => Faces( c ).Any( face => c.Mesh.GetFaceMaterial( face )?.Name != material.Name ) )
			.ToArray();
		if ( meshes.Length == 0 ) return;

		using var scope = SceneEditorSession.Scope();
		using var undo = SceneEditorSession.Active.UndoScope( "Apply Material" ).WithComponentChanges( meshes ).Push();

		foreach ( var component in meshes )
			component.Mesh.AssignMaterialToFaces( Faces( component ), material );
	}

	public void CreateMoveModeButtons( Layout row )
	{
		var toolbar = new MoveModeToolBar( null, this );
		row.Add( toolbar );
	}
}

file class MeshToolShortcutsWidget( MeshTool tool ) : Widget
{
	[Shortcut( "mesh.floating-asset-browser", "Ctrl+Shift+Space", typeof( SceneViewWidget ) )]
	void ShowAssetBrowser()
	{
		var manager = EditorWindow.DockManager;
		foreach ( var info in manager.DockTypes )
		{
			if ( manager.FindDockWidget( info.Title ) is not { IsFloating: true, IsClosed: false, Widget: MainAssetBrowser browser } dock ) continue;

			dock.SetAsCurrentTab();
			browser.Focus();
			return;
		}

		var created = MainAssetBrowser.CreateFloating();
		if ( !created.IsValid() ) return;

		var window = created.GetWindow();
		if ( window.IsValid() && window != EditorWindow )
		{
			window.Size = EditorWindow.Size * 0.75f;
			window.Position = EditorWindow.Position + (EditorWindow.Size - window.Size) * 0.5f;
		}
		created.Focus();
	}

	[Shortcut( "mesh.apply-material", "SHIFT+T", typeof( SceneViewWidget ) )]
	void ApplyMaterial() => tool.ApplyMaterial();

	[Shortcut( "tools.primitive-tool", "Shift+B", typeof( SceneViewWidget ) )]
	public void ActivatePrimitiveTool() => EditorToolManager.SetSubTool( nameof( PrimitiveTool ) );

	[Shortcut( "tools.vertex-tool", "1", typeof( SceneViewWidget ) )]
	public void ActivateVertexTool() => EditorToolManager.SetSubTool( nameof( VertexTool ) );

	[Shortcut( "mesh.connect-vertex", "Shift+1", typeof( SceneViewWidget ) )]
	void ConnectVertex() => ActivateVertexTool();

	[Shortcut( "mesh.convert-vertex", "Alt+1", typeof( SceneViewWidget ) )]
	void ConvertVertex() => ActivateVertexTool();

	[Shortcut( "mesh.boundary-vertex", "Ctrl+1", typeof( SceneViewWidget ) )]
	void BoundaryVertex() => ActivateVertexTool();

	[Shortcut( "tools.edge-tool", "2", typeof( SceneViewWidget ) )]
	public void ActivateEdgeTool() => EditorToolManager.SetSubTool( nameof( EdgeTool ) );

	[Shortcut( "mesh.connect-edge", "Shift+2", typeof( SceneViewWidget ) )]
	void ConnectEdge() => ActivateEdgeTool();

	[Shortcut( "mesh.convert-edge", "Alt+2", typeof( SceneViewWidget ) )]
	void ConvertEdge() => ActivateEdgeTool();

	[Shortcut( "mesh.boundary-edge", "Ctrl+2", typeof( SceneViewWidget ) )]
	void BoundaryEdge() => ActivateEdgeTool();

	[Shortcut( "tools.face-tool", "3", typeof( SceneViewWidget ) )]
	public void ActivateFaceTool() => EditorToolManager.SetSubTool( nameof( FaceTool ) );

	[Shortcut( "mesh.connect-face", "Shift+3", typeof( SceneViewWidget ) )]
	void ConnectFace() => ActivateFaceTool();

	[Shortcut( "mesh.convert-face", "Alt+3", typeof( SceneViewWidget ) )]
	void ConvertFace() => ActivateFaceTool();

	[Shortcut( "tools.object-selection", "4", typeof( SceneViewWidget ) )]
	public void ActivateObjectSelection() => EditorToolManager.SetSubTool( nameof( ObjectSelection ) );

	[Shortcut( "tools.vertex-paint-tool", "5", typeof( SceneViewWidget ) )]
	public void ActivateVertexPaintTool() => EditorToolManager.SetSubTool( nameof( VertexPaintTool ) );
}
