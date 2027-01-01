namespace Editor.TerrainEditor;

/// <summary>
/// Adds a random noise to a terrain.
/// </summary>
[Title( "Noise" )]
[Icon( "shuffle" )]
[Alias( "tools.terrain.noise" )]
[Group( "1" )]
[Order( 0 )]
public class NoiseTool : BaseBrushTool
{
	public NoiseTool( TerrainEditorTool terrainEditorTool ) : base( terrainEditorTool )
	{
		Mode = SculptMode.Noise;
	}

	public override bool GetHitPosition( Terrain terrain, out Vector3 position )
		=> _dragging ? GetPlanePosition( terrain, out position ) : base.GetHitPosition( terrain, out position );
}
