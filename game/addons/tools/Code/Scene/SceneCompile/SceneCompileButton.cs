namespace Editor;

/// <summary>
/// Opens the compile window for the active scene, from the title bar. A dot says how that's going.
/// </summary>
sealed class SceneCompileButton : TitleBarTool
{
	const float DotSize = 6;

	Color _dot;

	public SceneCompileButton() : base( "hardware" )
	{
		Action = Compile;
		GetEnabled = () => !Game.IsPlaying && SceneEditorSession.Active is { IsPrefabSession: false };
		ToolTip = ViewportTools.WithKeys( "Scene Compiler", "scene.compile" );
	}

	[EditorEvent.Frame]
	void UpdateDot()
	{
		var session = SceneCompileSession.Current;
		var dot = !Enabled ? Color.Transparent : session.Running ? Theme.Blue : session.IsCompiled ? Theme.Green : Theme.Yellow;
		if ( _dot == dot ) return;

		_dot = dot;
		Update();
	}

	protected override void OnPaint()
	{
		base.OnPaint();
		if ( _dot.a <= 0 ) return;

		Paint.ClearPen();
		Paint.SetBrush( _dot );
		Paint.DrawCircle( new Rect( Width - DotSize - 4, Height - DotSize - 4, DotSize, DotSize ) );
	}

	/// <summary>
	/// Opens the work list before starting a compile.
	/// </summary>
	[Menu( "Editor", "Scene/Scene Compiler", "hardware", Priority = 1001 )]
	[Shortcut( "scene.compile", "F9", typeof( SceneViewWidget ) )]
	public static void Compile() => SceneCompileWindow.Open();
}
