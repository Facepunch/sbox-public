namespace Editor.TerrainEditor;

/// <summary>
/// Drag from one place to another to slope the ground evenly between them, as wide as the brush.
/// </summary>
[Title( "Ramp" )]
[Icon( "signal_cellular_4_bar" )]
[Alias( "tools.terrain.ramp" )]
[Group( "1" )]
[Order( 0 )]
public class RampTool : BaseBrushTool
{
	/// <summary>
	/// How much of the ramp's sides blends into the ground beside it.
	/// </summary>
	[Property, Range( 0, 1 ), Step( 0.01f )]
	public float Falloff { get; set; } = 0.5f;

	Vector3 _start, _end;

	public override bool UsesShape => false;
	public override bool Uses( string brushSetting ) => brushSetting is nameof( BrushSettings.Size ) or nameof( BrushSettings.Opacity ) or nameof( BrushSettings.ShowGridPreview );

	public RampTool( TerrainEditorTool terrainEditorTool ) : base( terrainEditorTool )
	{
		Mode = SculptMode.Ramp;
	}

	protected override void StrokeStarted( Terrain terrain, Vector3 position ) => _start = _end = position;
	protected override void StrokeMoved( Terrain terrain, Vector3 position ) => _end = position;

	protected override void StrokeEnded( Terrain terrain )
	{
		// A click has no direction to slope in
		if ( new Vector2( _end.x - _start.x, _end.y - _start.y ).Length < terrain.Storage.TerrainSize / terrain.Storage.Resolution ) return;

		PrepareBrush();
		Edited( Brush.Ramp( terrain, _start, _end, _parent.BrushSettings.Opacity, Falloff ) );
		base.StrokeEnded( terrain );
	}

	protected override void DrawToolPreview( Terrain terrain, Vector3 worldHitPos )
	{
		if ( !_dragging ) return;

		using ( Gizmo.Scope( "RampPreview", terrain.WorldTransform ) )
		{
			var along = (_end - _start).WithZ( 0 ).Normal;
			var side = new Vector3( -along.y, along.x, 0 ) * _parent.BrushSettings.Size;

			Gizmo.Draw.IgnoreDepth = true;
			Gizmo.Draw.LineThickness = 2;
			Gizmo.Draw.Color = Color.White;
			Gizmo.Draw.Line( _start, _end );

			Gizmo.Draw.Color = Color.White.WithAlpha( 0.5f );
			Gizmo.Draw.Line( _start + side, _end + side );
			Gizmo.Draw.Line( _start - side, _end - side );
			Gizmo.Draw.Line( _start - side, _start + side );
			Gizmo.Draw.Line( _end - side, _end + side );
		}
	}
}
