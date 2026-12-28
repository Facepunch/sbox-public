

namespace Editor.MeshEditor;

partial class MeshTool
{
	public override Widget CreateToolFooter()
	{
		var materialProperty = this.GetSerialized().GetProperty( nameof( ActiveMaterial ) );
		return new ActiveMaterialWidget( materialProperty );
	}

	public override Widget CreateShortcutsWidget() => new MeshToolShortcutsWidget();

	public void CreateMoveModeButtons( Layout row )
	{
		var toolbar = new MoveModeToolBar( null, this );
		row.Add( toolbar );
	}
}

file class MeshToolShortcutsWidget : Widget
{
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
