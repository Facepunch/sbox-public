using Editor.AnimGraph.Nodes;
using System.Collections;

namespace Editor.AnimGraph;

internal sealed class SearchPopup
{
	private const string ActiveTypesCookie = "animgraph.search.active-types";
	private const string ExcludedTypesCookie = "animgraph.search.excluded-types";

	private readonly Window _window;
	private readonly List<SearchResult> _index;
	private readonly HashSet<string> _activeTypes;
	private readonly HashSet<string> _excludedTypes;
	private readonly Dictionary<Type, PropertyDescription[]> _searchProperties = new();

	private sealed record SearchType( string Key, string Title, string Group, string Icon, Color Color );
	private sealed record SearchResult( string Title, string Context, string Icon, Color Color, SearchType Type, string SearchText, Action Activate );

	public SearchPopup( Window window, HashSet<string> activeTypes, HashSet<string> excludedTypes )
	{
		_window = window;
		_activeTypes = activeTypes;
		_excludedTypes = excludedTypes;
		_index = BuildIndex();
		RestoreTypeFilter();
	}

	internal void Open( Sandbox.UI.Panel anchor )
	{
		var popup = new ChoicePopup( anchor, "Search names, paths and properties", Filter, _index.Count, Sandbox.UI.Popup.PositionMode.BelowLeft );
		var filters = popup.AddChild<Sandbox.UI.Toolbar>();
		var include = new Sandbox.UI.Menu();
		var exclude = new Sandbox.UI.Menu();
		var included = filters.AddMenu( "Include", "filter_alt", include );
		var excluded = filters.AddMenu( "Exclude", "filter_alt_off", exclude );
		filters.AddSpacer();
		filters.AddButton( "Clear", "clear", () =>
		{
			_activeTypes.Clear();
			_excludedTypes.Clear();
			Changed();
		} );
		include.AboutToShow += menu => BuildTypes( menu, _activeTypes, _excludedTypes );
		exclude.AboutToShow += menu => BuildTypes( menu, _excludedTypes, _activeTypes );
		UpdateLabels();

		void UpdateLabels()
		{
			included.Text = _activeTypes.Count == 0 ? "Include" : $"Include ({_activeTypes.Count})";
			excluded.Text = _excludedTypes.Count == 0 ? "Exclude" : $"Exclude ({_excludedTypes.Count})";
		}

		void Changed()
		{
			ProjectCookie.Set( ActiveTypesCookie, string.Join( ';', _activeTypes.Order() ) );
			ProjectCookie.Set( ExcludedTypesCookie, string.Join( ';', _excludedTypes.Order() ) );
			UpdateLabels();
			popup.Refresh();
		}

		void BuildTypes( Sandbox.UI.Menu menu, HashSet<string> types, HashSet<string> other )
		{
			menu.Clear();
			foreach ( var group in _index.Select( x => x.Type ).DistinctBy( t => t.Key ).OrderBy( t => t.Group ).GroupBy( t => t.Group ) )
			{
				var category = menu.AddMenu( group.Key );
				foreach ( var type in group.OrderBy( t => t.Title ) )
				{
					var option = category.AddOption( type.Title, type.Icon );
					option.Checkable = true;
					option.Checked = types.Contains( type.Key );
					option.StaysOpen = true;
					option.Toggled = value =>
					{
						if ( value ) types.Add( type.Key );
						else types.Remove( type.Key );
						other.Remove( type.Key );
						Changed();
					};
				}
			}
		}
	}

	private List<SearchResult> BuildIndex()
	{
		var results = new List<SearchResult>();

		foreach ( var node in _window.Graph.AllNodes )
		{
			var title = SearchTitle( node );
			var path = _window.GetNodePath( node );
			var searchText = SearchableText( node, title, path, node.DisplayInfo.Description );
			var display = DisplayInfo.ForType( node.GetType() );
			var nodeType = new SearchType( $"node:{node.GetType().FullName}", display.Name,
				string.IsNullOrWhiteSpace( display.Group ) ? "Nodes" : display.Group,
				display.Icon ?? node.DisplayInfo.Icon ?? "account_tree", node.PrimaryColor );
			results.Add( new( title, path, nodeType.Icon, nodeType.Color, nodeType, searchText,
				() => _window.NavigateToNode( node.Identifier ) ) );

			if ( node is not StateMachineNode machine )
				continue;

			foreach ( var state in machine.States )
			{
				var context = $"{path} › {machine.DisplayInfo.Name} · State";
				var stateType = new SearchType( "state", "State", "State Machine", "animation", GraphColors.Red );
				results.Add( new( state.Name, context, stateType.Icon, stateType.Color, stateType,
					SearchableText( state, state.Name, context ),
					() => _window.NavigateToStateMachineItem( machine, new StateMachineCanvas.StateSelection( state.Name ) ) ) );
			}

			foreach ( var conduit in machine.Conduits )
			{
				var conduitTitle = $"{conduit.From} → {conduit.To}";
				var context = $"{path} › {machine.DisplayInfo.Name} · Transition";
				var transitionType = new SearchType( "transition", "Transition", "State Machine", "route", GraphColors.Pink );
				results.Add( new( conduitTitle, context, transitionType.Icon, transitionType.Color, transitionType,
					SearchableText( conduit, conduitTitle, context ),
					() => _window.NavigateToStateMachineItem( machine, new StateMachineCanvas.ConduitSelection( conduit.From, conduit.To ) ) ) );
			}
		}

		foreach ( var parameter in _window.Graph.AllParameters )
		{
			var kind = parameter.IsVirtual ? "Virtual Parameter" : "Control Parameter";
			var context = string.IsNullOrWhiteSpace( parameter.Group ) ? kind : $"{kind} · {parameter.Group}";
			var parameterType = new SearchType( parameter.IsVirtual ? "virtual-parameter" : "control-parameter", kind, "Parameters",
				AnimParameterUI.Icon( parameter.Type ), AnimParameterUI.Color( parameter.Type ) );
			results.Add( new( parameter.Name, context, parameterType.Icon, parameterType.Color, parameterType,
				SearchableText( parameter, parameter.Name, context, parameter.Type.ToString() ),
				() => _window.NavigateToParameter( parameter ) ) );
		}

		return results;
	}

