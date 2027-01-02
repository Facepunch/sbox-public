namespace Editor.TerrainEditor;

/// <summary>
/// Press the brush's shape into the ground, once a click.<br/> <br/>
/// <b>Ctrl</b> - press it down instead of up
/// </summary>
[Title( "Stamp" )]
[Icon( "approval" )]
[Alias( "tools.terrain.stamp" )]
[Group( "1" )]
[Order( 0 )]
public class StampTool : BaseBrushTool
{
	/// <summary>
	/// How far the brush's strongest part moves the ground.
	/// </summary>
	[Property, Range( 1, 5000 ), Step( 1 )]
	public float Height { get; set; } = 500;

	protected override bool Repeats => false;

	public override bool Uses( string brushSetting ) => brushSetting != nameof( BrushSettings.Opacity );

	public override string CtrlAction => "Press down";

	public StampTool( TerrainEditorTool terrainEditorTool ) : base( terrainEditorTool )
	{
		Mode = SculptMode.RaiseLower;
		AllowBrushInvert = true;
	}

	// A dab of full strength raises the ground by a thousandth of the terrain's height
	protected override float DabStrength( Terrain terrain ) => Height / terrain.Storage.TerrainHeight * 1000 * (Gizmo.IsCtrlPressed ? -1 : 1);
}
