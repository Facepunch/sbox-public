namespace Editor.TerrainEditor;

partial class TerrainEditorTool
{
	[Title( "Simple Brush" ), Description( "Show only the outline of the brush (Caps Lock)" )]
	public bool SimpleBrushMode { get; set; } = false;

	private bool _capsLockHeld;

	public override void OnUpdate()
	{
		var capsDown = Application.IsKeyDown( KeyCode.CapsLock );
		if ( capsDown && !_capsLockHeld )
		{
			SimpleBrushMode = !SimpleBrushMode;
			SaveSimpleBrush();
		}
		_capsLockHeld = capsDown;
	}

	private void SaveSimpleBrush()
	{
		EditorCookie.Set( "TerrainTool.SimpleBrush", SimpleBrushMode );
	}

	private void LoadToolbarCookies()
	{
		SimpleBrushMode = EditorCookie.Get( "TerrainTool.SimpleBrush", false );
	}
}
