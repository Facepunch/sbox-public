namespace Editor.TerrainEditor;

public class BrushSettings
{
	[Property, Range( 8, 2048 ), Step( 1 ), WideMode] public int Size { get; set; } = 200;
	[Property, Range( 0.0f, 1.0f ), Step( 0.01f ), WideMode] public float Opacity { get; set; } = 0.5f;
	[Property, Range( 0, 360 ), Step( 1 ), WideMode, HideIf( nameof( RandomRotation ), true )] public float Rotation { get; set; } = 0;

	/// <summary>
	/// Turn the brush a new way for each stroke.
	/// </summary>
	[Property] public bool RandomRotation { get; set; } = false;

	/// <summary>
	/// Show the terrain's texels under the brush.
	/// </summary>
	[Property, Title( "Show Grid" )] public bool ShowGridPreview { get; set; } = true;

	/// <summary>
	/// Show the brush as an outline instead of its shape. Caps Lock switches it.
	/// </summary>
	[Property, Title( "Outline Only" )]
	public bool Outline
	{
		get => EditorCookie.Get( "TerrainTool.SimpleBrush", false );
		set => EditorCookie.Set( "TerrainTool.SimpleBrush", value );
	}
}
