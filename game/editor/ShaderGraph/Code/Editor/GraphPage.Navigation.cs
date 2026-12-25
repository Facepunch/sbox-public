using Sandbox;
using Sandbox.UI;
using Sandbox.UI.Construct;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Editor.ShaderGraph;

internal sealed partial class GraphPage
{
	private enum Framing { None, All, Selection, RevealSelection }
	private Framing framing;
	private bool initialized;

	// Keep cameras and selections separate from graph edits and undo history.
	private readonly record struct GroupView( Vector2 Min, Vector2 Max, Framing Pending, string[] Selection );
	private readonly Dictionary<string, GroupView> views = new();
	private sealed record SavedView( string Revision, string Group, Vector2 Min, Vector2 Max, SurfacePreview.Orbit? Orbit, Dictionary<string, string> Thumbnails = null, bool Automatic = true, float Speed = 1 )
	{
		public static SavedView Read( string value )
		{
			if ( string.IsNullOrEmpty( value ) ) return null;
			try { return JsonSerializer.Deserialize<SavedView>( value ); }
			catch ( JsonException ) { return null; }
		}
	}

	private static string ViewKey( string path ) => $"ShaderGraph.View.{path}";
	private SavedView openingView;
	private GraphDocument.GroupBoundary openingGroup;

	private void PrepareView( SavedView saved )
	{
		preview.OpeningOrbit = saved?.Orbit;
		if ( saved != null )
		{
			preview.Playback.Speed = saved.Speed;
			preview.Playback.Automatic = saved.Automatic;
			if ( saved.Thumbnails != null )
				foreach ( var (id, port) in saved.Thumbnails )
					if ( document.Contains( id ) ) thumbnails[id] = port;
		}
		if ( saved != null && saved.Revision == savedFiles.Graph &&
			(saved.Group == null || document.FindNodeOrDefault( saved.Group )?.Kind == GraphDocument.GroupType) &&
			saved.Min.IsFinite && saved.Max.IsFinite && saved.Max.x > saved.Min.x && saved.Max.y > saved.Min.y )
			openingView = saved;

		openingGroup = SyncLevel( openingView?.Group );
	}

	private void RestoreView()
	{
		initialized = true;
		// A background tab may have been edited before its first activation.
		if ( openingView is {} saved && saved.Revision == savedFiles.Graph &&
			(saved.Group == null || document.Contains( saved.Group )) )
		{
			level = saved.Group;
			view.SetView( saved.Min, saved.Max );
		}
		else
		{
			if ( openingGroup != null ) ClearNodes();
			framing = Framing.All;
		}
		openingView = null;
	}

	private void SaveView()
	{
		if ( !initialized || framing != Framing.None ) return;
		ProjectCookie.Set( ViewKey( path ), new SavedView( savedFiles.Graph, level, view.ViewMin, view.ViewMax, preview.CaptureOrbit(), thumbnails.Count == 0 ? null : thumbnails, preview.Playback.Automatic, preview.Playback.Speed ) );
	}

	internal void BuildGroupPath( Sandbox.UI.Toolbar breadcrumbs )
	{
		if ( level == null ) return;
		breadcrumbs.AddButton( "", "arrow_upward", Leave ).Tooltip = "Leave group (Alt+Up or double-click empty space)";
		breadcrumbs.AddSeparator();
		breadcrumbs.AddButton( "Graph", "account_tree", () => Enter( null ) ).Tooltip = "Return to the main graph";
		foreach ( var group in GroupPath( level ) )
		{
			var title = group.CustomTitle ?? "Group";
			breadcrumbs.Add.Icon( "chevron_right" );
			if ( group.Id != level )
			{
				breadcrumbs.AddButton( title, null, () => Enter( group.Id ) ).Tooltip = $"Return to {title}";
				continue;
			}

			var current = breadcrumbs.Add.Label( title );
			current.Tooltip = title;
			current.Style.FlexShrink = 1;
			current.Style.MinWidth = 0;
			current.Style.WhiteSpace = WhiteSpace.NoWrap;
			current.Style.Overflow = OverflowMode.Hidden;
			current.Style.TextOverflow = TextOverflow.Ellipsis;
		}
	}

	private IEnumerable<GraphNode> GroupPath( string id )
	{
		var path = new Stack<GraphNode>();
		while ( id != null )
		{
			var group = document.FindGroup( id );
			path.Push( group );
			id = group.GroupId;
		}
		return path;
	}

	internal void EnterSelection()
	{
		if ( SelectionCount == 1 && Selection.First() is { Kind: GraphDocument.GroupType } group ) Enter( group.Id );
	}

	internal void Leave()
	{
		if ( level != null ) Enter( document.FindGroup( level ).GroupId );
	}

	internal void Enter( string group ) => Navigate( group, null );

	private void Navigate( string group, string[] selection )
	{
		views[level ?? ""] = new( view.ViewMin, view.ViewMax, framing, SelectedIds() );

		level = group;
		if ( views.TryGetValue( group ?? "", out var previous ) )
		{
			view.SetView( previous.Min, previous.Max );
			selection ??= previous.Selection;
			framing = previous.Pending;
		}
		else framing = Framing.All;

		Rebuild( selection ?? [] );
		if ( view.IsVisible ) owner?.ShowGroupPath();
	}

	private ShaderSocket highlighted;

	internal void FocusIssue( GraphDiagnostic issue )
	{
		if ( issue.Node == null || document.FindNodeOrDefault( issue.Node ) == null )
		{
			owner.Hint( issue.Message );
			return;
		}
		FocusNode( issue.Node );
		ClearHighlight();
		if ( issue.Socket == null ) return;
		var key = (issue.Node, issue.Socket);
		highlighted = inputSockets.GetValueOrDefault( key ) ?? outputs.GetValueOrDefault( key );
		if ( highlighted == null ) return;
		highlighted.Highlight = issue.Severity == "Warning" ? "warning" : "error";
		highlighted.Panel?.AddClass( highlighted.Highlight );
	}

	private void ClearHighlight()
	{
		if ( highlighted == null ) return;
		highlighted.Panel?.RemoveClass( highlighted.Highlight );
		highlighted.Highlight = null;
		highlighted = null;
	}

	internal void FocusNode( string id )
	{
		if ( document.FindNodeOrDefault( id ) is not {} model ) return;
		if ( model.GroupId != level ) Navigate( model.GroupId, [id] );
		else if ( nodes.TryGetValue( id, out var item ) ) view.Select( item );
		framing = Framing.Selection;
	}

	// A search can switch levels. Measure the new panels before framing the result.
	internal void FrameIfReady()
	{
		if ( reloadNodes && PendingEdit == null )
		{
			reloadNodes = false;
			Rebuild( SelectedIds() );
			preview.RefreshGraph();
		}

		if ( framing == Framing.None || view.Box.Rect.Width <= 0 ) return;
		if ( nodes.Values.Any( n => n.Panel is { Style.Display: not DisplayMode.None, Box.Rect.Width: <= 0 } ) ) return;
		if ( framing == Framing.RevealSelection ) view.RevealSelection();
		else view.Frame( framing == Framing.Selection );
		framing = Framing.None;
	}
}
