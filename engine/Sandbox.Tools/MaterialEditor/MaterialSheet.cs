using Borealis.Slang;
using Sandbox.UI;
using System;

namespace Editor;

/// <summary>
/// The material editor's sheet: a material's shader, features and properties, laid out as the native material editor
/// laid them out (<see cref="MaterialSchema.EditorOrder"/>), edited through a <see cref="MaterialSession"/>. Values edit
/// live; the bar above has undo, redo, save and revert and the Properties and Textures views. Hosted in the asset inspector
/// or a renderer's material slot through <see cref="MaterialSheetWidget"/>.
/// </summary>
[StyleSheet.Inline( "materialsheet", Styles )]
public sealed partial class MaterialSheet : Panel
{
	const string Styles = """
		// The editor's look: Inter at its 12px, flat greys, 24px rows, groups as header bands edge to edge, numbers in mono
		// on the right. Scoped to the sheet, so it restyles the shared panel controls only here
		MaterialSheet
		{
			flex-direction: column;
			font-family: Inter;
			font-size: 12px;
			color: #d6d6d6;
		}

		MaterialSheet > .scroll { flex-direction: column; flex-shrink: 0; }
		MaterialSheet.scrolls > .scroll { flex-grow: 1; flex-shrink: 1; flex-basis: 0px; overflow: scroll; }
		MaterialSheet > .scroll > .body { flex-direction: column; flex-shrink: 0; }

		MaterialSheet > .bar
		{
			flex-direction: row;
			align-items: center;
			flex-shrink: 0;
			height: 28px;
			padding: 0px 4px;
			gap: 1px;
			background-color: #262626;
			border-bottom: 1px solid #1a1a1a;
		}

		MaterialSheet > .bar.hidden { display: none; }
		MaterialSheet > .bar.lean > .button, MaterialSheet > .bar.lean > .sep { display: none; }

		MaterialSheet > .bar > .button
		{
			flex-shrink: 0;
			height: 24px;
			min-width: 24px;
			padding: 0px 4px;
			align-items: center;
			justify-content: center;
			color: #a8a8a8;
			cursor: pointer;
			pointer-events: all;

			&:hover { background-color: #ffffff12; color: #e8e8e8; }
			&.disabled { opacity: 0.25; pointer-events: none; }
			&.hidden { display: none; }
		}

		MaterialSheet > .bar > .button > iconpanel { font-size: 15px; }
		MaterialSheet > .bar > .sep { width: 1px; height: 16px; margin: 0px 4px; background-color: #3a3a3a; flex-shrink: 0; &.hidden { display: none; } }

		// Properties and Textures: the view, as tabs
		MaterialSheet > .bar > .view
		{
			flex-shrink: 0;
			height: 28px;
			padding: 0px 10px;
			align-items: center;
			color: #8e8e8e;
			cursor: pointer;
			pointer-events: all;
			border-bottom: 2px solid transparent;

			&:hover { color: #d6d6d6; }
			&.active { color: #f0f0f0; border-bottom: 2px solid #a8a8a8; }
			&.hidden { display: none; }
		}

		MaterialSheet > .bar > .spacer { flex-grow: 1; }
		MaterialSheet > .bar > .state { color: #d9962b; white-space: nowrap; padding: 0px 6px; }

		// The shader: one big box across the top, its name and file
		MaterialSheet .shader { flex-shrink: 0; padding: 8px; border-bottom: 1px solid #1c1c1c; }
		MaterialSheet .shader > AssetPathControl { height: 44px; padding: 0px 12px; gap: 10px; border-radius: 0px; background-color: #1e1e1e; border: 1px solid #3a3a3a; }
		MaterialSheet .shader > AssetPathControl:hover { background-color: #232323; border-color: #5a5a5a; }
		MaterialSheet .shader > AssetPathControl > .thumb { display: none; }
		MaterialSheet .shader > AssetPathControl > .name { font-size: 15px; font-weight: 600; color: #f0f0f0; }
		MaterialSheet .shader > AssetPathControl > .path { display: flex; font-family: Roboto Mono; font-size: 11px; color: #8e8e8e; opacity: 1; }

		MaterialSheet .message { padding: 8px 14px; color: #d9962b; white-space: normal; }
		MaterialSheet .attribute-add { gap: 4px; padding: 4px 8px 4px 14px; }
		MaterialSheet .attribute-add > textentry { flex-grow: 1; min-width: 0px; }
		MaterialSheet .attribute-action { padding: 2px 6px; cursor: pointer; pointer-events: all; color: #aaa; flex-shrink: 0; &:hover { color: white; background-color: #ffffff12; } }

		// Groups: a 24px band, the chevron first, then its rows
		MaterialSheet .controlgroup { padding: 0px; border-radius: 0px; }
		MaterialSheet .controlgroup.titled > .body { margin: 0px; padding: 2px 0px 6px 0px; gap: 0px; }

		MaterialSheet ControlSheetGroupHeader
		{
			min-height: 24px;
			height: 24px;
			padding: 0px 8px 0px 4px;
			font-size: 12px;
			font-weight: 600;
			color: #e6e6e6;
			text-shadow: none;
			background-color: #303030;
			border-top: 1px solid #383838;
			border-bottom: 1px solid #1c1c1c;

			&.folded { color: #a8a8a8; }
			&:hover { background-color: #353535; }
			> .lead { width: auto; flex-grow: 1; padding-right: 0px; }
			> .divider { display: none; }
			> .fold { order: -1; width: 16px; height: 16px; margin-right: 4px; border-radius: 0px; background-color: transparent; color: #8e8e8e; font-size: 14px; }
		}

		MaterialSheet .subgroup { padding: 6px 14px 2px 14px; color: #8e8e8e; font-size: 11px; flex-shrink: 0; }

		// Rows: one line, a 160px name column cut short rather than wrapped (the tooltip has it whole)
		MaterialSheet ControlSheetRow { min-height: 24px; padding: 1px 8px 1px 0px; border-radius: 0px; align-items: center; }
		MaterialSheet ControlSheetRow:hover { background-color: #ffffff05; }
		MaterialSheet ControlSheetRow > .left { width: 160px; padding: 0px 8px 0px 14px; }
		MaterialSheet ControlSheetRow > .left > .title { font-size: 12px; color: #a8a8a8; white-space: nowrap; text-overflow: ellipsis; line-height: 1; }
		MaterialSheet ControlSheetRow > .right { align-items: center; min-height: 22px; }

		MaterialSheet .ruled-out { opacity: 0.35; pointer-events: none; }

		// Fields: square, dark, a 1px border; numbers right-aligned in mono
		MaterialSheet .textentry
		{
			height: 22px;
			min-height: 22px;
			padding: 0px 6px;
			border-radius: 0px;
			background-color: #1e1e1e;
			border: 1px solid #3a3a3a;
			&:hover { border-color: #4e4e4e; }
			&:focus { border-color: #8a8a8a; }
		}

		MaterialSheet numberentry { font-family: Roboto Mono; font-size: 11px; }
		MaterialSheet numberentry > .content-label { flex-grow: 1; text-align: right; }
		MaterialSheet numberentry.is-float > .prefix-label, MaterialSheet numberentry.is-int > .prefix-label { display: none; }

		// A vector's axes: a small grey letter in front of each number
		MaterialSheet VectorControl { gap: 4px; }
		MaterialSheet VectorControl NumberEntry { min-width: 56px; }
		MaterialSheet VectorControl NumberEntry > .prefix-label { width: 12px; height: 20px; margin-left: -4px; margin-right: 4px; border-radius: 0px; font-weight: 400; font-family: Inter; font-size: 11px; color: #7a7a7a; background-color: transparent; }
		MaterialSheet VectorControl NumberEntry:hover > .prefix-label { color: #d6d6d6; background-color: transparent; }

		// Sliders: a thin grey track, a square handle, the number beside it; no type chip
		MaterialSheet .slidercontrol.property { min-height: 22px; padding: 0px; gap: 6px; border-radius: 0px; background-color: transparent; }
		MaterialSheet .slidercontrol.property > .prefix-chip { display: none; }
		MaterialSheet .slidercontrol > .inner > .values { display: none; }
		MaterialSheet .slidercontrol > .inner > .track { height: 2px; margin: 0px 6px; border-radius: 0px; background-color: #484848; }
		MaterialSheet .slidercontrol > .inner > .track > .track-active { border-radius: 0px; background-color: #8e8e8e; }
		MaterialSheet .slidercontrol > .inner > .track > .thumb { width: 6px; height: 14px; border-radius: 0px; background-color: #c8c8c8; box-shadow: none; }
		MaterialSheet .slidercontrol:hover > .inner > .track > .thumb, MaterialSheet .slidercontrol:active > .inner > .track > .thumb { box-shadow: none; background-color: #ffffff; }
		MaterialSheet .slidercontrol.property > .entry { width: 58px; }
		MaterialSheet .slidercontrol.property > .entry > numberentry { height: 22px; padding: 0px 6px; border: 1px solid #3a3a3a; }

		// Switches drawn as square checkboxes
		MaterialSheet .switchcontrol .switch-frame { width: 14px; height: 14px; padding: 2px; border-radius: 0px; background-color: #1e1e1e; border: 1px solid #5a5a5a; }
		MaterialSheet .switchcontrol .switch-frame .switch-inner { width: 8px; height: 8px; border-radius: 0px; margin-left: 0px; background-color: transparent; transition: none; }
		MaterialSheet .switchcontrol:hover .switch-frame { border-color: #8a8a8a; }
		MaterialSheet .switchcontrol.active .switch-frame { background-color: #1e1e1e; border-color: #8a8a8a; }
		MaterialSheet .switchcontrol.active .switch-frame .switch-inner { margin-left: 0px; background-color: #e0e0e0; }

		MaterialSheet .colorcontrol { height: 22px; padding: 2px; gap: 6px; border-radius: 0px; background-color: #1e1e1e; border: 1px solid #3a3a3a; }
		MaterialSheet .colorcontrol > .colorswatch { width: 40px; }
		MaterialSheet .colorcontrol > .colortextentry { border: 0px; height: 18px; min-height: 18px; background-color: transparent; font-family: Roboto Mono; font-size: 11px; }

		MaterialSheet .dropdown { height: 22px; min-height: 22px; padding: 0px 6px; border-radius: 0px; background-color: #1e1e1e; border: 1px solid #3a3a3a; }

		// An asset: its thumbnail and name, the path in its tooltip
		MaterialSheet AssetPathControl { height: 22px; padding: 0px 2px; gap: 6px; border-radius: 0px; background-color: #1e1e1e; border: 1px solid #3a3a3a; flex-shrink: 1; }
		MaterialSheet AssetPathControl:hover { background-color: #1e1e1e; border-color: #4e4e4e; }
		MaterialSheet AssetPathControl > .thumb { width: 18px; height: 18px; border-radius: 0px; }
		MaterialSheet AssetPathControl > .name { font-weight: 400; }
		MaterialSheet AssetPathControl > .path { display: none; }

		// A feature with a choice of values: its name, then a dropdown across the rest of the line
		MaterialSheet .feature { flex-direction: row; align-items: center; min-height: 24px; padding: 1px 8px 1px 0px; flex-shrink: 0; }
		MaterialSheet .feature > .title { width: 160px; flex-shrink: 0; padding: 0px 8px 0px 14px; color: #a8a8a8; white-space: nowrap; text-overflow: ellipsis; }
		MaterialSheet .feature > dropdown { flex-grow: 1; }
		""";

