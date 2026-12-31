using System;
using System.Text.RegularExpressions;

namespace Editor;

/// <summary>
/// Stylesheets in the dialect the editor has always used: CSS that selects widgets by type name, #name and [property="value"].
/// Declarations with no selector are for the widget that has the sheet and everything in it.
/// </summary>
internal sealed partial class WidgetStyleSheet
{
	readonly List<StyleRule> _rules = new();

	// The rules whose last part names a type, by widget type, so a widget only looks at those that could be for it
	readonly Dictionary<Type, List<StyleRule>> _byType = new();

	readonly Dictionary<Type, bool> _ancestorStates = new();
	bool _hasAncestorStates;

	public IReadOnlyList<StyleRule> Rules => _rules;

	public static WidgetStyleSheet Parse( string text )
	{
		var sheet = new WidgetStyleSheet();
		text = Comments().Replace( text ?? "", " " );

		if ( !text.Contains( '{' ) )
		{
			sheet.Add( "*", text );
			return sheet;
		}

		var position = 0;
		while ( position < text.Length )
		{
			var open = text.IndexOf( '{', position );
			if ( open < 0 ) break;

			var close = text.IndexOf( '}', open );
			if ( close < 0 ) close = text.Length;

			sheet.Add( text[position..open], text[(open + 1)..close] );
			position = close + 1;
		}

		return sheet;
	}

	void Add( string selectors, string body )
	{
		var declarations = StyleDeclarations.Parse( body );
		if ( declarations.IsEmpty ) return;

		foreach ( var text in selectors.Split( ',' ) )
		{
			if ( StyleSelector.Parse( text ) is not { } selector ) continue;

			_rules.Add( new StyleRule( selector, declarations, _rules.Count ) );
			_hasAncestorStates |= selector.HasAncestorStates;
		}
	}

	/// <summary>
	/// The rules that could be for a type of widget, in the order they were written.
	/// </summary>
	public List<StyleRule> RulesFor( Type type )
	{
		if ( _byType.TryGetValue( type, out var rules ) ) return rules;

		rules = _rules.Where( x => x.Selector.CouldMatch( type ) ).ToList();
		_byType[type] = rules;
		return rules;
	}

	/// <summary>
	/// Whether what a type of widget is doing can change how something inside it looks.
	/// </summary>
	public bool AncestorStatesMatter( Type type )
	{
		if ( !_hasAncestorStates ) return false;
		if ( _ancestorStates.TryGetValue( type, out var matter ) ) return matter;

		return _ancestorStates[type] = _rules.Any( x => x.Selector.AncestorStatesMatter( type ) );
	}

	/// <summary>
	/// The names of types changed, or what derives from what.
	/// </summary>
	public void ForgetTypes()
	{
		_byType.Clear();
		_ancestorStates.Clear();
	}

	[GeneratedRegex( @"/\*.*?\*/", RegexOptions.Singleline )]
	private static partial Regex Comments();
}

internal sealed record StyleRule( StyleSelector Selector, StyleDeclarations Declarations, int Order );

/// <summary>
/// One selector: parts that each match a widget, the last of them the widget it's for.
/// </summary>
internal sealed class StyleSelector
{
	internal sealed class Part
	{
		public string Type;
		public string Name;
		public List<(string Name, string Value)> Properties;
		public StyleState States;
		public StyleState NotStates;

		// The widget the part before this one matches is the parent, not just an ancestor
		public bool Child;
	}

	static readonly HashSet<string> _unsupported = new();

	readonly List<Part> _parts = new();

	/// <summary>
	/// The part of the widget it's for, as in ::handle, or null for the widget.
	/// </summary>
	public string SubControl { get; private set; }

	/// <summary>
	/// The states the sub-control has to be in and out of. The last part has the widget's.
	/// </summary>
	public StyleState SubStates { get; private set; }
	public StyleState NotSubStates { get; private set; }

	/// <summary>
	/// Which wins when two match: names over properties and states, over types.
	/// </summary>
	public int Specificity { get; private set; }

	public bool HasAncestorStates => _parts.Take( _parts.Count - 1 ).Any( x => (x.States | x.NotStates) != 0 );

