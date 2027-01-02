using Sandbox.UI.Construct;
using PanelButton = Sandbox.UI.Button;
using PanelLabel = Sandbox.UI.Label;

namespace Editor.TerrainEditor;

/// <summary>
/// A window that changes a terrain: what to do it with, and a button that does it.
/// </summary>
abstract class TerrainWindow : Panel
{
	protected PanelWindow Window { get; }
	protected Terrain Terrain { get; }

	/// <summary>Where its own controls go.</summary>
	protected Panel Body { get; }

	readonly PanelLabel _status;
	readonly PanelButton _apply;
	bool _ready;

	/// <param name="window">What it fills.</param>
	/// <param name="terrain">What it changes.</param>
	/// <param name="action">What the button says.</param>
	protected TerrainWindow( PanelWindow window, Terrain terrain, string action )
	{
		Window = window;
		Terrain = terrain;
		StyleSheet.Load( "/styles/terrain.scss" );
		AddClass( "editor-window terrain-window" );

		Body = Add.Panel( "body" );
		var footer = Add.Panel( "footer" );
		_status = footer.Add.Label( "", "status" );
		footer.AddChild( new PanelButton( "Cancel", null, "flatbutton", window.Dispose ) );
		_apply = footer.AddChild( new PanelButton( action, null, "primarybutton", async () =>
		{
			if ( !_ready || !Terrain.IsValid() || Terrain.Storage is null ) return;
			if ( await Apply() && IsValid ) window.Dispose();
		} ) );

		window.Root.AddChild( this );
		window.MoveToCenter();
		window.Focus();
	}

	protected static PanelWindow NewWindow( string title ) => new( title, new Vector2( 620, 420 ) ) { MinSize = new Vector2( 520, 340 ) };

	/// <summary>Say how it stands, and whether the button does anything.</summary>
	protected void SetStatus( string status, bool ready )
	{
		_status.Text = status;
		_ready = ready;
		_apply.Disabled = !ready;
	}

	public override void Tick()
	{
		base.Tick();
		if ( !Terrain.IsValid() || Terrain.Storage is null ) SetStatus( "The terrain is gone.", false );
	}

	/// <summary>Do it, and return whether it's done. The window closes then, and stays open to try again otherwise.</summary>
	protected abstract Task<bool> Apply();
}