	/// <summary>What it edits.</summary>
	public MaterialSession Session { get; }

	/// <summary>
	/// Offer a Textures view beside the properties: the textures the inputs are packed into (<see cref="MaterialPacks"/>).
	/// </summary>
	public bool ShowsPacks
	{
		get => _showsPacks;
		set
		{
			_showsPacks = value;
			ShowPacks( _packsShown );
		}
	}

	/// <summary>
	/// Show the bar above the properties: off where the host has undo and the rest in its own toolbar (the inspector). It
	/// still shows the view tabs when offered, and any compile failure.
	/// </summary>
	public bool ShowsBar { get; set; } = true;

	/// <summary>Offer Save and Revert in its bar; the inspector has its own Save.</summary>
	public bool ShowsSave { get; set; } = true;

	/// <summary>Scroll its properties under a fixed bar, filling the height it's given; otherwise it's as tall as they are.</summary>
	public bool Scrolls
	{
		get => HasClass( "scrolls" );
		set => SetClass( "scrolls", value );
	}

	bool _showsPacks, _packsShown;
	Panel _propertiesView, _texturesView, _viewsSep;
	MaterialPacks _packs;

	Panel _bar;
	Panel _undo, _redo, _save, _revert, _saveSep;
	Sandbox.UI.Label _state;
	Sandbox.UI.Label _message;
	Panel _scroll, _body;

