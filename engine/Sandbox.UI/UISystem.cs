using Sandbox.Engine;
using Sandbox.Internal;

using Sandbox.Rendering;
using Sandbox.UI;

namespace Sandbox;

/// <summary>
/// Holds onto a list of root panels to tick, input and draw
/// </summary>
internal partial class UISystem
{

	internal PanelInput Input
	{
		get;
		set
		{
			field = value;
			field.Owner = this;
		}
	}

	internal UISystem()
	{
		Input = new();
	}

	internal readonly PaintCommandList GlobalCommandList = UIHost.CreateCommands( "UI" );

	internal List<RootPanel> RootPanels = new();
	internal List<Panel> DeletionList = new();
	internal InputEventQueue InputEventQueue = new();

	/// <summary>
	/// Roots participating in frame and input processing. Keep RootPanels for maintenance and teardown.
	/// Use indices because panel callbacks can add or remove roots during iteration.
	/// </summary>
	internal ActiveRootEnumerable GetActiveRoots( bool reverse = false ) => new( this, reverse );

	/// <summary>
	/// Tooltips for the panels in this UI. Each instance has its own, so a tooltip in one window
	/// has nothing to do with the game screen's.
	/// </summary>
	internal TooltipSystem Tooltips { get; } = new();

	/// <summary>
	/// Where popups in this UI open. Null floats them in the panel root, which is what a game
	/// wants; a window puts each one in an OS window of its own.
	/// </summary>
	internal IPopupHost PopupHost { get; set; }

	// focus
	internal Panel CurrentFocus { get; set; }
	internal Panel NextFocus { get; set; }
	internal bool FocusPendingChange { get; set; }

	/// <summary>
	/// The deepest panel at this position across every root, topmost root first.
	/// </summary>
	internal Panel FindPanelAt( Vector2 position )
	{
		foreach ( var root in GetActiveRoots( reverse: true ) )
		{
			var hit = UISurface.FindPanelAt( root, position, null );
			if ( hit is not null ) return hit;
		}

		return null;
	}

	internal void AddRoot( RootPanel rootPanel )
	{
		if ( RootPanels.Contains( rootPanel ) )
			throw new System.Exception( "Adding root panel twice" );

		RootPanels.Add( rootPanel );
	}

	internal void RemoveRoot( RootPanel rootPanel )
	{
		RootPanels.Remove( rootPanel );
	}

	internal void DeleteAllRoots()
	{
		var deleteList = new List<RootPanel>( RootPanels );
		foreach ( var rootPanel in deleteList )
		{
			rootPanel.Delete( true );

			// User can override Delete/OnDelete, so let's make sure we always remove from lists
			rootPanel.RemoveFromLists();
			RootPanels.Remove( rootPanel );
		}

		RunDeferredDeletion( true );
		DeletionList.Clear();
	}

	internal void Render( float opacity = 1.0f )
	{
		using ( Performance.Scope( "Execute Command Lists" ) )
		{
			UIHost.DrawAttributes().SetCombo( "D_WORLDPANEL", 0 );
			GlobalCommandList.ExecuteOnRenderThread();
		}
	}

	/// <summary>
	/// A hash of what <see cref="Render"/> draws, which is the same for as long as the picture is. Null when that isn't
	/// known: something in it changes by itself, besides the textures in <paramref name="except"/>.
	/// </summary>
	internal int? HashPicture( List<Texture> except )
	{
		var hash = new HashCode();

		foreach ( var root in GetActiveRoots( reverse: true ) )
		{
			if ( root.RenderedManually || root.IsWorldPanel ) continue;
			if ( !root.TryHashPicture( except, ref hash ) ) return null;
		}

		return hash.ToHashCode();
	}

	internal void CombineCommandLists()
	{
		GlobalCommandList.Reset();

		foreach ( var root in GetActiveRoots( reverse: true ) )
		{
			if ( root.RenderedManually || root.IsWorldPanel ) continue;

			GlobalCommandList.InsertList( root.PanelCommandList );
		}
	}



	/// <summary>
	/// Lay every root panel out at <see cref="Size"/> and turn them into command lists. This is
	/// the half of the frame that has nothing to do with input, so any surface can drive it.
	/// </summary>
	internal void LayoutAndBuild()
	{
		using ( Performance.Scope( "Pre Layout" ) )
		{
			PreLayout();
		}

		using ( Performance.Scope( "Deferred Deletion" ) )
		{
			RunDeferredDeletion();
		}

		using ( Performance.Scope( "Layout" ) )
		{
			Layout();
		}

		using ( Performance.Scope( "Post Layout" ) )
		{
			PostLayout();
		}

		using ( Performance.Scope( "Deferred Deletion" ) )
		{
			RunDeferredDeletion();
		}

		using ( Performance.Scope( "Build Command Lists" ) )
		{
			BuildCommandLists();
		}

		using ( Performance.Scope( "Combine Command Lists" ) )
		{
			CombineCommandLists();
		}
	}

	internal void DirtyAllStyles()
	{
		for ( int i = RootPanels.Count() - 1; i >= 0; i-- )
		{
			if ( !RootPanels[i].IsValid ) continue;
			RootPanels[i].DirtyStylesRecursive();
		}
	}

