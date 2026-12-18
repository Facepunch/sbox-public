namespace Editor;

/// <summary>
/// Dropdown popup for managing local and Workshop addons directly from the viewport toolbar.
/// </summary>
public sealed class AddonManagerPopup : PopupWidget
{
	public AddonManagerPopup( Widget parent ) : base( parent )
	{
		MinimumWidth = 440;
		MaximumWidth = 520;
		MinimumHeight = 360;
		MaximumHeight = 620;

		Layout = Layout.Column();
		var content = Layout.Add( new AddonManagerWidget( this ), 1 );
		content.OnModalDialogOpenChanged = open => PreventDestruction = open;
	}

	protected override void OnMouseReleased( MouseEvent e )
	{
		base.OnMouseReleased( e );
		e.Accepted = true;
	}
}

/// <summary>
/// Floating window opened via <c>Game → Addons...</c> for keeping the addon manager open while iterating.
/// </summary>
public sealed class AddonManagerWindow : Dialog
{
	static AddonManagerWindow _current;

	public AddonManagerWindow() : base( EditorWindow, false )
	{
		Window.Title = "Addons";
		Window.MinimumSize = new Vector2( 460, 420 );
		Window.Size = new Vector2( 500, 560 );

		Layout = Layout.Column();
		Layout.Add( new AddonManagerWidget( this ), 1 );
	}

	public override void OnDestroyed()
	{
		if ( _current == this ) _current = null;
		base.OnDestroyed();
	}

	[Menu( "Editor", "Game/Addons...", "extension", Priority = 100 )]
	public static void Open()
	{
		if ( _current.IsValid() )
		{
			_current.Window.Show();
			_current.Window.Focus();
			return;
		}

		_current = new AddonManagerWindow();
		_current.Show();
	}
}