	MaterialSchema _builtFor;
	string _builtFeatures;

	// The panels built last (groups, rows, labels), by what they show: a rebuild keeps each one still wanted where it is and
	// makes only the ones it adds, so a feature toggle styles and lays out a row or two, not the whole sheet again
	Dictionary<string, Panel> _built = new();
	Dictionary<string, Panel> _previous;
	Dictionary<Panel, int> _order;
	int _seenVersion = -1;

	// The features shown, and the groups that have theirs, while a build places them
	List<MaterialSchema.Feature> _features;
	HashSet<string> _featuresPlaced;
	IReadOnlyDictionary<string, int[]> _ruledOut;

	public MaterialSheet( MaterialSession session )
	{
		Session = session;
		BuildBar();
		Rebuild();
	}

	void BuildBar()
	{
		_bar = AddChild<Panel>( "bar" );
		_undo = Button( "undo", "Undo (Ctrl+Z)", Session.Undo );
		_redo = Button( "redo", "Redo (Ctrl+Y)", Session.Redo );
		_saveSep = _bar.AddChild<Panel>( "sep" );
		_save = Button( "save", "Save (Ctrl+S)", Session.Save );
		Button( "save_as", "Save As", Session.SaveAs );
		Button( "refresh", "Force Compile", Session.ForceCompile );
		_revert = Button( "restore", "Revert to saved", Session.Revert );
		_viewsSep = _bar.AddChild<Panel>( "sep" );
		_propertiesView = View( "Properties", "The material's shader, features and values", () => ShowPacks( false ) );
		_texturesView = View( "Textures", "The textures the inputs are packed into, with format, size and memory", () => ShowPacks( true ) );
		_bar.AddChild<Panel>( "spacer" );
		_state = _bar.AddChild<Sandbox.UI.Label>( "state" );
		_message = AddChild<Sandbox.UI.Label>( "message" );

		_scroll = AddChild<Panel>( "scroll" );
	}