	private void RestoreTypeFilter()
	{
		var available = _index.Select( result => result.Type.Key ).ToHashSet();
		_activeTypes.RemoveWhere( key => !available.Contains( key ) );
		_excludedTypes.RemoveWhere( key => !available.Contains( key ) );

		if ( _activeTypes.Count > 0 || _excludedTypes.Count > 0 )
			return;

		if ( ProjectCookie.TryGet( ActiveTypesCookie, out string active ) )
			_activeTypes.UnionWith( active.Split( ';', StringSplitOptions.RemoveEmptyEntries ).Where( available.Contains ) );

		if ( ProjectCookie.TryGet( ExcludedTypesCookie, out string excluded ) )
			_excludedTypes.UnionWith( excluded.Split( ';', StringSplitOptions.RemoveEmptyEntries ).Where( available.Contains ) );
	}

	private IEnumerable<ChoicePopup.Choice> Filter( string query )
	{
		var terms = query.Split( ' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries );
		return _index.Where( MatchesTypeFilter )
			.Select( result => (Result: result, Score: Score( result, terms )) )
			.Where( match => match.Score >= 0 )
			.OrderByDescending( match => match.Score )
			.ThenBy( match => match.Result.Title, StringComparer.OrdinalIgnoreCase )
			.Select( m => new ChoicePopup.Choice( m.Result.Title, m.Result.Icon, m.Result.Context, m.Result.Activate ) );
	}

	private bool MatchesTypeFilter( SearchResult result )
	{
		if ( _excludedTypes.Contains( result.Type.Key ) )
			return false;

		return _activeTypes.Count == 0 || _activeTypes.Contains( result.Type.Key );
	}

	private static int Score( SearchResult result, string[] terms )
	{
		if ( terms.Length == 0 )
			return 0;

		var score = 0;
		foreach ( var term in terms )
		{
			if ( !result.SearchText.Contains( term, StringComparison.OrdinalIgnoreCase ) )
				return -1;

			if ( result.Title.Equals( term, StringComparison.OrdinalIgnoreCase ) )
				score += 1000;
			else if ( result.Title.StartsWith( term, StringComparison.OrdinalIgnoreCase ) )
				score += 500;
			else if ( result.Title.Contains( term, StringComparison.OrdinalIgnoreCase ) )
				score += 250;
			else if ( result.Context.Contains( term, StringComparison.OrdinalIgnoreCase ) )
				score += 50;
			else
				score += 10;
		}

		return score;
	}

	private string SearchTitle( Node node )
	{
		if ( node is CommentNode comment && !string.IsNullOrWhiteSpace( comment.Title ) )
			return comment.Title;

		var typeName = node.DisplayInfo.Name ?? node.GetType().Name;
		var key = GetSearchProperties( node.GetType() )
			.Where( property => property.PropertyType == typeof( string )
				&& PropertyNamePriority( property.Name ) < 10 )
			.OrderBy( property => PropertyNamePriority( property.Name ) )
			.Select( property => property.GetValue( node ) as string )
			.FirstOrDefault( value => !string.IsNullOrWhiteSpace( value ) );

		return key is null || key == typeName ? typeName : $"{typeName} · {key}";
	}

	private static int PropertyNamePriority( string name ) => name switch
	{
		"Name" => 0,
		"AnimationName" => 1,
		"ParameterName" => 2,
		"StateName" => 3,
		"Id" or "ID" => 4,
		_ => 10
	};

	private string SearchableText( object target, params string[] text )
	{
		var values = new List<string>( text.Where( x => !string.IsNullOrWhiteSpace( x ) ) );
		AppendPropertyValues( target, values, 0 );
		return string.Join( '\n', values );
	}

	private void AppendPropertyValues( object target, List<string> values, int depth )
	{
		if ( target is null || depth > 1 )
			return;

		if ( target is string text )
		{
			if ( !string.IsNullOrWhiteSpace( text ) )
				values.Add( text );

			return;
		}

		if ( EditorTypeLibrary.GetType( target.GetType() )?.IsValueType == true )
		{
			values.Add( target.ToString() );
			return;
		}

		foreach ( var property in GetSearchProperties( target.GetType() ) )
		{
			var value = property.GetValue( target );
			if ( value is string propertyText )
			{
				if ( !string.IsNullOrWhiteSpace( propertyText ) )
					values.Add( propertyText );
			}
			else if ( value is IEnumerable collection )
			{
				foreach ( var item in collection )
					AppendPropertyValues( item, values, depth + 1 );
			}
			else if ( value is not null && EditorTypeLibrary.GetType( value.GetType() )?.IsValueType == true )
			{
				values.Add( value.ToString() );
			}
		}
	}

	private PropertyDescription[] GetSearchProperties( Type type )
	{
		if ( _searchProperties.TryGetValue( type, out var properties ) )
			return properties;

		return _searchProperties[type] = EditorTypeLibrary.GetType( type )?.Properties.Where( property =>
			property.IsPublic
			&& property.CanRead
			&& !property.IsIndexer
			&& property.Attributes.Any( attribute => attribute is PropertyAttribute )
			&& property.Attributes.All( attribute => attribute is not HideAttribute ) ).ToArray() ?? [];
	}
}
