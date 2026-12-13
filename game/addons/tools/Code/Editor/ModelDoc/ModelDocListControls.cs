using Sandbox.ModelDoc.Document;
using Sandbox.ModelDoc.Editing;
using Sandbox.ModelDoc.Schema;
using Sandbox.UI.Construct;
using TextEntry = Sandbox.UI.TextEntry;

namespace Editor.ModelDoc;

internal static class ModelDocListControls
{
	public static IEnumerable<string> RenderMeshNames( ModelDocPresenter presenter )
	{
		if ( presenter?.Document?.RootNode is not { } root )
			return [];

		return root.SelfAndDescendants()
			.SelectMany( x => ModelDocPrefabs.IsPrefab( x ) ? presenter.GetPrefabContents( x ).SelectMany( c => c.SelfAndDescendants() ) : [x] )
			.Where( x => x.Schema?.Namespace == ModelDocNamespace.RenderMesh )
			.Select( x => x.Name )
			.Where( x => x.Length > 0 )
			.Distinct( StringComparer.OrdinalIgnoreCase );
	}

	public static Kv3Value Value( SerializedProperty property ) =>
		property is ModelDocSerializedProperty { Node: { } node } && node.TryGetMember( property.Name, out var value ) ? ModelDocKv3Bridge.Unwrap( value ) : null;

	public static void Write( SerializedProperty property, Kv3Value value )
	{
		if ( property is not ModelDocSerializedProperty { Node: { } node, Presenter: { } presenter } )
			return;

		presenter.SetNodeProperty( node, property.Name, value );
		presenter.FinishContinuousEdit();
	}
}

internal sealed class ModelDocChecklist : Panel
{
	public ModelDocChecklist( IReadOnlyList<string> names, Func<string, bool> isChecked, Func<string, string> note,
		Action<string, bool> toggled, Action<bool> setAll, string noun )
	{
		AddClass( "modeldoc-checklist" );

		var prefix = SharedPrefix( names );

		var header = ModelDocNodeUi.Row( this, "checklist-header" );
		header.Add.Label( names.Count == 0 ? $"No {noun} found" : $"{names.Count( isChecked )} of {names.Count} {noun}", "muted" );
		if ( prefix.Length > 0 )
			header.Add.Label( $"{prefix}…", "checklist-prefix" );
		header.Add.Panel( "grow" );

		if ( names.Count > 1 && setAll is not null )
		{
			header.Add.Label( "All", "checklist-link" ).AddEventListener( "onclick", () => setAll( true ) );
			header.Add.Label( "None", "checklist-link" ).AddEventListener( "onclick", () => setAll( false ) );
		}

		var search = names.Count > 16 ? AddChild( new TextEntry { Placeholder = $"Filter {noun}", Icon = "search" } ) : null;
		var chips = Add.Panel( "checklist-chips" );

		var all = new List<(string Name, Panel Chip)>();
		foreach ( var name in names )
		{
			var on = isChecked( name );
			var extra = note?.Invoke( name );

			var chip = chips.Add.Panel( "chip" );
			chip.SetClass( "checked", on );
			chip.SetClass( "missing", !string.IsNullOrEmpty( extra ) );
			chip.Tooltip = string.IsNullOrEmpty( extra ) ? name : $"{name} ({extra})";
			var icon = chip.Add.Icon( on ? "check" : "add", "chip-icon" );
			chip.Add.Label( name[prefix.Length..], "chip-label" );

			chip.AddEventListener( "onclick", () =>
			{
				on = !on;
				chip.SetClass( "checked", on );
				icon.Text = on ? "check" : "add";
				toggled( name, on );
			} );

			all.Add( (name, chip) );
		}

		if ( search is not null )
		{
			search.OnTextEdited = text =>
			{
				foreach ( var (name, chip) in all )
					ModelDocNodeUi.SetVisible( chip, string.IsNullOrWhiteSpace( text ) || name.Contains( text, StringComparison.OrdinalIgnoreCase ) );
			};
		}
	}