	internal void TickPanels()
	{
		RootPanels.RemoveAll( x => x == null );

		// Release held input before skipping a suspended scene's panels.
		if ( NextFocus?.IsContextSuspended == true ) ReleaseFocusSubtree( NextFocus );
		if ( CurrentFocus?.IsContextSuspended == true ) ReleaseFocusSubtree( CurrentFocus );
		if ( Panel.MouseCapture?.IsContextSuspended == true ) Panel.MouseCapture.SetMouseCapture( false );

		if ( Input.Active?.IsContextSuspended == true || Input.Hovered?.IsContextSuspended == true )
		{
			Input.CancelPointerInteraction();
			Input.SetHovered( null );
			Input.Clear();
			Tooltips.Clear();
		}

		using var sources = new StyleParser.SourceBatch();
		foreach ( var root in GetActiveRoots() )
		{
			root.TickInternal();
		}
	}

	internal void PreLayout()
	{
		var screenRect = new Rect( 0, 0, Size.x, Size.y );

		foreach ( var root in GetActiveRoots() )
		{
			root.PreLayout( screenRect );
		}
	}

	internal void Layout()
	{
		foreach ( var root in GetActiveRoots() )
		{
			root.CalculateLayout();
		}
	}

	internal void PostLayout()
	{
		foreach ( var root in GetActiveRoots() )
		{
			root.PostLayout();
		}
	}

	internal void BuildCommandLists()
	{
		ThreadSafe.AssertIsMainThread();

		foreach ( var root in GetActiveRoots() )
		{
			root.PrepareForDraw();

			root.BuildCommandList();
		}
	}

	/// <summary>
	/// The input half of a frame for a surface that isn't the game screen - no game input context,
	/// no cursor visibility rules, just hover, focus and events for our own root panels.
	/// </summary>
	internal void TickSurfaceInput( bool allowMouseInput )
	{
		foreach ( var root in GetActiveRoots() )
		{
			root.TickInputInternal();
		}

		Input.Tick( GetScreenInputRoots(), allowMouseInput );

		TickFocus();

		// With nothing focused the keys go to the root, so a surface can have window wide shortcuts
		// instead of dropping every key press
		InputEventQueue.TickFocused( CurrentFocus ?? GetActiveRoots().FirstOrDefault() );
		InputEventQueue.Tick( Input.Hovered, Input.Active );

		Tooltips.SetHovered( allowMouseInput ? Input.Hovered : null, Input.CursorPosition );
		Tooltips.Frame( Input.CursorPosition, allowMouseInput );
	}





	internal readonly List<RootPanel> _worldInputPanels = new();



	/// <summary>
	/// This panel should get deleted at some point
	/// </summary>
	internal void AddDeferredDeletion( Panel panel )
	{
		Assert.NotNull( panel );

		DeletionList.Add( panel );
	}

	/// <summary>
	/// Delete all panels that were deferred and are no longer playing outro transitions, or whose parent isn't drawn
	/// </summary>
	internal void RunDeferredDeletion( bool force = false )
	{
		for ( int i = 0; i < DeletionList.Count; i++ )
		{
			var p = DeletionList[i];

			// Hotload can clear the reference; an ancestor can finish deletion before this outro.
			if ( !p.IsValid() )
			{
				DeletionList.RemoveAt( i );
				i--;
				continue;
			}

			// An outro under a parent that isn't drawn can't be seen, and never ends: hidden panels don't lay out their
			// children, so its transitions don't advance. Waiting on it would keep the panel, and what it draws (a background
			// image's texture), for as long as the parent stays hidden.
			if ( !force && p.HasActiveTransitions && (p.Parent?.IsVisible ?? false) ) continue;

			try
			{
				p.Delete( true );
			}
			catch ( System.Exception ex )
			{
				Log.Warning( ex, $"Exception while deferred-deleting {p}" );
			}

			DeletionList.RemoveAt( i );
			i--;
		}
	}

	internal void OnHotload()
	{
		for ( int i = 0; i < RootPanels.Count(); i++ )
		{
			if ( !RootPanels[i].IsValid ) continue;
			RootPanels[i].OnHotloaded();
		}
	}

	internal void OnLanguageChanged()
	{
		for ( int i = 0; i < RootPanels.Count(); i++ )
		{
			if ( !RootPanels[i].IsValid ) continue;
			RootPanels[i].LanguageChanged();
		}
	}

	internal void Clear()
	{
		// Clear any dangling tooltip panel references before destroying the tree.
		Tooltips.Clear();

		// Use immediate deletion so child panels are recursively cleaned up
		// right now. The default (deferred) path just queues an outro
		// animation and adds to DeletionList — but during shutdown there
		// is no next frame to process deferred deletions, so child panels
		// and their owned textures (gradients, text blocks, avatars) would
		// survive until GC, leaving native strong handles un-released.
		foreach ( var rp in RootPanels.ToArray() )
		{
			try
			{
				rp.Delete( immediate: true );
			}
			catch ( System.Exception e )
			{
				Log.Warning( e );
			}
		}

		// A panel that was detached from its parent and queued for deletion is in no
		// root's tree, so the loop above never reaches it. Nothing will run the pump
		// after this, so delete them now or they keep whatever they own - scene panels
		// keep an entire Scene alive.
		RunDeferredDeletion( true );

		RootPanels.Clear();
		DeletionList.Clear();

		// Drop the entire input subsystem — replaces it wholesale so we
		// don't need to chase individual panel references inside PanelInput,
		// MouseButtonState, InputEventQueue, etc.
		Input = new();
		InputEventQueue = new();
		CurrentFocus = null;
		NextFocus = null;
	}
}
