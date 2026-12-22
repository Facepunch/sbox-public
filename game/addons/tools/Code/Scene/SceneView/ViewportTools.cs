namespace Editor;

public partial class ViewportTools : Widget
{
	private Widget toolbarWidget;

	private SceneViewWidget sceneViewWidget;

	private float Margin => 6;
	private float Spacing => 6;

	public ViewportTools( SceneViewWidget sceneViewWidget )
	{
		Layout = Layout.Column();

		this.sceneViewWidget = sceneViewWidget;

		Rebuild();
	}

	void AddSeparator( Layout layout )
	{
		layout.AddSpacingCell( 4 );
		layout.Add( new Separator() );
		layout.AddSpacingCell( 4 );
	}

	public void Rebuild()
	{
		Layout.Clear( true );

		//
		// Toolbar
		//
		toolbarWidget = Layout.Add( new Widget() );
		toolbarWidget.Name = "ViewportToolbar";
		toolbarWidget.FixedHeight = Theme.ControlHeight + Margin * 2;

		toolbarWidget.OnPaintOverride = () =>
		{
			Paint.ClearPen();
			Paint.SetBrush( Theme.SurfaceBackground );
			Paint.DrawRect( toolbarWidget.LocalRect );
			return true;
		};

		var toolbar = toolbarWidget.Layout = Layout.Row();
		toolbar.Margin = new Sandbox.UI.Margin( 6, Margin, 6, Margin );
		toolbar.Spacing = Spacing;

		var left = toolbar.AddRow();
		left.Spacing = Spacing;
		left.Alignment = TextFlag.LeftCenter;

		toolbar.AddStretchCell( 1 );

		var right = toolbar.AddRow();
		right.Spacing = Spacing;
		right.Alignment = TextFlag.RightCenter;

		// These only get built for game view mode, clear them.
		FrameTimeLabel = null;
		FrameRateLabel = null;
		ResolutionComboBox = null;

		var inGame = sceneViewWidget.CurrentView == SceneViewWidget.ViewMode.Game;

		// Otherwise everything's in the viewport
		if ( inGame )
		{
			BuildToolbarGame( left );
			AddButton( right, ViewportTools.WithKeys( "Fullscreen", "editor.toggle-fullscreen" ), "crop_free", ToggleFullscreen );
		}

		toolbarWidget.Visible = inGame;

		Layout.AddStretchCell();
	}

	[Shortcut( "scene.toggle-fullscreen", "Shift+Z", typeof( SceneViewportWidget ) )]
	void MaximizeViewport() => ToggleFullscreen();

	[Shortcut( "editor.toggle-fullscreen", "F3", ShortcutType.Window )]
	internal static void ToggleFullscreen()
	{
		var view = SceneViewWidget.Current;
		EditorWindow.SetFullscreen( view );
		view?.LastSelectedViewportWidget?.Focus();
	}

	protected override void OnResize()
	{
		base.OnResize();
		FitParent();
	}

	protected override void OnMoved()
	{
		base.OnMoved();
		FitParent();
	}

	/// <summary>
	/// Covers the whole parent. Called when the parent is resized and when this widget's own geometry changes (the parent's
	/// layout places it again, after a resize or a move to another dock), not every frame: the parent's events alone missed
	/// the layout placing it again.
	/// </summary>
	internal void FitParent()
	{
		if ( !Parent.IsValid() )
			return;

		var size = Parent.Size;
		if ( Position != Vector2.Zero )
			Position = Vector2.Zero;

		if ( Size != size )
			Size = size;
	}

	private void UpdateChildren()
	{
		foreach ( var button in toolbarWidget.GetDescendants<EditorToolButton>() )
		{
			button.UpdateState();
		}
	}

	/// <summary>
	/// A tooltip with the shortcut that does the same.
	/// </summary>
	internal static string WithKeys( string text, string shortcut )
	{
		var keys = EditorShortcuts.GetDisplayKeys( shortcut );
		return string.IsNullOrEmpty( keys ) ? text : $"{text} [{keys}]";
	}

	private EditorToolButton AddButton( Layout layout, string tooltip, string getIcon, Action onClick )
	{
		var b = new EditorToolButton();
		b.GetIcon = () => getIcon;
		b.ToolTip = tooltip;
		b.Action = onClick;

		layout.Add( b );
		return b;
	}

	private Widget AddGroup()
	{
		var w = new Widget();
		w.FixedHeight = Theme.RowHeight;
		w.Layout = Layout.Row();
		w.Layout.Spacing = 2;
		return w;
	}
}

file class Separator : Widget
{
	public Separator() : base( null )
	{
		FixedHeight = Theme.ControlHeight;
		FixedWidth = 1;
	}

	protected override void OnPaint()
	{
		Paint.Antialiasing = true;
		Paint.ClearPen();

		Paint.SetBrush( Theme.ButtonBackground );
		Paint.DrawRect( LocalRect );
	}
}
