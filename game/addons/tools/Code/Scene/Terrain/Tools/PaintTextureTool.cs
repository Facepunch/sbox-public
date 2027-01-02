namespace Editor.TerrainEditor;

/// <summary>
/// Paint the selected material.<br/> <br/>
/// <b>Ctrl</b> - take it away
/// </summary>
[Title( "Paint Texture" )]
[Icon( "brush" )]
[Alias( "tools.terrain.paint-texture" )]
[Group( "1" )]
[Order( 1 )]
public class PaintTextureTool : BaseBrushTool
{
	public PaintTextureTool( TerrainEditorTool terrainEditorTool ) : base( terrainEditorTool )
	{
		AllowBrushInvert = true;
	}

	/// <summary>
	/// The material it paints, by its place in the terrain's list.
	/// </summary>
	public static int SplatChannel { get; set; } = 0;

	/// <summary>
	/// Only paint ground of certain slopes, so a wide brush can cover cliffs and leave the flat.
	/// </summary>
	[Property, Title( "Limit Slope" )] public bool LimitSlope { get; set; }
	[Property, Title( "From" ), Range( 0, 90 ), Step( 1 ), ShowIf( nameof( LimitSlope ), true )] public float MinSlope { get; set; } = 35;
	[Property, Title( "To" ), Range( 0, 90 ), Step( 1 ), ShowIf( nameof( LimitSlope ), true )] public float MaxSlope { get; set; } = 90;

	/// <summary>
	/// Only paint ground at certain heights above the terrain's lowest.
	/// </summary>
	[Property, Title( "Limit Height" )] public bool LimitHeight { get; set; }
	[Property, Title( "From" ), ShowIf( nameof( LimitHeight ), true )] public float MinHeight { get; set; } = 0;
	[Property, Title( "To" ), ShowIf( nameof( LimitHeight ), true )] public float MaxHeight { get; set; } = 5000;

	public override string CtrlAction => "Take away";

	protected override Terrain.SyncFlags Edits => Terrain.SyncFlags.Control;

	protected override RectInt Apply( Terrain terrain, ReadOnlySpan<TerrainDab> dabs )
	{
		if ( SplatChannel < 0 || SplatChannel >= Math.Min( terrain.Storage.Materials.Count, TerrainMaps.MaxMaterials ) ) return default;

		var slopes = LimitSlope ? new Vector2( MinSlope, MaxSlope ) : new Vector2( 0, 90 );
		var heights = LimitHeight ? new Vector2( MinHeight, MaxHeight ) : new Vector2( 0, terrain.Storage.TerrainHeight );
		return Brush.Paint( terrain, SplatChannel, slopes, heights, dabs );
	}

	public override (string Title, string Description, Action<Terrain> Run)? WholeTerrain =>
		("Fill Terrain", "Paint the selected material on the whole terrain, within the slope and height limits.", terrain => EditWhole( terrain, () => Apply( terrain, default ) ));
}
