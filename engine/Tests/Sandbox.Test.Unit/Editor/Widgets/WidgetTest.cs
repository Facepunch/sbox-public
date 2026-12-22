#if PANEL_WIDGETS
using Editor;
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;

namespace EditorTests.Widgets;

/// <summary>
/// Widgets with no windows behind them, on one made-up display. They're main thread only and share who has the mouse and
/// keyboard, so none of these run alongside each other.
/// </summary>
public abstract class WidgetTest
{
	Func<WidgetHost, IWidgetWindow> _createWindow;

	/// <summary>
	/// The theme reads its file once, when it's first used, so have it do that with the game folder mounted.
	/// </summary>
	[ClassInitialize( InheritanceBehavior.BeforeEachDerivedClass )]
	public static void LoadTheme( TestContext context )
	{
		MountGame();
		RuntimeHelpers.RunClassConstructor( typeof( Theme ).TypeHandle );
		EngineFileSystem.Shutdown();
	}

	/// <summary>
	/// Mount the game folder of the repository these tests are in, and return it.
	/// </summary>
	private protected static string MountGame()
	{
		var root = new DirectoryInfo( AppContext.BaseDirectory );
		while ( root is not null && !Directory.Exists( Path.Combine( root.FullName, "game", "core", "fonts" ) ) ) root = root.Parent;
		Assert.IsNotNull( root, "Run from the repository, for its fonts and theme." );

		var game = Path.Combine( root.FullName, "game" );
		EngineFileSystem.Shutdown();
		EngineFileSystem.Initialize( game, skipBaseFolderInit: true );
		return game;
	}

	[TestInitialize]
	public void SetUpWidgets()
	{
		ThreadSafe.MarkMainThread();

		_createWindow = WidgetHost.CreateWindow;
		WidgetHost.CreateWindow = null;
		ScreenUnits.Override = [new ScreenInfo( new Rect( 0, 0, 1920, 1080 ), new Rect( 0, 0, 1920, 1040 ), 1 )];
		WidgetInput.Reset();
	}

	[TestCleanup]
	public void TearDownWidgets()
	{
		foreach ( var widget in _windows ) widget.Destroy();
		_windows.Clear();
		PostedEvents.Flush();

		Widget.SetApplicationStyles( "" );
		WidgetInput.Reset();
		ScreenUnits.Override = null;
		WidgetHost.CreateWindow = _createWindow;
	}

	readonly List<Widget> _windows = new();

	/// <summary>
	/// A window that's destroyed after the test.
	/// </summary>
	private protected T Window<T>( T widget ) where T : Widget
	{
		_windows.Add( widget );
		return widget;
	}

	private protected TestWidget Window( int width = 200, int height = 100 ) => Window( new TestWidget( "window" ) { Size = new Vector2( width, height ), Position = 0 } );

	private protected static void Press( Widget window, Vector2 at, MouseButtons button = MouseButtons.Left, bool doubleClick = false )
		=> WidgetInput.MousePressed( window, button, at, 0, doubleClick );

	private protected static void Release( Widget window, Vector2 at, MouseButtons button = MouseButtons.Left )
		=> WidgetInput.MouseReleased( window, button, at, 0 );

	private protected static void Move( Widget window, Vector2 at ) => WidgetInput.MouseMoved( window, at, 0 );

	private protected static void Key( Widget window, KeyCode key, string text = null, KeyboardModifiers modifiers = 0 )
	{
		var press = new KeyPress { Key = key, Modifiers = modifiers };
		WidgetInput.Key( window, press, true );
		if ( text is not null ) WidgetInput.Text( window, text );
		WidgetInput.FlushHeldKey();
		WidgetInput.Key( window, press, false );
	}
}

/// <summary>
/// A widget that wants to be some size, and writes down what happens to it.
/// </summary>
internal class TestWidget : Widget
{
	public List<string> Log = new();

	public Vector2 Hint = new( -1, -1 );
	public Vector2 MinHint = new( -1, -1 );

	/// <summary>It wants to be this many square units, however wide it is.</summary>
	public int Area;

	/// <summary>Take presses, rather than leave them for the parent.</summary>
	public bool Takes;

	public bool Types;

	/// <summary>How many times it was asked to redraw.</summary>
	public int Updates;

	public TestWidget( string name = "", Widget parent = null ) : base( parent )
	{
		Name = name;
	}

	/// <summary>Everything that happened since this was last asked.</summary>
	public string Taken()
	{
		var log = string.Join( ' ', Log );
		Log.Clear();
		return log;
	}

	protected override Vector2 SizeHint() => Layout is null ? Hint : base.SizeHint();
	protected override Vector2 MinimumSizeHint() => Layout is null ? MinHint : base.MinimumSizeHint();

	internal override bool HasHeightForWidth => Layout is null ? Area > 0 : base.HasHeightForWidth;
	internal override int HeightForWidth( int width )
		=> Layout is not null ? base.HeightForWidth( width ) : Area > 0 ? (Area + Math.Max( width, 1 ) - 1) / Math.Max( width, 1 ) : -1;

	internal override bool IsTextInput => Types;

	public override void Update()
	{
		Updates++;
		base.Update();
	}

	void Note( string what ) => Log.Add( what );

	protected override void OnMousePress( MouseEvent e )
	{
		base.OnMousePress( e );
		Note( "press" );
		if ( Takes ) e.Accepted = true;
	}

	protected override void OnMouseReleased( MouseEvent e )
	{
		Note( "release" );
		base.OnMouseReleased( e );
		if ( Takes ) e.Accepted = true;
	}

	protected override void OnDoubleClick( MouseEvent e )
	{
		Note( "double" );
		if ( Takes ) e.Accepted = true;
	}

	protected override void OnMouseClick( MouseEvent e ) => Note( "click" );
	protected override void OnMouseMove( MouseEvent e ) => Note( $"move:{e.LocalPosition.x},{e.LocalPosition.y}" );
	protected override void OnMouseEnter() => Note( "enter" );
	protected override void OnMouseLeave() => Note( "leave" );
	protected override void OnContextMenu( ContextMenuEvent e ) => Note( "menu" );

	protected override void OnMouseWheel( WheelEvent e )
	{
		Note( "wheel" );
		if ( Takes ) e.Accept();
	}

	protected override void OnKeyPress( KeyEvent e )
	{
		Note( $"key:{e.Key}:{e.Text}" );
		if ( Takes ) e.Accepted = true;
	}

	protected override void OnFocus( FocusChangeReason reason ) => Note( $"focus:{reason}" );
	protected override void OnBlur( FocusChangeReason reason ) => Note( $"blur:{reason}" );
	protected override void OnResize() => Note( $"resize:{Size.x},{Size.y}" );
	protected override void OnVisibilityChanged( bool visible ) => Note( visible ? "shown" : "hidden" );
	public override void OnDestroyed() => Note( "destroyed" );
}
#endif