	Panel View( string text, string tooltip, Action action )
	{
		var view = _bar.AddChild<Panel>( "view" );
		view.AddChild<Sandbox.UI.Label>().Text = text;
		view.Tooltip = tooltip;
		view.AddEventListener( "onclick", () => action() );
		return view;
	}

	Panel Button( string icon, string tooltip, Action action )
	{
		var button = _bar.AddChild<Panel>( "button" );
		button.AddChild<IconPanel>().Text = icon;
		button.Tooltip = tooltip;
		button.AddEventListener( "onclick", () => action() );
		return button;
	}

	public override void Tick()
	{
		base.Tick();

		if ( _seenVersion != Session.Version )
		{
			_seenVersion = Session.Version;
			if ( Session.Schema != _builtFor || FeatureKey() != _builtFeatures ) Rebuild();
		}

		_undo.SetClass( "disabled", !Session.CanUndo );
		_redo.SetClass( "disabled", !Session.CanRedo );
		_save.SetClass( "disabled", !Session.IsDirty );
		_revert.SetClass( "disabled", !Session.IsDirty && !Session.HasExternalChanges );
		_save.SetClass( "hidden", !ShowsSave );
		_saveSep.SetClass( "hidden", !ShowsSave );
		_viewsSep.SetClass( "hidden", !_showsPacks );
		_propertiesView.SetClass( "hidden", !_showsPacks );
		_texturesView.SetClass( "hidden", !_showsPacks );
		_propertiesView.SetClass( "active", !_packsShown );
		_texturesView.SetClass( "active", _packsShown );
		_state.Text = Session.CompileFailed ? "Doesn't compile" : "";
		_message.Text = Session.HasExternalChanges ? "This file changed on disk. Revert to load it (undo keeps your edits), or Save As to keep your version separately." : Session.Error ?? "";
		_message.Style.Display = string.IsNullOrEmpty( _message.Text ) ? DisplayMode.None : DisplayMode.Flex;
		_bar.SetClass( "hidden", !ShowsBar && !_showsPacks && !Session.CompileFailed );
		_bar.SetClass( "lean", !ShowsBar );
	}