	public bool AncestorStatesMatter( Type type )
		=> _parts.Take( _parts.Count - 1 ).Any( x => (x.States | x.NotStates) != 0 && (x.Type is not { } name || WidgetTypeNames.Is( type, name )) );

	/// <summary>
	/// Null if it's empty, or uses something that isn't supported and so can't match.
	/// </summary>
	public static StyleSelector Parse( string text )
	{
		var selector = new StyleSelector();
		var part = default( Part );
		var child = false;
		var position = 0;
		var invalid = false;

		Part Current()
		{
			if ( part is not null ) return part;

			// Something inside a sub-control is drawn by the widget, not a widget
			if ( selector.SubControl is not null ) invalid = true;

			part = new Part { Child = child };
			child = false;
			selector._parts.Add( part );
			return part;
		}

		string Word()
		{
			var start = position;
			while ( position < text.Length && (char.IsLetterOrDigit( text[position] ) || text[position] is '_' or '-') ) position++;
			return text[start..position];
		}

		while ( position < text.Length && !invalid )
		{
			var c = text[position];

			if ( char.IsWhiteSpace( c ) )
			{
				part = null;
				position++;
			}
			else if ( c == '>' )
			{
				part = null;
				child = true;
				position++;
			}
			else if ( c == '*' )
			{
				Current();
				position++;
			}
			else if ( c == '#' )
			{
				position++;
				Current().Name = Word();
				selector.Specificity += 0x100;
			}
			else if ( c == '[' )
			{
				var end = text.IndexOf( ']', position );
				if ( end < 0 ) return Unsupported( text );

				var filter = text[(position + 1)..end].Split( '=', 2 );
				if ( filter[0].EndsWith( '~' ) || filter[0].EndsWith( '|' ) ) return Unsupported( text );

				(Current().Properties ??= new()).Add( (filter[0].Trim(), filter.Length > 1 ? filter[1].Trim().Trim( '"', '\'' ) : null) );
				selector.Specificity += 0x10;
				position = end + 1;
			}
			else if ( c == ':' )
			{
				Current();

				if ( position + 1 < text.Length && text[position + 1] == ':' )
				{
					position += 2;
					selector.SubControl = Word().ToLowerInvariant();
					selector.Specificity += 1;
					continue;
				}

				position++;
				var not = position < text.Length && text[position] == '!';
				if ( not ) position++;

				var name = Word();
				if ( !TryGetState( name, out var state ) ) return Unsupported( $":{name}" );

				selector.Specificity += 0x10;
				if ( selector.SubControl is not null )
				{
					if ( not ) selector.NotSubStates |= state;
					else selector.SubStates |= state;
				}
				else if ( not ) part.NotStates |= state;
				else part.States |= state;
			}
			else if ( char.IsLetter( c ) || c is '_' or '-' )
			{
				Current().Type = Word();
				selector.Specificity += 1;
			}
			else
			{
				return Unsupported( text );
			}
		}

		return invalid || selector._parts.Count == 0 ? null : selector;
	}

	static StyleSelector Unsupported( string what )
	{
		if ( _unsupported.Add( what ) ) Log.Trace( $"Widget stylesheets don't support the selector \"{what.Trim()}\"" );
		return null;
	}

	static bool TryGetState( string name, out StyleState state )
	{
		state = name.ToLowerInvariant() switch
		{
			"hover" => StyleState.Hover,
			"pressed" => StyleState.Pressed,
			"enabled" => StyleState.Enabled,
			"disabled" => StyleState.Disabled,
			"focus" => StyleState.Focus,
			"horizontal" => StyleState.Horizontal,
			"vertical" => StyleState.Vertical,
			"selected" => StyleState.Selected,
			"checked" => StyleState.Checked,
			"unchecked" => StyleState.Unchecked,
			"active" => StyleState.Active,
			"open" => StyleState.Open,
			"closed" => StyleState.Closed,
			"read-only" => StyleState.ReadOnly,
			_ => StyleState.None
		};

		return state != StyleState.None;
	}

