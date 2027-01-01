namespace Editor.TerrainEditor;

/// <summary>
/// Wears down ground too steep to hold, which slides to the bottom and rests there.
/// </summary>
[Title( "Erode" )]
[Icon( "landslide" )]
[Alias( "tools.terrain.erode" )]
[Group( "1" )]
[Order( 0 )]
public class ErodeTool : BaseBrushTool
{
	/// <summary>
	/// The steepest slope that stays put, in degrees. Loose rock rests at about 35.
	/// </summary>
	[Property, Range( 0, 80 ), Step( 1 ), Title( "Resting Angle" )]
	public float RestingAngle { get; set; } = 35;

	public ErodeTool( TerrainEditorTool terrainEditorTool ) : base( terrainEditorTool )
	{
		Mode = SculptMode.Erode;
	}

	protected override RectInt Apply( Terrain terrain, ReadOnlySpan<TerrainDab> dabs ) => Brush.Erode( terrain, RestingAngle, dabs );

	public override (string Title, string Description, Action<Terrain> Run)? WholeTerrain => ("Erode Terrain", "Wear down every slope on the terrain. Click again to go further.", terrain =>
		EditWhole( terrain, () =>
		{
			var region = default( RectInt );
			for ( int i = 0; i < 60; i++ ) region = Brush.Erode( terrain, RestingAngle, default );
			return region;
		} ));
}
