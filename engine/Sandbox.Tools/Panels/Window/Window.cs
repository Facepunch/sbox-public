using System;
using System.Text;

namespace Editor;

/// <summary>
/// A window with a title bar, and places for a menu, tool bars, a canvas and a status bar.
/// </summary>
public partial class Window : Widget
{
	/// <summary>
	/// Every window there is.
	/// </summary>
	public static List<Window> All = new();

	const WindowFlags DialogWindowFlags = WindowFlags.Customized | WindowFlags.Dialog;

	sealed class BarPlace
	{
		public ToolBar Bar;
		public ToolbarPosition Position;
	}

	readonly List<BarPlace> _bars = new();
	readonly Layout _rows;

	/// <summary>
	/// A window that starts hidden, and belongs to the parent's window if there's a parent.
	/// </summary>
	public Window( Widget parent = null ) : base( false )
	{
		Create( parent, WindowFlags.Window );
		All.Add( this );

		_rows = Layout.Column();
		Layout = _rows;
		ArrangesItself = true;

		MenuWidget = new TitleBar( this, this is EditorMainWindow );
		DeleteOnClose = true;

		SetWindowIcon( "logo_rounded.png" );
	}

	internal override void OnDestroying()
	{
		All.Remove( this );
		base.OnDestroying();
	}

	internal override bool DrawsWindowFrame => !TitleBar.HasSystemTitleBar;

	/// <summary>
	/// The text on the title bar.
	/// </summary>
	public string Title
	{
		get => WindowTitle;
		set
		{
			WindowTitle = value;
			if ( MenuWidget is TitleBar tb ) tb.Title = value;
		}
	}

	/// <summary>
	/// What fills the window, between the bars. The one it replaces is destroyed.
	/// </summary>
	public Widget Canvas
	{
		get;
		set => SetPart( ref field, value );
	}

	/// <summary>
	/// The menu at the top, in the title bar or instead of it.
	/// </summary>
	public virtual MenuBar MenuBar
	{
		get => MenuWidget as MenuBar ?? (MenuWidget as TitleBar)?.MenuBar;
		set => MenuWidget = value;
	}

	/// <summary>
	/// What's along the top of the window: its title bar, unless it's given something else. The one it replaces is destroyed.
	/// </summary>
	public Widget MenuWidget
	{
		get;
		set => SetPart( ref field, value );
	}

	/// <summary>
	/// The bar along the bottom. A window has one unless this is set to null. It's made when it's asked for, or shown.
	/// </summary>
	public StatusBar StatusBar
	{
		get
		{
			if ( !_choseStatusBar && IsValid ) StatusBar = new StatusBar( this );
			return field;
		}
		set
		{
			_choseStatusBar = true;
			SetPart( ref field, value );
		}
	}

	bool _choseStatusBar;

	void SetPart<T>( ref T part, T value ) where T : Widget
	{
		if ( part == value ) return;

		var old = part;
		part = value;
		if ( value is not null ) value.Parent = this;
		ArrangeRows();
		old?.Destroy();
	}

	/// <summary>
	/// Initialises the window at the centre of the screen (or main editor window if one is present) by default.
	/// </summary>
	public bool StartCentered { get; set; } = true;

	/// <summary>
	/// Put everything that's in the window in its place again.
	/// </summary>
	void ArrangeRows()
	{
		if ( _rows is null || !IsValid ) return;

		_rows.Clear( false );

		if ( MenuWidget is { IsValid: true } menu ) _rows.Add( menu );
		AddBars( _rows, ToolbarPosition.Top );

		var middle = _rows.AddRow( 1 );
		AddBars( middle, ToolbarPosition.Left );
		if ( Canvas is { IsValid: true } canvas ) middle.Add( canvas, 1 );
		else middle.AddStretchCell( 1 );
		AddBars( middle, ToolbarPosition.Right );

		AddBars( _rows, ToolbarPosition.Bottom );
		if ( _choseStatusBar && StatusBar is { IsValid: true } status ) _rows.Add( status );
	}

	void AddBars( Layout layout, ToolbarPosition position )
	{
		foreach ( var place in _bars )
		{
			if ( place.Position == position && place.Bar is { IsValid: true } bar ) layout.Add( bar );
		}
	}

	/// <summary>
	/// Add a tool bar along an edge, or move one there.
	/// </summary>
	public void AddToolBar( ToolBar bar, ToolbarPosition position = ToolbarPosition.Top )
	{
		_bars.RemoveAll( x => x.Bar == bar || !x.Bar.IsValid );
		_bars.Add( new BarPlace { Bar = bar, Position = position } );
		bar.Parent = this;
		ArrangeRows();
	}