	/// <summary>Show the Textures view, or the properties.</summary>
	void ShowPacks( bool shown )
	{
		_packsShown = shown && _showsPacks;
		if ( _packsShown && _packs is null )
		{
			_packs = new MaterialPacks( Session );
			_scroll.AddChild( _packs );
		}

		if ( _body is not null ) _body.Style.Display = _packsShown ? DisplayMode.None : DisplayMode.Flex;
		if ( _packs is not null ) _packs.Style.Display = _packsShown ? DisplayMode.Flex : DisplayMode.None;
	}

	string FeatureKey() => string.Join( ";", Session.Features.OrderBy( f => f.Key, StringComparer.OrdinalIgnoreCase ).Select( f => $"{f.Key}={f.Value}" ) )
		+ "|" + AttributeKey();

	/// <summary>Make the shader, features and properties again: the schema changed (a feature, the shader).</summary>
	void Rebuild()
	{
		_body ??= _scroll.AddChild<Panel>( "body" );

		_previous = _built;
		_built = new();
		_order = new();
		_builtFor = Session.Schema;
		_builtFeatures = FeatureKey();

		try
		{
			Take( "shader", _body, ShaderBox );
			AddAttributes();

			if ( Session.Schema is not { } schema )
			{
				var text = Session.SchemaError ?? "The shader can't be read";
				Take( $"message|{text}", _body, () => { var message = _body.AddChild<Sandbox.UI.Label>( "message" ); message.Text = text; return message; } );
				return;
			}

			// The features' groups first, as the shader declares them, each with its features on top and then the properties
			// of that heading: a group stays where it is when a feature shows or hides its properties
			_features = [.. schema.Features.Where( f => !f.Hidden && f.Max > f.Min )];
			_featuresPlaced = new( StringComparer.OrdinalIgnoreCase );
			_ruledOut = schema.RuledOut( Session.Features );

			foreach ( var name in _features.Select( FeatureGroup ).Distinct( StringComparer.OrdinalIgnoreCase ).ToList() )
				AddFeatures( Group( name, false ), name );

			AddProperties( schema );
		}
		finally
		{
			_features = null;
			_featuresPlaced = null;
			_ruledOut = null;

			foreach ( var (_, stale) in _previous ) if ( stale.IsValid() ) stale.Delete( true );
			_previous = null;

			Order( _body );
			foreach ( var (_, panel) in _built ) if ( panel is ControlSheetGroup group ) Order( group.Body );
			_order = null;
		}
	}

	/// <summary>
	/// The panel keyed <paramref name="key"/> under <paramref name="parent"/>: last build's, left where it is, or a new one
	/// <paramref name="make"/> makes there. The key says what the panel shows, so a kept one needs nothing set again.
	/// </summary>
	T Take<T>( string key, Panel parent, Func<T> make ) where T : Panel
	{
		while ( _built.ContainsKey( key ) ) key += "+";

		if ( _previous.Remove( key, out var old ) && old is T kept && kept.IsValid() )
		{
			if ( kept.Parent != parent ) kept.Parent = parent;
		}
		else
		{
			if ( old.IsValid() ) old.Delete( true );
			kept = make();
			if ( kept is null ) return null;
		}

		_built[key] = kept;
		_order[kept] = _order.Count;
		return kept;
	}

	/// <summary>Put <paramref name="parent"/>'s children in the order this build took them, if they aren't already.</summary>
	void Order( Panel parent )
	{
		var last = -1;
		foreach ( var child in parent.Children )
		{
			var index = _order.GetValueOrDefault( child, int.MaxValue );
			if ( index < last )
			{
				parent.SortChildren( p => _order.GetValueOrDefault( p, int.MaxValue ) );
				return;
			}

			last = index;
		}
	}

	/// <summary>The row keyed <paramref name="key"/> in <paramref name="group"/>: last build's or a new one.</summary>
	Panel Row( ControlSheetGroup group, string key, Func<SerializedProperty> property )
		=> Take( $"row|{key}", group.Body, () => property() is { } made ? Row( group, made ) : null );

	/// <summary>A subgroup's heading in <paramref name="group"/>.</summary>
	void Subgroup( ControlSheetGroup group, string text )
		=> Take( $"subgroup|{group.Header.Title}|{text}", group.Body, () => { var label = group.Body.AddChild<Sandbox.UI.Label>( "subgroup" ); label.Text = text; return label; } );