	// Up to the last separator, so "traffic_cone_gib01" and "traffic_cone_lod0" share "traffic_cone_"
	private static string SharedPrefix( IReadOnlyList<string> names )
	{
		if ( names.Count < 2 )
			return "";

		var length = names.Min( x => x.Length );
		for ( var i = 0; i < length; i++ )
		{
			if ( names.Any( x => x[i] != names[0][i] ) )
			{
				length = i;
				break;
			}
		}

		var cut = names[0].LastIndexOfAny( ['_', '.', ' ', '-'], Math.Max( 0, Math.Min( length, names[0].Length ) - 1 ) );
		return cut > 0 && names.All( x => x.Length > cut + 1 ) ? names[0][..(cut + 1)] : "";
	}
}

// Names that match no render mesh stay listed so typos are visible
[CustomEditor( typeof( ModelDocMeshNameList ) )]
internal sealed class ModelDocMeshNamesControl : BaseControl
{
	public override bool IsWideMode => true;
	public override bool IncludeLabel => false;

	public override void Rebuild()
	{
		DeleteChildren( true );
		if ( Property is not { } property )
			return;

		var listed = ModelDocListControls.Value( property ) is Kv3ArrayValue array ? array.Values.OfType<Kv3StringValue>().Select( x => x.Value ).ToList() : [];
		var known = ModelDocListControls.RenderMeshNames( (property as ModelDocSerializedProperty)?.Presenter ).ToList();
		var names = known.Concat( listed.Where( x => !known.Contains( x, StringComparer.OrdinalIgnoreCase ) ) ).ToList();

		void Write( IEnumerable<string> values )
		{
			var result = new Kv3ArrayValue();
			foreach ( var value in values )
				result.Values.Add( new Kv3StringValue( value ) );
			ModelDocListControls.Write( property, result );
		}

		AddChild( new ModelDocChecklist( names,
			name => listed.Contains( name, StringComparer.OrdinalIgnoreCase ),
			name => known.Contains( name, StringComparer.OrdinalIgnoreCase ) ? null : "no render mesh with this name",
			( name, on ) => Write( on ? listed.Append( name ) : listed.Where( x => !string.Equals( x, name, StringComparison.OrdinalIgnoreCase ) ) ),
			null, "meshes" ) );
	}
}

// Never flips the filter's mode, so the stored filter only changes by the names toggled
[CustomEditor( typeof( ModelDocImportFilter ) )]
internal sealed class ModelDocImportFilterControl : BaseControl
{
	public override bool IsWideMode => true;
	public override bool IncludeLabel => false;

	public override void Rebuild()
	{
		DeleteChildren( true );
		if ( Property is not { } property )
			return;

		var filter = ModelDocListControls.Value( property ) as Kv3ObjectValue ?? new Kv3ObjectValue();
		var excludeByDefault = filter.Find( "exclude_by_default" )?.Value is Kv3BooleanValue { Value: true };
		var listed = filter.Find( "exception_list" )?.Value is Kv3ArrayValue array
			? array.Values.OfType<Kv3StringValue>().Select( x => x.Value ).ToList()
			: [];

		var node = (property as ModelDocSerializedProperty)?.Node;
		var sourceFile = node is not null && node.TryGetMember( "filename", out var file ) && file is Kv3StringValue path ? path.Value : "";
		var inSource = string.IsNullOrWhiteSpace( sourceFile ) ? [] : EditorUtility.GetSourceMeshNames( sourceFile ).ToList();
		var names = inSource.Concat( listed.Where( x => !inSource.Contains( x, StringComparer.Ordinal ) ) ).ToList();

		bool Imported( string name ) => listed.Contains( name, StringComparer.Ordinal ) == excludeByDefault;

		void Write( IEnumerable<string> values )
		{
			var result = (Kv3ObjectValue)filter.Clone();
			if ( result.Find( "exclude_by_default" ) is null )
				result.Members.Add( new Kv3Member( "exclude_by_default", new Kv3BooleanValue( excludeByDefault ) ) );

			var list = new Kv3ArrayValue();
			foreach ( var value in values.Distinct( StringComparer.Ordinal ) )
				list.Values.Add( new Kv3StringValue( value ) );

			if ( result.Find( "exception_list" ) is { } member )
				member.Value = list;
			else
				result.Members.Add( new Kv3Member( "exception_list", list ) );

			ModelDocListControls.Write( property, result );
		}

		AddChild( new ModelDocChecklist( names, Imported,
			name => inSource.Contains( name, StringComparer.Ordinal ) ? null : "not in source",
			( name, on ) => Write( on == excludeByDefault ? listed.Append( name ) : listed.Where( x => x != name ) ),
			on => Write( on == excludeByDefault ? names : [] ),
			"meshes imported" ) );
	}
}

