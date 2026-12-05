using System.Runtime.InteropServices;

namespace Editor.MeshEditor;

public abstract class FaceSelectionTool( MeshTool tool ) : SelectionTool<MeshFace>( tool )
{
	readonly List<Vector3> _selectedVertices = [];
	readonly List<Vector3> _hoverFaceVertices = [];
	MeshFace _cachedHoverFace;
	Model _cachedHoverModel;
	Transform _cachedHoverTransform;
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
		var model = hover.Component.Model;
		var transform = hover.Transform;
		if ( _cachedHoverFace.Component != hover.Component || _cachedHoverFace.HandleIndex != hover.HandleIndex
			|| _cachedHoverModel != model || _cachedHoverTransform != transform )
		{
			_hoverFaceVertices.Clear();
			hover.Component.Mesh.AppendFaceVertices( hover.Handle, transform, _hoverFaceVertices );
			_cachedHoverFace = hover;
			_cachedHoverModel = model;
			_cachedHoverTransform = transform;
		}

		using var scope = Gizmo.Scope( "Face Hover", Transform.Zero );
		Gizmo.Draw.IgnoreDepth = false;
		Gizmo.Draw.Color = Color.Green.WithAlpha( 0.35f );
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
		context.Color = Color.Yellow.WithAlpha( 0.3f );
		context.DrawTriangles( CollectionsMarshal.AsSpan( _selectedVertices ), OverlayMaterial );
	}
}
