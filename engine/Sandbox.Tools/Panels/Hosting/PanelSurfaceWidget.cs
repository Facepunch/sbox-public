using Sandbox.Diagnostics;
using Sandbox.UI;
using System;

namespace Editor;

/// <summary>
/// Any panels, inside a widget. They're part of the window the widget is in: they're drawn with it, and get the mouse and
/// keyboard whenever the widget lets them have it, by leaving its handlers to these.
/// </summary>
internal class PanelSurfaceWidget : Frame
{
	/// <summary>
	/// What's drawn. Put panels in <see cref="PanelSurface.Root"/>.
	/// </summary>
	public PanelSurface Surface { get; }

	/// <summary>
	/// Makes no difference: a window draws everything in it together, and only what changed costs anything.
	/// </summary>
	public float MaxFramesPerSecond { get; set; }

	/// <summary>
	/// Counts the frames it's on screen for. Drawing it is part of the window's time.
	/// </summary>
	public PerformanceStats.Timings FrameTiming { get; set; }

	/// <summary>
	/// What's behind the panels.
	/// </summary>
	public Color BackgroundColor
	{
		get;
		set
		{
			field = value;
			Surface.Root.Style.BackgroundColor = value;
		}
	}

	/// <summary>
	/// Called each frame it's on screen, before the panels are laid out.
	/// </summary>
	public Action OnPreFrame { get; set; }

	public PanelSurfaceWidget( Widget parent = null ) : base( parent )
	{
		Surface = new PanelSurface( this );
		BackgroundColor = Color.Black;
		FocusMode = FocusMode.Click;
		MouseTracking = true;
		AcceptDrops = true;
	}

	/// <summary>
	/// There's nothing of its own to shut down.
	/// </summary>
	internal static void ShutdownRendering() { }

	/// <summary>
	/// Its window draws it.
	/// </summary>
	internal static void RenderAll() { }

	internal override bool HostsPanels => true;

	internal override bool IsTextInput => Surface.Focus?.AcceptsImeInput == true;

	private protected override WidgetPanel CreatePanel()
	{
		var panel = base.CreatePanel();
		Surface.Root.Parent = panel;
		return panel;
	}

	/// <summary>
	/// The panels outlive the window they were in: they go into the next one.
	/// </summary>
	private protected override void OnPanelDetached( WidgetPanel panel )
	{
		base.OnPanelDetached( panel );
		if ( Surface.Root.IsValid ) Surface.Root.Parent = null;
	}

	internal override void OnDestroying()
	{
		base.OnDestroying();
		Surface.Root.Delete( true );
	}

	void PreFrame()
	{
		if ( !IsValid ) return;

		using var _ = FrameTiming is { } timing ? timing.Scope() : default;
		OnPreFrame?.Invoke();
	}

	UISurface WindowSurface => (GetWindow().Host?.Native as WidgetWindow)?.Surface;

	//
	// Input
	//

	protected override void OnMousePress( MouseEvent e )
	{
		WidgetInput.PassToPanels = true;
		e.Accepted = true;
	}

	protected override void OnMouseReleased( MouseEvent e )
	{
		WidgetInput.PassToPanels = true;
		e.Accepted = true;
	}

	protected override void OnDoubleClick( MouseEvent e )
	{
		WidgetInput.PassToPanels = true;
		e.Accepted = true;
	}

	protected override void OnMouseWheel( WheelEvent e )
	{
		WidgetInput.PassToPanels = true;
		e.Accept();
	}

	protected override void OnKeyPress( KeyEvent e )
	{
		WidgetInput.PassToPanels = true;
		e.Accepted = true;
	}

	protected override void OnKeyRelease( KeyEvent e )
	{
		WidgetInput.PassToPanels = true;
		e.Accepted = true;
	}

	protected override void OnBlur( FocusChangeReason reason )
	{
		base.OnBlur( reason );

		// The window may only have lost the keyboard for now, and the panel gets it back with the window
		if ( reason is FocusChangeReason.ActiveWindow or FocusChangeReason.Popup ) return;
		Surface.Focus?.Blur();
	}

	//
	// Drag and drop
	//

	bool _dragging;

	/// <summary>
	/// A drag from another widget (the asset browser) or the desktop, handed to the panels: the one under it hears
	/// "ondrop" and says whether it takes the files.
	/// </summary>
	public override void OnDragHover( DragEvent ev )
	{
		if ( WindowSurface is not { } surface ) return;

		if ( !_dragging )
		{
			_dragging = true;
			surface.DragEnter( DraggedFiles( ev.Data ), ev.Data?.Text );
		}

		ev.Action = ToAction( surface.DragOver( (WindowOffset + ev.LocalPosition) * DpiScale ) );
	}

	public override void OnDragLeave()
	{
		if ( !_dragging ) return;
		_dragging = false;
		WindowSurface?.DragLeave();
	}

	public override void OnDragDrop( DragEvent ev )
	{
		if ( WindowSurface is not { } surface ) return;

		if ( !_dragging ) surface.DragEnter( DraggedFiles( ev.Data ), ev.Data?.Text );
		_dragging = false;

		ev.Action = ToAction( surface.Drop( (WindowOffset + ev.LocalPosition) * DpiScale ) );
	}

	static DropAction ToAction( Sandbox.UI.DropAction action ) => action switch
	{
		Sandbox.UI.DropAction.None => DropAction.Ignore,
		Sandbox.UI.DropAction.Move => DropAction.Move,
		_ => DropAction.Copy
	};

	/// <summary>The files a drag carries: the assets' paths, or the files from the desktop.</summary>
	static List<string> DraggedFiles( DragData data )
	{
		var files = new List<string>();
		if ( data is null ) return files;

		foreach ( var asset in data.Assets ?? [] )
		{
			if ( !string.IsNullOrWhiteSpace( asset.AssetPath ) ) files.Add( asset.AssetPath );
		}

		if ( files.Count == 0 && data.HasFileOrFolder && data.FileOrFolder is { } file ) files.Add( file );
		return files;
	}

	/// <summary>
	/// The panels in a widget.
	/// </summary>
	public sealed class PanelSurface
	{
		readonly PanelSurfaceWidget _widget;

		internal PanelSurface( PanelSurfaceWidget widget )
		{
			_widget = widget;
			Root = new ContentPanel( widget );
		}

		/// <summary>
		/// Covers the widget. Everything goes in here.
		/// </summary>
		public Panel Root { get; }

		/// <summary>
		/// Makes no difference: panels are the scale of the window they're in.
		/// </summary>
		public float Scale { get; set; } = 1;

		/// <summary>
		/// The panel in here that has the keyboard, or null.
		/// </summary>
		public Panel Focus => _widget.WindowSurface?.Focus is { } focus && (focus == Root || focus.IsAncestor( Root )) ? focus : null;
	}

	sealed class ContentPanel : Panel
	{
		readonly PanelSurfaceWidget _widget;

		public ContentPanel( PanelSurfaceWidget widget )
		{
			_widget = widget;
			Style.Position = PositionMode.Absolute;
			Style.Left = 0;
			Style.Top = 0;
			Style.Width = Length.Percent( 100 );
			Style.Height = Length.Percent( 100 );
			Style.Overflow = OverflowMode.Hidden;
			Style.PointerEvents = PointerEvents.All;
		}

		public override void Tick() => _widget.PreFrame();
	}
}