	/// <summary>
	/// Take a tool bar off the window. It's hidden, not destroyed.
	/// </summary>
	public void RemoveToolBar( ToolBar bar )
	{
		if ( _bars.RemoveAll( x => x.Bar == bar ) == 0 ) return;
		bar.Hide();
		ArrangeRows();
	}

	/// <summary>
	/// Save the window's dock and toolbar layout as a Base64 string.
	/// </summary>
	public string SaveState( int version = 0 )
	{
		var text = new StringBuilder( $"bars {version}" );
		foreach ( var place in _bars )
		{
			if ( place.Bar.IsValid ) text.Append( $"\n{(int)place.Position} {(place.Bar.Hidden ? 0 : 1)} {place.Bar.Name}" );
		}

		return Convert.ToBase64String( Encoding.UTF8.GetBytes( text.ToString() ) );
	}

	/// <summary>
	/// Restore a layout previously captured by <see cref="SaveState"/>.
	/// </summary>
	public void RestoreState( string state )
	{
		var lines = Encoding.UTF8.GetString( DecodeLayoutState( state ) ).Split( '\n' );
		if ( lines[0] != "bars 0" ) return;

		var restored = new List<BarPlace>();

		foreach ( var line in lines.AsSpan( 1 ) )
		{
			var parts = line.Split( ' ', 3 );
			if ( parts.Length != 3 || !int.TryParse( parts[0], out var position ) ) continue;
			if ( _bars.Find( x => x.Bar.IsValid && x.Bar.Name == parts[2] ) is not { } place ) continue;

			_bars.Remove( place );
			restored.Add( place );
			place.Position = (ToolbarPosition)position;
			place.Bar.Visible = parts[1] != "0";
		}

		// Any it doesn't know go after the ones it does
		_bars.InsertRange( 0, restored );
		ArrangeRows();
	}

	protected override void OnResize()
	{
		base.OnResize();

		// Force redraw the titlebar so that we can change the maximize button
		if ( MenuWidget is TitleBar tb ) tb.Update();
	}

	internal override void OnWindowStateChanged()
	{
		base.OnWindowStateChanged();
		if ( MenuWidget is TitleBar tb ) tb.Update();
	}

	internal override void ShowStatusTip( string tip )
	{
		if ( _choseStatusBar && StatusBar is { IsValid: true } status ) status.ShowMessage( tip, 0 );
	}

	/// <summary>
	/// Whether this is a dialog, which has nothing but a close button.
	/// </summary>
	public bool IsDialog
	{
		get => WindowFlags.Contains( DialogWindowFlags );
		set
		{
			if ( IsDialog == value ) return;
			WindowFlags = value ? DialogWindowFlags : WindowFlags.Window;
			if ( MenuWidget is TitleBar tb ) tb.RefreshButtons();
		}
	}

	/// <summary>
	/// Whether the title bar has a button to close the window.
	/// </summary>
	public bool CloseButtonVisible
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;
			if ( MenuWidget is TitleBar tb ) tb.RefreshButtons();
		}
	} = true;

	public override void SetWindowIcon( string name )
	{
		base.SetWindowIcon( name );
		if ( MenuWidget is TitleBar tb ) tb.IconPixmap = Pixmap.FromFile( name );
	}

	public override void SetWindowIcon( Pixmap icon )
	{
		base.SetWindowIcon( icon );
		if ( MenuWidget is TitleBar tb ) tb.IconPixmap = icon;
	}

	public override void Show()
	{
		// Unless it's back where it was
		if ( StartCentered && !_restoredPlace ) Center();

		_ = StatusBar;
		base.Show();
	}

	public override void Close()
	{
		SaveToStateCookie();
		base.Close();
	}

	/// <summary>
	/// TODO this was a test, get rid of it
	/// </summary>
	public void Clear()
	{
		if ( !IsValid ) return;

		if ( MenuWidget is not TitleBar { HasMenuBar: false } ) MenuBar?.Clear();
		Canvas = null;
	}

	protected override void OnClosed()
	{
		SaveToStateCookie();
		base.OnClosed();
	}

	protected override void OnBlur( FocusChangeReason reason )
	{
		base.OnBlur( reason );
		SaveToStateCookie();
	}

	/// <summary>
	/// Position the window at the centre of the screen, or main editor window if one is present.
	/// </summary>
	public void Center() => CenterWindow();
}
