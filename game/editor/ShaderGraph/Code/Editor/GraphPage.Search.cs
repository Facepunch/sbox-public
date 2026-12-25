using Sandbox.UI;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Editor.ShaderGraph;

internal sealed partial class GraphPage
{
	private const string FavouriteKey = "ShaderGraph.Favourites";
	private const string RecentKey = "ShaderGraph.RecentNodes";
	private static readonly HashSet<string> favourites = new( ShaderGraphWindow.ReadSavedList( EditorCookie, FavouriteKey ) );
	private static readonly List<string> recent = ShaderGraphWindow.ReadSavedList( EditorCookie, RecentKey );

	internal static bool IsFavourite( string type ) => favourites.Contains( type );
	internal static void ToggleFavourite( string type )
	{
		if ( !favourites.Remove( type ) ) favourites.Add( type );
		EditorCookie.Set( FavouriteKey, favourites.ToArray() );
	}

	internal void Replace( GraphNode node ) => Picker( node.Position, replace: node );

	internal void QuickAdd( NodeDefinition type )
	{
		if ( view.IsEditing || type is not { CanCreate: true } || !type.Supports( document.Domain ) ) return;
		Run( () => Insert( "Add " + type.DisplayName, () => document.AddNode( type.Name, level, InsertionPoint( true ) ) ) );
	}

	internal void ToggleMute()
	{
		if ( SelectionCount != 1 ) return;
		var node = Selection.First();
		bool muted = node.Bypass.Length > 0;
		if ( !muted && document.BypassPort( node ) == null ) return;
		Run( () => Edit( muted ? "Unmute Node" : "Mute Node", () => document.SetMuted( node, !muted ) ) );
	}

	internal void Unused( bool remove )
	{
		var unused = document.UnusedNodes();
		if ( unused.Length == 0 ) { owner.Hint( "No unused nodes." ); return; }
		if ( remove ) Run( () => EditSelection( "Remove Unused Nodes", () => { document.Remove( unused ); return []; } ) );
		else
		{
			var ids = unused.Select( n => n.Id ).ToHashSet();
			view.SetSelection( nodes.Values.Where( n => ids.Contains( n.Model.Id ) ) );
			if ( SelectionCount > 0 ) Frame();
			owner.Hint( $"{SelectionCount} unused here, {unused.Length} in this document." );
		}
	}

	private void Picker( Vector2 position, ShaderSocket source = null, Panel anchor = null, GraphNode replace = null )
	{
		if ( source is { IsOutput: true, Port: "Texture" } && document.Describe( source.Model )?.TextureOutput( source.Port ) != null )
		{
			owner.Hint( "Connect Texture to a texture input on a function or Custom Slang node. Use Result for sampled color." );
			return;
		}
		var point = view.PanelPositionToScreenPosition( view.CanvasToScreen( position ) );
		var popup = new GraphPopup( anchor ?? view, 308, cursor: anchor == null ? point : null );

		// The wire doesn't change while typing. Resolve its compatible ports once.
		var choices = new Dictionary<string, GraphSearch.Result>();
		var types = new List<NodeDefinition>();
		var outputs = replace == null ? null : document.ConnectedOutputs( replace );
		foreach ( var type in NodeCatalog.ForGraph( document.Domain ) )
		{
			if ( replace != null && !document.CanReplaceWith( replace, type, outputs ) ) continue;
			string port = null;
			if ( source != null && !type.TryGetConnectingPort( document, source.NodeId, source.Port, source.Width, !source.IsOutput, out port ) ) continue;
			types.Add( type );
			choices.Add( type.Name, new( type.DisplayName, type.Icon, type.Category == type.DisplayName ? null : type.Category, type.Description, Create ) );

			void Create() => Run( () =>
			{
				if ( replace != null )
					EditSelection( "Replace Node", () => [document.ReplaceNode( replace, type.Name ).Id] );
				else Insert( "Add " + type.DisplayName, () => document.AddNode( type.Name, level, position ), source, port );
				recent.Remove( type.Name );
				recent.Insert( 0, type.Name );
				if ( recent.Count > 5 ) recent.RemoveAt( 5 );
				EditorCookie.Set( RecentKey, recent.ToArray() );
			} );
		}

		string folder = null;
		var folders = types.ToLookup( type => type.Category ?? "Other" );
		var search = new GraphSearch( popup, replace != null ? "Replace with" : source == null ? "Search nodes" : "Search compatible nodes", Search, GraphSearch.Mode.Categories );
		if ( source == null && replace == null ) _ = IncludeFunctions();

		async Task IncludeFunctions()
		{
			try
			{
				var functions = await owner.FunctionMenu();
				if ( !popup.IsValid || !IsOpen || functions.Count == 0 ) return;
				foreach ( var function in functions )
				{
					if ( string.Equals( GraphAssets.Resolve( function.Name ), path, StringComparison.OrdinalIgnoreCase ) ) continue;
					types.Add( function );
					choices.Add( function.Name, new( function.DisplayName, function.Icon, function.Category, function.Description,
						() => _ = AddFunctionAsync( function.Name, position ) ) );
				}
				folders = types.ToLookup( type => type.Category ?? "Other" );
				search.RefreshResults();
			}
			catch ( Exception error )
			{
				if ( IsOpen ) Report( error );
			}
		}

		IEnumerable<GraphSearch.Result> Search( string query, bool browse )
		{
			var all = string.IsNullOrWhiteSpace( query );
			if ( !browse || !all ) folder = null;
			if ( folder != null )
			{
				yield return new( folder, "arrow_back", "Back", "Return to all folders.", () => folder = null, Navigate: true );
				foreach ( var type in folders[folder] ) yield return choices[type.Name] with { Detail = null };
				yield break;
			}

			if ( replace == null && IsFunction && level == null && document.MaterialOutput is { Kind: "FunctionResult" } )
			{
				var output = source?.IsOutput == true;
				var title = output ? "Function Output" : "Function Input";
				if ( title.Contains( query.Trim(), StringComparison.OrdinalIgnoreCase ) )
					yield return new( title, output ? "output" : "input", "Function",
						output ? "Return this value to callers." : "Expose an input to callers.",
						() => Run( () => AddPort( position, source ) ) );
			}
			if ( all )
			{
				foreach ( var name in favourites )
					if ( choices.TryGetValue( name, out var item ) ) yield return item with { Icon = "star", Detail = "Favourite" };
				foreach ( var name in recent )
					if ( !favourites.Contains( name ) && choices.TryGetValue( name, out var item ) ) yield return item with { Detail = "Recent" };
				if ( browse )
				{
					foreach ( var group in folders.OrderBy( g => g.Key ) )
						yield return new( group.Key, "folder", group.Count().ToString(), $"Browse {group.Key} nodes.", () => folder = group.Key, Navigate: true );
					yield break;
				}
			}
			foreach ( var type in NodeDefinition.Search( types, query ) )
				yield return choices[type.Name];
		}
	}

