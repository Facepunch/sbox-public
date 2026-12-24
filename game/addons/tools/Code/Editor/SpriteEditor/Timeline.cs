using Sandbox.UI.Construct;
using UI = Sandbox.UI;

namespace Editor.SpriteEditor;

internal sealed class Timeline : Panel
{
	private readonly Window editor;
	private readonly UI.Button play, add;
	private readonly UI.TextEntry number;
	private readonly UI.SliderControl zoom;
	private readonly FrameStrip strip;
	private readonly List<UI.Button> playback = [];
	private int lastFrame = -1;

	internal Timeline( Window editor )
	{
		this.editor = editor;
		AddClass( "asset-column" );
		var bar = AddChild<UI.Toolbar>();
		var menu = new UI.Menu();
		menu.AddOption( "Add Empty Frame", "add", () => editor.Append( [new Sprite.Frame()] ) );
		menu.AddOption( "Import Images...", "image", () => editor.Import( false ) );
		menu.AddOption( "Import Sprite Sheet...", "grid_view", () => editor.Import( true ) );
		add = bar.AddMenu( "Add", "add", menu );
		add.Tooltip = "Append frames or import a sprite sheet";
		bar.AddSeparator();
		bar.Add.Label( "Frame" );
		number = bar.AddChild<UI.TextEntry>();
		number.Style.Width = 52;
		number.Tooltip = "Enter a frame number, starting at zero";
		number.AddEventListener( "onsubmit", () =>
		{
			if ( int.TryParse( number.Text, out var index ) ) editor.Frame = index;
			lastFrame = -1;
			strip.Focus();
		} );
		bar.AddSpacer();
		UI.Button Command( string icon, string tip, Action action )
		{
			var button = bar.AddButton( "", icon, action );
			button.Tooltip = tip;
			playback.Add( button );
			return button;
		}
		Command( "first_page", "First frame", () => editor.Frame = 0 );
		Command( "skip_previous", "Previous frame", () => editor.Frame = (editor.Frame + editor.FrameCount - 1) % editor.FrameCount );
		play = Command( "play_arrow", "Play or pause (Space)", editor.TogglePlay );
		Command( "skip_next", "Next frame", () => editor.Frame = (editor.Frame + 1) % editor.FrameCount );
		Command( "last_page", "Last frame", () => editor.Frame = editor.FrameCount - 1 );
		bar.AddSpacer();
		bar.Add.Icon( "zoom_in" );
		zoom = bar.AddChild( new UI.SliderControl( 0.15f, 1, 0.01f ) { ShowTextEntry = false, Value = EditorCookie.Get( "SpriteEditor.FrameSize", 0.65f ) } );
		zoom.Style.Width = 106;
		zoom.Tooltip = "Thumbnail size (Ctrl+wheel)";
		strip = Add.Panel( "frame-scroll" ).AddChild( new FrameStrip( editor, zoom ) );
		zoom.OnValueChanged = value =>
		{
			EditorCookie.Set( "SpriteEditor.FrameSize", value );
			strip.Resize();
		};
	}

	internal void Refresh()
	{
		add.Disabled = editor.Animation == null;
		foreach ( var button in playback ) button.Disabled = editor.FrameCount == 0;
		strip.Refresh();
		UpdatePlay();
		lastFrame = -1;
	}

	internal void UpdatePlay() => play.Icon = editor.Playing ? "pause" : "play_arrow";
	internal void DeleteSelection() => strip.DeleteSelection();
	internal void Duplicate() => strip.Duplicate();

	public override void Tick()
	{
		base.Tick();
		if ( number.HasFocus || lastFrame == editor.Frame ) return;
		lastFrame = editor.Frame;
		number.Text = editor.FrameCount == 0 ? "" : lastFrame.ToString();
	}
}
