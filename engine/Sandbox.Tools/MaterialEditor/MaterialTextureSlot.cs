using Borealis.Slang;
using Sandbox.UI;
using System;

namespace Editor;

/// <summary>
/// An input texture's row in a <see cref="MaterialSheet"/>, on one line: its name, what it is (an image, a colour or a
/// value, switched from the button in front), the control for that, and a menu at the end: the image's settings, a view of
/// the image, filling the other inputs from the images beside it (<c>rock_normal.png</c> beside <c>rock_color.png</c>) and
/// clearing it. The settings and the view open under the row.
/// </summary>
[StyleSheet.Inline( "materialtextureslot", Styles )]
public sealed class MaterialTextureSlot : Panel
{
	const string Styles = """
		MaterialTextureSlot { flex-direction: column; flex-shrink: 0; min-width: 0px; }
		MaterialTextureSlot > .line { flex-direction: row; align-items: center; min-height: 26px; padding: 2px 8px 2px 0px; min-width: 0px; gap: 4px; }
		MaterialTextureSlot > .line:hover { background-color: #ffffff05; }
		MaterialTextureSlot > .line > .title { width: 156px; flex-shrink: 0; padding: 0px 4px 0px 14px; color: #a8a8a8; white-space: nowrap; text-overflow: ellipsis; overflow: hidden; }
		MaterialTextureSlot > .line > .control { flex-direction: row; align-items: center; flex-grow: 1; flex-shrink: 1; flex-basis: 0px; min-width: 0px; }
		MaterialTextureSlot > .line > .control > * { flex-shrink: 1; min-width: 0px; }

		MaterialTextureSlot .tool
		{
			height: 22px;
			flex-shrink: 0;
			flex-direction: row;
			align-items: center;
			justify-content: center;
			color: #8e8e8e;
			cursor: pointer;
			pointer-events: all;

			&:hover { background-color: #ffffff12; color: #e8e8e8; }
			&.open { background-color: #ffffff1a; color: #e8e8e8; }
		}

		MaterialTextureSlot .tool > iconpanel { font-size: 15px; }
		MaterialTextureSlot .kind { width: 30px; border: 1px solid #3a3a3a; background-color: #1e1e1e; }
		MaterialTextureSlot .kind > .caret { font-size: 12px; margin-left: -2px; color: #6a6a6a; }
		MaterialTextureSlot .more { width: 20px; }

		// The image has settings of its own: a mark on the menu
		MaterialTextureSlot .more.set { color: #e0e0e0; }
		MaterialTextureSlot .more > .mark { position: absolute; top: 3px; right: 2px; width: 4px; height: 4px; background-color: #e0e0e0; display: none; }
		MaterialTextureSlot .more.set > .mark { display: flex; }

		MaterialTextureSlot > .settings { flex-direction: column; flex-shrink: 0; margin: 0px 8px 6px 14px; border: 1px solid #1a1a1a; background-color: #262626; }
		MaterialTextureSlot > .settings > .note { flex-direction: row; height: 22px; padding: 0px 8px; align-items: center; color: #8e8e8e; font-size: 11px; background-color: #2c2c2c; border-bottom: 1px solid #1a1a1a; white-space: nowrap; }
		MaterialTextureSlot > .settings > .note > .file { color: #d6d6d6; margin-right: 6px; flex-shrink: 1; text-overflow: ellipsis; overflow: hidden; }
		MaterialTextureSlot > .settings > .heading { padding: 6px 8px 2px 8px; color: #7a7a7a; font-size: 11px; }
		MaterialTextureSlot > .settings ControlSheetRow > .left { width: 132px; padding: 0px 8px 0px 8px; }
		MaterialTextureSlot > .settings > .size { flex-direction: row; align-items: center; width: 100%; min-height: 24px; padding: 1px 8px 1px 0px; }
		MaterialTextureSlot > .settings > .size > .title { width: 132px; flex-shrink: 0; padding: 0px 8px; color: #a8a8a8; }
		MaterialTextureSlot > .settings > .size > dropdown { flex-grow: 1; }
		""";

	/// <summary>What it edits.</summary>
	public MaterialSession Session { get; }