	// Dropping a wire on empty space creates and connects a public socket in a single edit.
	private void AddPort( Vector2 position, ShaderSocket source )
	{
		if ( source?.IsOutput == true )
		{
			EditSelection( "Add Function Output", () =>
			{
				document.AddFunctionOutput( document.NextOutputName(), null, source.NodeId, source.Port );
				return [document.MaterialOutput.Id];
			} );
			return;
		}

		Insert( "Add Function Input", () =>
		{
			var input = document.AddFunctionInput( document.NextInputName(), source is { Width: > 0 } ? source.Width : 1, null );
			input.Position = position;
			return input;
		}, source, "Result" );
	}

	internal void Find( Panel anchor )
	{
		var parameters = document.NamedParameters().ToDictionary( p => p.Node );
		var paths = new Dictionary<string, string>();
		string Location( string group )
		{
			if ( group == null ) return null;
			if ( !paths.TryGetValue( group, out var path ) )
				paths[group] = path = string.Join( " / ", GroupPath( group ).Select( g => g.CustomTitle ?? "Group" ) );
			return path;
		}

		var entries = document.NodeModels.Select( node =>
		{
			var type = node.Kind == null ? null : FunctionGraph.Describe( node, node.Kind );
			var display = NodeView.Describe( node, type, document );
			var parameter = parameters.GetValueOrDefault( node.Id );
			var location = Location( node.GroupId );
			var title = display.Name ?? "Unknown node";
			var detail = location ?? (!node.IsOutput && type?.DisplayName != title ? type?.DisplayName : null);
			var terms = $"{title} {type?.DisplayName} {location} {parameter?.Name} {parameter?.Key} {parameter?.Group}";
			var help = location != null ? $"{location} / {title}" : title;
			if ( parameter != null ) help += $" ({parameter.Binding}: {parameter.Key})";
			var result = new GraphSearch.Result( title, display.Icon, detail, help, () => FocusNode( node.Id ) );
			var binding = parameter == null ? null : result with { Title = parameter.Name, Detail = parameter.Group ?? parameter.Binding };
			return (result, terms, binding);
		} ).ToArray();

		IEnumerable<GraphSearch.Result> Filter( string query, bool parametersOnly )
		{
			var words = query.Split( ' ', StringSplitOptions.RemoveEmptyEntries );
			foreach ( var (result, terms, binding) in entries )
			{
				var item = parametersOnly ? binding : result;
				if ( item != null && Matches( terms, words ) ) yield return item;
			}

			static bool Matches( string terms, string[] words )
			{
				foreach ( var word in words )
					if ( !terms.Contains( word, StringComparison.OrdinalIgnoreCase ) ) return false;
				return true;
			}
		}

		_ = new GraphSearch( new GraphPopup( anchor, 346, alignRight: true ), "Find in graph", Filter, GraphSearch.Mode.Parameters );
	}
}
