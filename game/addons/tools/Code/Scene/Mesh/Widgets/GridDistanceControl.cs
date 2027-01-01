namespace Editor.MeshEditor;

[CustomEditor( typeof( float ), NamedEditor = "mesh.distance" )]
sealed class GridDistanceControl( SerializedProperty property ) : FloatControlWidget( property )
{
	protected override float AdjustDragValue( float value )
	{
		var settings = EditorScene.GizmoSettings;
		if ( settings.GridSpacing <= 0 || settings.SnapToGrid == Application.KeyboardModifiers.HasFlag( KeyboardModifiers.Ctrl ) )
			return value;

		var snapped = value.SnapToGrid( settings.GridSpacing );
		if ( Range.x > 0 ) snapped = Math.Max( settings.GridSpacing, snapped );
		return RangeClamped ? snapped.Clamp( Range.x, Range.y ) : snapped;
	}
}
