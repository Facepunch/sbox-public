namespace Editor;

/// <summary>
/// A widget which holds a list of user gradient presets, saved in a cookie
/// </summary>
public class GradientPresets : ListView
{
	public GradientEditorWidget GradientEditor { get; set; }

	List<Gradient> userList = new();
	public record GradientPreset( Gradient gradient, bool isDefault );

	string CookieName;

	public GradientPresets( GradientEditorWidget parent, string cookie = "GradientPresets" ) : base( parent )
	{
		ItemContextMenu = ShowItemContext;
		ItemSelected = OnItemClicked;
		Margin = 10;
		ItemSpacing = 5;

		GradientEditor = parent;
		CookieName = cookie;
		ItemSize = new Vector2( 68, 38 );

		userList = EditorCookie.Get( cookie, userList );

		BuildItems();
	}

	void SaveChanges()
	{
		EditorCookie.Set( CookieName, userList );
	}

	public void OnItemClicked( object value )
	{
		// add
		if ( value is string )
		{
			userList.Add( GradientEditor.Value );

			// save list
			BuildItems();
			SaveChanges();
		}

		if ( value is GradientPreset preset )
		{
			GradientEditor.Value = preset.gradient;
		}
	}

	private void ShowItemContext( object obj )
	{
		if ( obj is not GradientPreset preset ) return;

		var m = new ContextMenu();

		m.AddOption( "Copy", "content_copy", () =>
		{
			var json = JsonSerializer.Serialize( preset.gradient );
			EditorUtility.Clipboard.Copy( json );
		} );

		var clipboard = EditorUtility.Clipboard.Paste();
		var p = m.AddOption( "Paste", "content_paste", () =>
		{
			var value = JsonSerializer.Deserialize<Gradient>( clipboard );

			var i = userList.IndexOf( preset.gradient );
			userList.Remove( preset.gradient );

			userList.Insert( i, value );

			BuildItems();
			SaveChanges();
		} );

		try
		{
			JsonSerializer.Deserialize<Gradient>( clipboard );
		}
		catch ( Exception )
		{
			p.Enabled = false;
		}
		p.Enabled &= !preset.isDefault;

		m.AddSeparator();

		var r = m.AddOption( "Replace", "refresh", () =>
		{
			var i = userList.IndexOf( preset.gradient );
			userList.Remove( preset.gradient );

			userList.Insert( i, GradientEditor.Value );

			BuildItems();
			SaveChanges();
		} ).Enabled = !preset.isDefault;

		m.AddSeparator();

		m.AddOption( "Delete", "delete", () =>
		{
			userList.Remove( preset.gradient );
			BuildItems();
			SaveChanges();
		} ).Enabled = !preset.isDefault;

		m.OpenAtCursor();
	}

	void BuildItems()
	{
		SetItems( Sandbox.UI.GradientStopPopup.DefaultPresets.Select( x => new GradientPreset( x, true ) ) );
		AddItems( userList.Select( x => new GradientPreset( x, false ) ) );
		AddItem( "add" );
	}

	protected override void PaintItem( VirtualWidget item )
	{
		var rect = item.Rect;

		if ( item.Object is GradientPreset preset )
		{
			Paint.SetPen( Theme.Primary.WithAlpha( Paint.HasMouseOver ? 1 : 0.7f ), 3.0f );
			Paint.ClearBrush();
			preset.gradient.PaintBlock( rect );

			Paint.Antialiasing = true;

			// overdraw so we can round the corners
			Paint.ClearBrush();
			Paint.SetPen( Theme.ControlBackground, 3 );
			Paint.DrawRect( rect.Grow( 1 ), 4 );

			if ( Paint.HasMouseOver )
			{
				Paint.SetPen( Theme.Text, 2 );
				Paint.DrawRect( rect, 4 );
			}
		}

		if ( item.Object is string )
		{
			Paint.SetBrush( Theme.Green.WithAlpha( Paint.HasMouseOver ? 0.5f : 0.3f ) );
			Paint.SetBrushRadial( rect.Center, 65, Theme.Green.WithAlpha( Paint.HasMouseOver ? 0.5f : 0.3f ), Theme.Blue.WithAlpha( 0.03f ) );
			Paint.ClearPen();
			Paint.DrawRect( rect, 4 );

			Paint.Antialiasing = true;
			Paint.SetPen( Theme.Green, 2.0f );
			Paint.ClearBrush();
			Paint.SetDefaultFont( 20, 1000 );
			Paint.DrawText( rect, "+" );
		}
	}

	protected override void OnPaint()
	{
		Paint.ClearPen();
		Paint.SetBrush( Theme.ControlBackground );
		Paint.DrawRect( LocalRect, 4 );

		base.OnPaint();
	}
}