	/// <summary>The input's name (<c>TextureColor</c>).</summary>
	public string Input { get; }

	readonly Panel _line, _control, _kind, _more;
	readonly IconPanel _kindIcon;
	Panel _settings;
	MaterialTextureViewer _viewer;
	Sandbox.UI.Menu _menu;

	MaterialSchema.InputKind _shownKind = (MaterialSchema.InputKind)(-1);
	string _shownImage;
	int _seenVersion = -1;
	RealTimeSince _sinceSiblings = 10;
	IReadOnlyList<(MaterialSchema.Property Input, string File)> _siblings = [];

	/// <param name="session">What it edits.</param>
	/// <param name="input">The input's name.</param>
	/// <param name="title">Its name in the row.</param>
	/// <param name="tooltip">The row name's tooltip; the input's name when null.</param>
	public MaterialTextureSlot( MaterialSession session, string input, string title, string tooltip = null )
	{
		Session = session;
		Input = input;

		_line = AddChild<Panel>( "line" );
		var label = _line.AddChild<Sandbox.UI.Label>( "title" );
		label.Text = title;
		label.Tooltip = tooltip ?? $"{MaterialSchema.DisplayName( input )} ({input}): an image, or a constant colour or value";

		_kind = _line.AddChild<Panel>( "tool" );
		_kind.AddClass( "kind" );
		_kindIcon = _kind.AddChild<IconPanel>();
		_kind.AddChild<IconPanel>( "caret" ).Text = "arrow_drop_down";
		_kind.AddEventListener( "onclick", OpenKindMenu );

		_control = _line.AddChild<Panel>( "control" );

		_more = _line.AddChild<Panel>( "tool" );
		_more.AddClass( "more" );
		_more.AddChild<IconPanel>().Text = "more_vert";
		_more.AddChild<Panel>( "mark" );
		_more.Tooltip = "Image settings, view, fill and clear";
		_more.AddEventListener( "onclick", OpenMoreMenu );
	}

	/// <summary>The width of its name column: the sheet's, less what a host puts in front.</summary>
	public float TitleWidth
	{
		set => _line.Children.First().Style.Width = value;
	}

	MaterialSchema.Property Property => Session.Schema?.Find( Input );

	static string KindIcon( MaterialSchema.InputKind kind ) => kind switch
	{
		MaterialSchema.InputKind.Colour => "palette",
		MaterialSchema.InputKind.Value => "tune",
		_ => "image",
	};

	void OpenKindMenu()
	{
		if ( Property is not { } property ) return;
		var menu = NewMenu( _kind );
		var now = Session.GetTextureKind( property );
		foreach ( var (kind, text) in new[] { (MaterialSchema.InputKind.Image, "Image"), (MaterialSchema.InputKind.Colour, "Colour"), (MaterialSchema.InputKind.Value, "Value") } )
		{
			var k = kind;
			var option = menu.AddOption( text, KindIcon( k ), () => { if ( Property is { } p ) Session.SetTextureKind( p, k ); } );
			option.Checked = now == k || (k == MaterialSchema.InputKind.Image && now == MaterialSchema.InputKind.Default);
		}

		menu.Open( _kind, Popup.PositionMode.BelowLeft );
	}

	void OpenMoreMenu()
	{
		if ( Property is not { } property ) return;
		var menu = NewMenu( _more );
		var hasImage = !string.IsNullOrWhiteSpace( _shownImage );

		menu.AddOption( "Image Settings", "settings", () => SetSettingsOpen( _settings is null ) ).Enabled = hasImage;
		menu.AddOption( "View Image", "zoom_in", () => SetViewerOpen( _viewer is null ) ).Enabled = hasImage;
		menu.AddSeparator();

		var fill = _siblings.Count == 0 ? "Fill From Images Beside It" : $"Fill {_siblings.Count} {(_siblings.Count == 1 ? "Input" : "Inputs")} From Images Beside It";
		menu.AddOption( fill, "auto_awesome_motion", () => { if ( Property is { } p ) Session.AutoFill( p ); } ).Enabled = _siblings.Count > 0;
		menu.AddSeparator();
		menu.AddOption( "Clear", "backspace", () => { if ( Property is { } p ) Session.SetTextureKind( p, MaterialSchema.InputKind.Default ); } ).Enabled = Session.GetTexture( property ) is { Length: > 0 };

		menu.Open( _more, Popup.PositionMode.BelowRight );
	}