// Edits rewrite the same remap objects in order, so anything else stored on them is kept
[CustomEditor( typeof( ModelDocRemapList ) )]
internal sealed class ModelDocRemapsControl : BaseControl
{
	public override bool IsWideMode => true;
	public override bool IncludeLabel => false;

	private Kv3ArrayValue _remaps;

	public override void Rebuild()
	{
		DeleteChildren( true );
		if ( Property is not { } property )
			return;

		AddClass( "modeldoc-remaps" );
		_remaps = ModelDocListControls.Value( property ) is Kv3ArrayValue array ? (Kv3ArrayValue)array.Clone() : new Kv3ArrayValue();

		var known = KnownSources( (property as ModelDocSerializedProperty)?.Presenter.Document );

		for ( var i = 0; i < _remaps.Values.Count; i++ )
		{
			var remap = (Kv3ObjectValue)_remaps.Values[i];
			var index = i;

			// Both sides are the sheet's own controls, so a row reads like any other property
			var serialized = new ModelDocKv3Object( remap, Write, describe: name => name == "from" ? DescribeSource( known ) : null );
			var row = ModelDocNodeUi.Row( this, "remap-row" );
			AddControl( row, serialized, "from" );
			row.Add.Label( "→", "muted" ).AddClass( "remap-arrow" );
			AddControl( row, serialized, "to" );
			ModelDocNodeUi.IconButton( row, "close", "Remove remap", () =>
			{
				_remaps.Values.RemoveAt( index );
				Write();
			} );
		}

		ModelDocNodeUi.IconButton( this, "add", "Add remap", () =>
		{
			var remap = new Kv3ObjectValue();
			remap.Members.Add( new Kv3Member( "from", new Kv3StringValue( "" ) ) );
			remap.Members.Add( new Kv3Member( "to", new Kv3StringValue( "" ) ) );
			_remaps.Values.Add( remap );
			Write();
		} );
	}

	private static List<string> KnownSources( ModelDocDocument document ) =>
		[.. (document?.RootNode.SelfAndDescendants() ?? [])
			.Select( x => x.TryGetMember( "remaps", out var value ) ? value as Kv3ArrayValue : null )
			.Where( x => x is not null )
			.SelectMany( x => x.Values.OfType<Kv3ObjectValue>() )
			.Select( x => Read( x, "from" ) )
			.Where( x => x.Length > 0 )
			.Distinct( StringComparer.OrdinalIgnoreCase )
			.OrderBy( ShortName, StringComparer.OrdinalIgnoreCase )];

	private static ModelDocKv3MemberInfo DescribeSource( List<string> known ) => new(
		"Material in Model",
		"Material name as it appears in the source file",
		null,
		[new EditorAttribute( "modeldoc.choice" ), new ModelDocChoicesAttribute( [.. known], true, labels: [.. known.Select( ShortName )] )] );

	private static void AddControl( Panel row, ModelDocKv3Object serialized, string member )
	{
		if ( serialized.GetProperty( member ) is { } property && BaseControl.CreateFor( property ) is { } control )
		{
			row.AddChild( control );
			control.AddClass( "grow" );
			return;
		}

		row.Add.Label( "Missing", "muted" );
	}

	private void Write() => ModelDocListControls.Write( Property, _remaps.Clone() );

	private static string ShortName( string path ) =>
		string.IsNullOrWhiteSpace( path ) ? "(none)" : System.IO.Path.GetFileNameWithoutExtension( path );

	private static string Read( Kv3ObjectValue value, string member ) =>
		value.Find( member )?.Value is Kv3StringValue text ? text.Value : "";
}
