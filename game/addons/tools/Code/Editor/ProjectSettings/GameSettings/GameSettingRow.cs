using Sandbox.DataModel;

namespace Editor.ProjectSettingPages;

/// <summary>
/// One setting in the <see cref="GameSettingsCategory"/> list. Click to edit, right click for more.
/// </summary>
internal sealed class GameSettingRow : Widget
{
	readonly GameSetting setting;
	readonly GameSettingsCategory page;

	public GameSettingRow( GameSetting setting, GameSettingsCategory page ) : base( null )
	{
		this.setting = setting;
		this.page = page;
		MinimumHeight = 24;
		Cursor = CursorShape.Finger;

		if ( !IsKnown ) ToolTip = $"No convar marked ConVarFlags.GameSetting is called \"{setting.Name}\". It's only set if it isn't protected.";
	}

	bool IsKnown => !string.IsNullOrWhiteSpace( setting.Name ) && page.KnownConVars.Contains( setting.Name );

	protected override void OnPaint()
	{
		var r = LocalRect.Shrink( 4, 0 );

		Paint.Antialiasing = true;
		Paint.ClearPen();

		if ( Paint.HasMouseOver )
		{
			Paint.SetBrush( Theme.Text.WithAlpha( 0.05f ) );
			Paint.DrawRect( LocalRect );
		}

		Paint.SetPen( Theme.Text.WithAlpha( 0.5f ) );
		var icon = Paint.DrawIcon( r, EditorTypeLibrary.GetEnumDescription( typeof( GameSetting.Kind ) ).GetEntry( setting.Type ).Icon, 14, TextFlag.LeftCenter );
		r.Left = icon.Right + 6;

		Paint.SetDefaultFont();
		Paint.SetPen( Theme.Text.WithAlpha( Paint.HasMouseOver ? 1f : 0.8f ) );
		var title = Paint.DrawText( r, string.IsNullOrWhiteSpace( setting.Title ) ? "Untitled" : setting.Title, TextFlag.LeftCenter );

		Paint.SetPen( IsKnown ? Theme.Text.WithAlpha( 0.4f ) : Theme.Yellow );
		var name = string.IsNullOrWhiteSpace( setting.Name ) ? "no convar" : setting.Name;
		var nameRect = Paint.DrawText( r, name, TextFlag.RightCenter );

		if ( !IsKnown )
		{
			r.Right = nameRect.Left - 4;
			Paint.DrawIcon( r, "warning", 14, TextFlag.RightCenter );
		}
	}

	protected override void OnMouseReleased( MouseEvent e )
	{
		if ( e.LeftMouseButton )
		{
			ShowEditor( setting, page );
		}

		if ( e.RightMouseButton )
		{
			var m = new ContextMenu( this );
			m.AddOption( "Edit", "edit", () => ShowEditor( setting, page ) );
			m.AddOption( "Move Up", "arrow_upward", () => page.Move( setting, -1 ) );
			m.AddOption( "Move Down", "arrow_downward", () => page.Move( setting, 1 ) );
			m.AddOption( "Duplicate", "file_copy", () => page.Add( Json.Deserialize<GameSetting>( Json.Serialize( setting ) ) ) );
			m.AddOption( "Delete", "delete", () => page.Remove( setting ) );
			m.OpenAtCursor();
		}
	}

	/// <summary>
	/// Edit a setting in a dialog. The page's list updates when it's done.
	/// </summary>
	internal static void ShowEditor( GameSetting setting, GameSettingsCategory page )
	{
		var d = new Dialog( page );
		d.DeleteOnClose = true;
		d.Window.WindowTitle = "Game Setting";
		d.Window.Size = new( 480, 460 );
		d.Layout = Layout.Column();
		d.Layout.Margin = 16;

		var so = new GameSettingEditor( setting ).GetSerialized();
		so.OnPropertyChanged = p => page.Changed( p?.Name is nameof( GameSettingEditor.Group ) or nameof( GameSettingEditor.Name ) );

		var sheet = new ControlSheet();
		sheet.AddObject( so );
		d.Layout.Add( sheet );
		d.Layout.AddStretchCell( 1 );

		var row = d.Layout.AddRow();
		row.Spacing = 8;
		row.AddStretchCell();
		row.Add( new Button( "Delete", "delete" ) { Clicked = () => { page.Remove( setting ); d.Close(); } } );
		row.Add( new Button.Primary( "Done", "done" ) { Clicked = d.Close } );

		d.Show();
	}
}