	/// <summary>
	/// Whether the type is right, whatever else it asks for.
	/// </summary>
	public bool CouldMatch( Type type ) => _parts[^1].Type is not { } name || WidgetTypeNames.Is( type, name );

	public bool Matches( Widget widget, string subControl, StyleState subStates )
	{
		if ( SubControl != subControl ) return false;
		if ( (subStates & SubStates) != SubStates || (subStates & NotSubStates) != 0 ) return false;

		return MatchesFrom( _parts.Count - 1, widget );
	}

	bool MatchesFrom( int index, Widget widget )
	{
		var part = _parts[index];
		if ( !MatchesPart( part, widget ) ) return false;
		if ( index == 0 ) return true;

		for ( var parent = widget.Parent; parent is not null; parent = parent.Parent )
		{
			if ( MatchesFrom( index - 1, parent ) ) return true;
			if ( part.Child ) return false;
		}

		return false;
	}

	static bool MatchesPart( Part part, Widget widget )
	{
		if ( part.Type is { } type && !WidgetTypeNames.Is( widget.GetType(), type ) ) return false;
		if ( part.Name is { } name && widget.Name != name ) return false;

		if ( part.States != 0 || part.NotStates != 0 )
		{
			var states = widget.StyleState;
			if ( (states & part.States) != part.States || (states & part.NotStates) != 0 ) return false;
		}

		if ( part.Properties is null ) return true;

		foreach ( var (property, value) in part.Properties )
		{
			var actual = widget.GetProperty( property );
			if ( actual is null || (value is not null && !string.Equals( actual, value, StringComparison.OrdinalIgnoreCase )) ) return false;
		}

		return true;
	}
}

/// <summary>
/// The names stylesheets know widgets by: the class and those it derives from, and what Qt called them, which is what the
/// sheets were written against.
/// </summary>
internal static class WidgetTypeNames
{
	static readonly Dictionary<string, string[]> _aliases = new()
	{
		["Widget"] = ["QWidget"],
		["Frame"] = ["QFrame"],
		["BaseScrollWidget"] = ["QAbstractScrollArea"],
		["ScrollArea"] = ["QScrollArea", "QAbstractScrollArea"],
		["ScrollBar"] = ["QScrollBar", "QAbstractSlider"],
		["Splitter"] = ["QSplitter"],
		["Window"] = ["QMainWindow"],
		["Button"] = ["QPushButton", "QAbstractButton"],
		["Checkbox"] = ["QCheckBox", "QAbstractButton"],
		["Label"] = ["QLabel", "QFrame"],
		["LineEdit"] = ["QLineEdit"],
		["TextEdit"] = ["QPlainTextEdit", "QTextEdit", "QAbstractScrollArea", "QFrame"],
		["ComboBox"] = ["QComboBox"],
		["ComboBoxList"] = ["QAbstractItemView", "QListView"],
		["MenuBar"] = ["QMenuBar"],
		["Menu"] = ["QMenu"],
		["StatusBar"] = ["QStatusBar"],
		["ToolBar"] = ["QToolBar"],
		["ToolBarButton"] = ["QToolButton", "QAbstractButton"],
		["TabBar"] = ["QTabBar"],
		["DockWidget"] = ["QDockWidget"],
		["GraphicsView"] = ["QGraphicsView", "QAbstractScrollArea"],
	};

	static readonly Dictionary<Type, HashSet<string>> _names = new();

	public static bool Is( Type type, string name )
	{
		if ( !_names.TryGetValue( type, out var names ) ) _names[type] = names = NamesOf( type );
		return names.Contains( name );
	}

	static HashSet<string> NamesOf( Type type )
	{
		var names = new HashSet<string>();

		for ( var current = type; current is not null && current != typeof( QObject ); current = current.BaseType )
		{
			var name = current.Name.Split( '`' )[0];
			names.Add( name );

			// Only for our own: a tool's class that happens to be called Window isn't one
			if ( current.Assembly == typeof( Widget ).Assembly && _aliases.TryGetValue( name, out var aliases ) )
				names.UnionWith( aliases );
		}

		return names;
	}

	/// <summary>
	/// Code was reloaded.
	/// </summary>
	public static void Clear() => _names.Clear();
}