	/// <summary>The shader picker, across the top.</summary>
	Panel ShaderBox()
	{
		var box = _body.AddChild<Panel>( "shader" );
		var property = Property<string>( "shader", "Shader", "The shader the material is drawn with",
			() => Session.ResolvedShader ?? ShaderSource( Session.Document.Shader ), value => { if ( !string.IsNullOrWhiteSpace( value ) ) Session.Document.Shader = value; },
			new MaterialShaderPathAttribute() );

		if ( BaseControl.CreateFor( property ) is { } control ) box.AddChild( control );
		return box;
	}

	static string FeatureGroup( MaterialSchema.Feature feature ) => feature.Group.Length > 0 ? feature.Group : "Features";

	/// <summary>The features of group <paramref name="name"/> in <paramref name="group"/>, once a build.</summary>
	void AddFeatures( ControlSheetGroup group, string name )
	{
		if ( _features is null || !_featuresPlaced.Add( name ) ) return;

		var schema = Session.Schema;
		foreach ( var feature in _features.Where( f => string.Equals( FeatureGroup( f ), name, StringComparison.OrdinalIgnoreCase ) ) )
		{
			var ruled = _ruledOut.GetValueOrDefault( feature.Name ) ?? [];
			var value = Session.GetFeature( feature );
			var title = FeatureTitle( feature );

			if ( feature.Min == 0 && feature.Max == 1 )
			{
				// It can't be turned on, or off, while a rule rules that out
				var rule = value == 0 ? At( ruled, 1 ) : -1;
				var featureName = feature.Name;
				var row = Row( group, $"feature|{featureName}|{title}|{(rule >= 0 ? schema.Rules[rule].Message ?? "-" : "")}", () => Property<bool>( featureName, title, featureName,
					() => Session.Schema?.FindFeature( featureName ) is { } f && Session.GetFeature( f ) != 0,
					on => { if ( Session.Schema?.FindFeature( featureName ) is { } f ) Session.SetFeature( f, on ? 1 : 0 ); } ) );

				if ( rule >= 0 && row is not null && !row.HasClass( "ruled-out" ) ) RuledOut( row, schema.Rules[rule] );
				continue;
			}

			// A value a rule rules out isn't offered, unless the material has it
			var options = new List<Sandbox.UI.Option>();
			for ( int i = feature.Min; i <= feature.Max; i++ )
			{
				if ( At( ruled, i ) >= 0 && i != value ) continue;
				var valueName = i - feature.Min < feature.ValueNames.Count ? feature.ValueNames[i - feature.Min] : i.ToString();
				options.Add( new Sandbox.UI.Option( valueName, i.ToString() ) );
			}

			// A choice named as its group is the group's mode (Detail Texture's)
			var shownAs = string.Equals( title, name, StringComparison.OrdinalIgnoreCase ) ? "Mode" : title;
			var choiceName = feature.Name;
			Take( $"choice|{choiceName}|{shownAs}|{value}|{string.Join( ",", options.Select( o => o.Value ) )}", group.Body, () =>
			{
				var line = group.Body.AddChild<Panel>( "feature" );
				line.AddChild<Sandbox.UI.Label>( "title" ).Text = shownAs;
				line.Tooltip = choiceName;
				var dropdown = line.AddChild<DropDown>();
				dropdown.Options.AddRange( options );
				dropdown.Value = value.ToString();
				dropdown.ValueChanged = text => { if ( int.TryParse( text, out var v ) && Session.Schema?.FindFeature( choiceName ) is { } f ) Session.SetFeature( f, v ); };
				return line;
			} );
		}
	}

	static int At( int[] ruled, int value ) => value >= 0 && value < ruled.Length ? ruled[value] : -1;

	static void RuledOut( Panel row, MaterialSchema.Rule rule )
	{
		row.AddClass( "ruled-out" );
		row.Tooltip = string.IsNullOrWhiteSpace( rule.Message ) ? "Ruled out by another feature" : rule.Message;
	}

	/// <summary>A feature's name for the UI: its group name less the group, or its own name made readable.</summary>
	static string FeatureTitle( MaterialSchema.Feature feature )
	{
		var name = feature.Name.StartsWith( "F_", StringComparison.Ordinal ) ? feature.Name[2..] : feature.Name;
		var words = name.Split( '_', StringSplitOptions.RemoveEmptyEntries ).Select( w => w.Length > 1 ? char.ToUpperInvariant( w[0] ) + w[1..].ToLowerInvariant() : w.ToUpperInvariant() );
		return string.Join( " ", words );
	}