	Sandbox.UI.Menu NewMenu( Panel source )
	{
		_menu?.Delete( true );
		var menu = new Sandbox.UI.Menu();
		_menu = menu;
		source.SetClass( "open", true );
		menu.Closed += _ =>
		{
			source.SetClass( "open", false );
			if ( _menu == menu ) _menu = null;
			menu.Delete( true );
		};

		return menu;
	}

	public override void Tick()
	{
		base.Tick();
		if ( _seenVersion == Session.Version && _sinceSiblings < 2 ) return;
		var changed = _seenVersion != Session.Version;
		_seenVersion = Session.Version;
		if ( Property is not { } property ) return;

		var kind = Session.GetTextureKind( property );
		var image = kind == MaterialSchema.InputKind.Image ? Session.GetTexture( property ) : null;
		if ( kind != _shownKind || image != _shownImage ) Show( property, kind, image );
		else if ( changed && image is not null ) _more.SetClass( "set", MaterialSession.HasImageSettings( image ) );

		// The images beside this one, looked for again now and then: an image can be added beside it
		if ( _sinceSiblings > 1 || changed )
		{
			_sinceSiblings = 0;
			_siblings = image is null ? [] : Session.FindSiblings( property );
		}
	}

	/// <summary>The control for what the input is now.</summary>
	void Show( MaterialSchema.Property property, MaterialSchema.InputKind kind, string image )
	{
		_shownKind = kind;
		_shownImage = image;
		_control.DeleteChildren( true );

		var shown = kind == MaterialSchema.InputKind.Default ? MaterialSchema.InputKind.Image : kind;
		_kindIcon.Text = KindIcon( shown );
		_kind.Tooltip = shown switch
		{
			MaterialSchema.InputKind.Colour => "A constant colour: click to make it an image or a value",
			MaterialSchema.InputKind.Value => "A constant value: click to make it an image or a colour",
			_ => "An image: click to make it a constant colour or value",
		};

		var name = Input;
		var title = MaterialSchema.DisplayName( name );
		SerializedProperty edited = shown switch
		{
			MaterialSchema.InputKind.Colour => new ActionBasedSerializedProperty<Color>( name, title, name,
				() => { var v = Session.Schema?.Find( name ) is { } p ? Session.GetTextureConstant( p ) : default; return new Color( v.x, v.y, v.z, v.w ); },
				c => { if ( Session.Schema?.Find( name ) is { } p ) Session.SetTextureColour( p, c, name ); }, [], null ),
			MaterialSchema.InputKind.Value => new ActionBasedSerializedProperty<float>( name, title, name,
				() => Session.Schema?.Find( name ) is { } p ? Session.GetTextureConstant( p ).x : 0,
				v => { if ( Session.Schema?.Find( name ) is { } p ) Session.SetTextureValue( p, v, name ); }, [new RangeAttribute( 0, 1 )], null ),
			_ => new ActionBasedSerializedProperty<string>( name, title, name,
				() => Session.Schema?.Find( name ) is { } p ? Session.GetTexture( p ) : null,
				file => { if ( Session.Schema?.Find( name ) is { } p ) Session.SetTexture( p, file ); }, [new ImageAssetPathAttribute()], null ),
		};

		if ( BaseControl.CreateFor( edited ) is { } control ) _control.AddChild( control );

		var hasImage = !string.IsNullOrWhiteSpace( image );
		_more.SetClass( "set", hasImage && MaterialSession.HasImageSettings( image ) );
		_sinceSiblings = 10;
		SetSettingsOpen( hasImage && _settings is not null );
		SetViewerOpen( hasImage && _viewer is not null );
	}

	/// <summary>A view of the image under the row (after its settings, when they're open too); or none.</summary>
	void SetViewerOpen( bool open )
	{
		_viewer?.Delete( true );
		_viewer = null;
		if ( !open || string.IsNullOrWhiteSpace( _shownImage ) ) return;

		_viewer = AddChild<MaterialTextureViewer>();
		_viewer.Texture = Texture.Load( _shownImage, false );
		_viewer.OnClose = () => SetViewerOpen( false );
	}

