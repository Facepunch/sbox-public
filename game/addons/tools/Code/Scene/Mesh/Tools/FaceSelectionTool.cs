using System.Runtime.InteropServices;

namespace Editor.MeshEditor;

public abstract class FaceSelectionTool( MeshTool tool ) : SelectionTool<MeshFace>( tool )
{
	readonly List<Vector3> _selectedVertices = [];
	readonly List<Vector3> _hoverFaceVertices = [];
	bool _showSelection;
	bool _selectBackfaces;
	static Material FaceMaterial => field ??= Material.Load( "materials/tools/selection_overlay.vmat" );
	static Material BackfaceMaterial => field ??= Material.Load( "materials/tools/selection_overlay_nocull.vmat" );
	Material OverlayMaterial => _selectBackfaces ? BackfaceMaterial : FaceMaterial;

	protected void DrawFaceOverlays( MeshFace hover )
	{
		if ( _showSelection != Tool.OverlaySelection || _selectBackfaces != EditorPreferences.BackfaceSelection )
		{
			_showSelection = Tool.OverlaySelection;
			_selectBackfaces = EditorPreferences.BackfaceSelection;
			OnSelectionGeometryChanged();
		}

		// Each viewport sees the same selection buffer, but only its own hover gizmo.
		UpdateSelectionRenderable( Scene.DebugSceneWorld );

		if ( Manager.IsCurrentViewFocused && hover.IsValid )
			DrawHoveredFace( hover );
	}

	void DrawHoveredFace( MeshFace hover )
	{
		_hoverFaceVertices.Clear();
		hover.Component.Mesh.AppendFaceVertices( hover.Handle, hover.Transform, _hoverFaceVertices );

		using var scope = Gizmo.Scope( "Face Hover", Transform.Zero );
		Gizmo.Draw.IgnoreDepth = false;
		Gizmo.Draw.Color = EditorPreferences.MeshOverlays.FaceHover;
		Gizmo.Draw.SolidTriangles( CollectionsMarshal.AsSpan( _hoverFaceVertices ), OverlayMaterial );
	}

	protected override void RenderSelection( ToolRenderContext context )
	{
		if ( !_showSelection ) return;

		_selectedVertices.Clear();
		foreach ( var face in SelectedMeshElements )
		{
			if ( face.IsValid && face.Component.Active && !face.Component.GameObject.Tags.Has( "hidden" ) )
				face.Component.Mesh.AppendFaceVertices( face.Handle, face.Transform, _selectedVertices );
		}
		context.Color = EditorPreferences.MeshOverlays.SelectionFill;
		context.DrawTriangles( CollectionsMarshal.AsSpan( _selectedVertices ), OverlayMaterial );
	}
}