	void AddProperties( MaterialSchema schema )
	{
		ControlSheetGroup group = null;
		string heading = null, subgroup = null;
		foreach ( var listed in schema.EditorOrder() )
		{
			var title = listed.Heading.Length > 0 ? listed.Heading : "Other";
			if ( group is null || !string.Equals( heading, title, StringComparison.OrdinalIgnoreCase ) )
			{
				heading = title;
				subgroup = null;
				group = Group( title, false );
			}

			if ( listed.Subgroup.Length > 0 && !string.Equals( subgroup, listed.Subgroup, StringComparison.OrdinalIgnoreCase ) )
			{
				subgroup = listed.Subgroup;
				Subgroup( group, listed.Subgroup.TrimStart( '!' ) );
			}
			else if ( listed.Subgroup.Length == 0 )
			{
				subgroup = null;
			}

			if ( listed.Property.Kind == MaterialSchema.PropertyKind.Texture )
			{
				var name = listed.Property.Name;
				var shownAs = ShortTitle( title, listed.DisplayName, texture: true );
				Take( $"slot|{RowKey( listed )}", group.Body, () =>
				{
					var slot = new MaterialTextureSlot( Session, name, shownAs );
					group.Body.AddChild( slot );
					return slot;
				} );
				continue;
			}

			Row( group, RowKey( listed ), () => PropertyFor( listed, title ) );
		}
	}