	/// <summary>Where each image setting goes, and its name as a positive ("Compression" for <c>nocompress</c>, shown inverted).</summary>
	static readonly (string Heading, string Key, string Title, bool Inverted)[] SettingLayout =
	[
		("Sampling", "clampu", "Clamp U", false),
		("Sampling", "clampv", "Clamp V", false),
		("Sampling", "clampw", "Clamp W", false),
		("Build", "nocompress", "Compression", true),
		("Build", "nomip", "Mips", true),
		("Build", "nolod", "Mip Dropping", true),
		("Build", "maxres", "Max Size", false),
		("Adjust", "legacy_source1_inverted_normal", "Invert Green (-Y)", false),
		("Adjust", "brightness", "Brightness", false),
		("Adjust", "brightness_offset", "Brightness Offset", false),
	];

	/// <summary>The image's settings under the row, made again for the image shown; or none.</summary>
	void SetSettingsOpen( bool open )
	{
		_settings?.Delete( true );
		_settings = null;
		if ( !open || string.IsNullOrWhiteSpace( _shownImage ) ) return;

		var image = _shownImage;
		_settings = AddChild<Panel>( "settings" );
		SetChildIndex( _settings, 1 );

		var note = _settings.AddChild<Panel>( "note" );
		note.AddChild<Sandbox.UI.Label>( "file" ).Text = System.IO.Path.GetFileName( image );
		note.AddChild<Sandbox.UI.Label>().Text = "· shared by every material that uses it";
		note.Tooltip = $"{image}: these are the image's own settings, kept in its .meta, so they change every texture made from it. They apply at once and aren't undone with the material.";

		string heading = null;
		foreach ( var (group, key, title, inverted) in SettingLayout )
		{
			if ( MaterialSession.ImageSettings.FirstOrDefault( x => x.Key == key ) is not { } s ) continue;
			if ( group != heading )
			{
				heading = group;
				_settings.AddChild<Sandbox.UI.Label>( "heading" ).Text = group;
			}

			if ( s.Key == "maxres" )
			{
				SizeRow( image, s, title );
				continue;
			}

			SerializedProperty property = s.Kind == MaterialSession.ImageSettingKind.Bool
				? new ActionBasedSerializedProperty<bool>( s.Key, title, s.Description, () => (MaterialSession.GetImageSetting( image, s ) != 0) != inverted, on => Session.SetImageSetting( image, s, on != inverted ? 1 : 0 ), [], null )
				: new ActionBasedSerializedProperty<float>( s.Key, title, s.Description, () => MaterialSession.GetImageSetting( image, s ), v => Session.SetImageSetting( image, s, v ), [], null );

			var row = _settings.AddChild<ControlSheetRow>();
			row.Initialize( property );
		}
	}

	/// <summary>The largest size, picked from powers of two (and whatever the image's <c>.meta</c> has).</summary>
	void SizeRow( string image, MaterialSession.ImageSetting setting, string title )
	{
		var line = _settings.AddChild<Panel>( "size" );
		var label = line.AddChild<Sandbox.UI.Label>( "title" );
		label.Text = title;
		line.Tooltip = setting.Description;

		var value = (int)MaterialSession.GetImageSetting( image, setting );
		var sizes = new List<int> { 0, 8192, 4096, 2048, 1024, 512, 256, 128, 64, 32 };
		if ( !sizes.Contains( value ) ) sizes.Add( value );

		var dropdown = line.AddChild<DropDown>();
		dropdown.Options.AddRange( sizes.OrderByDescending( s => s == 0 ? int.MaxValue : s ).Select( s => new Sandbox.UI.Option( s == 0 ? "Full" : s.ToString(), s.ToString() ) ) );
		dropdown.Value = value.ToString();
		dropdown.ValueChanged = text => { if ( int.TryParse( text, out var v ) ) Session.SetImageSetting( image, setting, v ); };
	}

	public override void OnDeleted()
	{
		_menu?.Delete( true );
		base.OnDeleted();
	}
}