	/// <summary>
	/// The source file, for the picker, of a shader that wasn't found (<see cref="MaterialSession.ResolvedShader"/>): a material
	/// can name the compiled file (<c>shaders/standard.shader_c</c>), which is the same shader.
	/// </summary>
	static string ShaderSource( string shader )
		=> shader is { Length: > 2 } && shader.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) ? shader[..^2] : shader;

	/// <summary>
	/// A property's name in its group: without the group's name in front, a leading "Map" or a trailing "Factor"
	/// (<c>Normal Map Scale Factor</c> under Normal is Scale). The tooltip keeps the whole name. A texture input named as its
	/// group is the group's Texture.
	/// </summary>
	internal static string ShortTitle( string heading, string title, bool texture = false )
	{
		var words = title.Split( ' ', StringSplitOptions.RemoveEmptyEntries ).ToList();
		var lead = heading.Split( ' ', StringSplitOptions.RemoveEmptyEntries );

		// "Tex Coord" stands for "Texture Coordinates"
		if ( heading.StartsWith( "Texture Coord", StringComparison.OrdinalIgnoreCase ) && words.Count > 2 && words[0] == "Tex" && words[1] == "Coord" ) words.RemoveRange( 0, 2 );
		else if ( words.Count >= lead.Length && words.Take( lead.Length ).SequenceEqual( lead, StringComparer.OrdinalIgnoreCase ) ) words.RemoveRange( 0, lead.Length );

		if ( words.Count > 1 && words[0] == "Map" ) words.RemoveAt( 0 );
		if ( words.Count > 1 && words[^1] == "Factor" ) words.RemoveAt( words.Count - 1 );
		if ( words.Count == 0 ) return texture ? "Texture" : title;
		return string.Join( " ", words );
	}

	/// <summary>What a property's row shows: two properties with the same key get the same control.</summary>
	static string RowKey( MaterialSchema.ListedProperty listed )
	{
		var p = listed.Property;
		static string Of( float[] values ) => values is null ? "-" : string.Join( ",", values );
		return $"{p.Name}|{p.Kind}|{p.Components}|{p.Ui}|{p.Step}|{Of( p.Default )}|{Of( p.Min )}|{Of( p.Max )}|{listed.DisplayName}";
	}

	/// <summary>The serialized property a row edits a schema parameter through, of the type its control wants (an input texture has a <see cref="MaterialTextureSlot"/>).</summary>
	SerializedProperty PropertyFor( MaterialSchema.ListedProperty listed, string heading )
	{
		var p = listed.Property;
		var name = p.Name;
		var title = ShortTitle( heading, listed.DisplayName );
		var description = title == listed.DisplayName ? "" : listed.DisplayName;

		if ( p.Kind == MaterialSchema.PropertyKind.Bool )
			return Property<bool>( name, title, description, () => Session.GetVector( p ).x != 0, on => Session.SetVector( p, new Vector4( on ? 1 : 0, 0, 0, 0 ) ) );

		// A scalar gets a slider. A stepped vector uses each component's own bounds while scrubbing.
		RangeAttribute RangeFor( int i )
		{
			if ( p.Min is not { } min || p.Max is not { } max || i >= min.Length || i >= max.Length ) return null;
			return max[i] > min[i] && max[i] < 1e8f ? new RangeAttribute( min[i], max[i] ) : null;
		}

		var attributes = new List<Attribute>();
		if ( p.Components == 1 && RangeFor( 0 ) is { } range ) attributes.Add( range );
		if ( p.Kind == MaterialSchema.PropertyKind.Int )
			attributes.Add( new StepAttribute( p.Step > 0 ? p.Step : 1 ) );
		else if ( p.Step > 0 && float.IsFinite( p.Step ) )
			attributes.Add( new ScrubStepAttribute( p.Step, RangeFor ) );

		if ( p.Components == 1 && p.Kind == MaterialSchema.PropertyKind.Int )
			return Property<int>( name, title, description, () => (int)MathF.Round( Session.GetVector( p ).x ), v => Session.SetVector( p, new Vector4( v, 0, 0, 0 ), name ), [.. attributes] );

		if ( p.Components == 1 )
			return Property<float>( name, title, description, () => Session.GetVector( p ).x, v => Session.SetVector( p, new Vector4( v, 0, 0, 0 ), name ), [.. attributes] );

		if ( string.Equals( p.Ui, "Color", StringComparison.OrdinalIgnoreCase ) && p.Components >= 3 )
		{
			var alpha = p.Components == 4;
			return Property<Color>( name, title, description,
				() => { var v = Session.GetVector( p ); return new Color( v.x, v.y, v.z, alpha ? v.w : 1 ); },
				c => Session.SetVector( p, new Vector4( c.r, c.g, c.b, alpha ? c.a : 0 ), name ) );
		}

		return p.Components switch
		{
			2 => Property<Vector2>( name, title, description, () => { var v = Session.GetVector( p ); return new Vector2( v.x, v.y ); }, v => Session.SetVector( p, new Vector4( v.x, v.y, 0, 0 ), name ), [.. attributes] ),
			3 => Property<Vector3>( name, title, description, () => { var v = Session.GetVector( p ); return new Vector3( v.x, v.y, v.z ); }, v => Session.SetVector( p, new Vector4( v.x, v.y, v.z, 0 ), name ), [.. attributes] ),
			_ => Property<Vector4>( name, title, description, () => Session.GetVector( p ), v => Session.SetVector( p, v, name ), [.. attributes] ),
		};
	}

	static SerializedProperty Property<T>( string name, string title, string description, Func<T> get, Action<T> set, params Attribute[] attributes )
	{
		// A vector's control edits its components through the value as an object, which a property made from a getter and
		// setter offers only through the type library
		var property = new ActionBasedSerializedProperty<T>( name, title, description, get, set, attributes, null );
		property.PropertyToObject = _ => EditorTypeLibrary.CreateProperty( title, get, set ).TryGetAsObject( out var so ) ? so : null;
		return property;
	}

	/// <summary>The group headed <paramref name="title"/>: this build's, last build's or a new one.</summary>
	ControlSheetGroup Group( string title, bool folded ) => _built.GetValueOrDefault( $"group|{title}" ) as ControlSheetGroup ?? Take( $"group|{title}", _body, () =>
	{
		var group = _body.AddChild<ControlSheetGroup>();
		group.Header.Title = title;
		group.SetClass( "titled", true );
		group.SetFoldable( $"materialsheet2.{title}", folded );
		return group;
	} );

	static ControlSheetRow Row( ControlSheetGroup group, SerializedProperty property )
	{
		var row = group.Body.AddChild<ControlSheetRow>();
		row.Initialize( property );
		return row;
	}
}

/// <summary>
/// The path of a material's shader. Its picker only lists shaders materials can be made with (<see cref="Asset.IsMaterialShader"/>).
/// </summary>
public sealed class MaterialShaderPathAttribute : AssetPathAttribute
{
	public override string AssetTypeExtension => "shader";
}
