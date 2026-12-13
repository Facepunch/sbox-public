using Sandbox.UI.Construct;
using System.Globalization;
using PanelLabel = Sandbox.UI.Label;
using PanelOption = Sandbox.UI.Option;

namespace Editor.ModelDoc;

[CustomEditor( typeof( string ), NamedEditor = "modeldoc.choice" )]
[CustomEditor( typeof( int ), NamedEditor = "modeldoc.choice" )]
internal sealed class ModelDocChoiceControl : BaseControl
{
	// Name lists run to hundreds of bones; past this they open in a search picker instead of a menu
	private const int MenuLimit = 16;

	private static readonly object s_typeName = new();

	private ModelDocChoicesAttribute _choices;
	private bool _isInteger;
	private Panel _dropdown;
	private PanelLabel _label;
	private string _shown;

	public override bool SupportsMultiEdit => false;

	public ModelDocChoiceControl()
	{
		AddClass( "modeldoc-choice" );
	}

	public override void Rebuild()
	{
		DeleteChildren( true );
		_shown = null;

		if ( Property is null )
			return;

		Property.TryGetAttribute( out _choices );
		_isInteger = Property.PropertyType == typeof( int );

		_dropdown = Add.Panel( "choice-dropdown" );
		_label = _dropdown.Add.Label( "", "choice-text" );
		_dropdown.Add.Icon( "arrow_drop_down", "choice-arrow" );
		_dropdown.AddEventListener( "onclick", OpenChoices );

		if ( _choices?.PickInViewport == true )
			ModelDocNodeUi.IconButton( this, "colorize", "Pick in the viewport", PickInViewport );

		Refresh();
	}

	public override void Tick()
	{
		base.Tick();
		Refresh();
	}

	private void Refresh()
	{
		if ( _label is null )
			return;

		var current = Current();
		if ( current == _shown )
			return;

		_shown = current;
		var text = LabelOf( current );
		_label.Text = text.Length == 0 ? "None" : text;
		_label.SetClass( "empty", text.Length == 0 );
		_dropdown.Tooltip = text;
	}

	private void OpenChoices()
	{
		if ( !Property.IsEditable )
			return;

		var current = Current();
		var choices = _choices?.Choices ?? [];
		var freeText = (_choices?.FreeText ?? true) && !_isInteger;

		if ( choices.Length > MenuLimit )
		{
			var options = new List<PanelOption>();
			if ( freeText )
			{
				options.Add( new PanelOption( "None", "" ) );
				options.Add( new PanelOption( "Type a Name...", "edit", s_typeName ) );
			}

			// A value saved by something newer, or by hand, still has to show and stay selected
			if ( current.Length > 0 && !choices.Contains( current ) )
				options.Add( new PanelOption( LabelOf( current ), "check", current ) );

			for ( var i = 0; i < choices.Length; i++ )
				options.Add( new PanelOption( _choices.Labels[i], choices[i] == current ? "check" : null, choices[i] ) );

			_ = new SearchPicker( ModelDocNodeUi.Host( this ), Property.DisplayName, options, option =>
			{
				if ( option.Value == s_typeName )
					AskName( current );
				else if ( option.Value is string value )
					Set( value );
			} );
			return;
		}

		ModelDocDialog.ContextMenu( _dropdown, menu =>
		{
			if ( freeText )
			{
				menu.AddOption( "None", null, () => Set( "" ) ).Enabled = current.Length > 0;
				menu.AddOption( "Type a Name...", "edit", () => AskName( current ) );

				if ( choices.Length > 0 )
					menu.AddSeparator();
			}

			if ( current.Length > 0 && !choices.Contains( current ) )
				menu.AddOption( LabelOf( current ), "check", () => { } );

			for ( var i = 0; i < choices.Length; i++ )
			{
				var choice = choices[i];
				menu.AddOption( _choices.Labels[i], choice == current ? "check" : null, () => Set( choice ) );
			}
		}, Popup.PositionMode.BelowStretch );
	}

	private void AskName( string current ) =>
		ModelDocDialog.AskString( this, Property.DisplayName, Property.Description ?? "", current, "OK", text => Set( text.Trim() ) );

	private string Current() => _isInteger
		? Property.GetValue<int>().ToString( CultureInfo.InvariantCulture )
		: Property.GetValue<string>() ?? "";

	private string LabelOf( string value ) => _choices?.LabelFor( value ) ?? value;

	private void PickInViewport()
	{
		(Property as ModelDocSerializedProperty)?.PickInViewport( picked =>
		{
			if ( IsValid && !string.IsNullOrWhiteSpace( picked ) )
				Set( picked );
		} );
	}

	private void Set( string value )
	{
		if ( !IsValid || string.Equals( Current(), value, StringComparison.Ordinal ) )
			return;

		Property.Parent?.NoteStartEdit( Property );

		if ( _isInteger )
		{
			if ( !int.TryParse( value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number ) )
				return;

			Property.SetValue( number );
		}
		else
		{
			Property.SetValue( value );
		}

		Property.Parent?.NoteFinishEdit( Property );
	}
}

[CustomEditor( typeof( float ), NamedEditor = "modeldoc.presets" )]
[CustomEditor( typeof( int ), NamedEditor = "modeldoc.presets" )]
internal sealed class ModelDocPresetsControl : BaseControl
{
	private IReadOnlyList<ModelDocPropertyPreset> _presets = [];
	private PanelLabel _label;
	private float? _shown;

	public override bool SupportsMultiEdit => false;

	public ModelDocPresetsControl()
	{
		AddClass( "modeldoc-presets" );
	}

	public override void Rebuild()
	{
		DeleteChildren( true );
		_shown = null;

		if ( Property is null )
			return;

		_presets = Property.TryGetAttribute<ModelDocPresetsAttribute>( out var attribute ) ? attribute.Presets : [];

		AddChild( new NumberEntry { Property = Property } );

		var button = Add.Panel( "preset-button" );
		button.Tooltip = "Presets";
		button.AddEventListener( "onclick", OpenMenu );
		_label = button.Add.Label( "", "preset-label" );
		button.Add.Icon( "arrow_drop_down" );

		Refresh();
	}

	public override void Tick()
	{
		base.Tick();
		Refresh();
	}

	private void Refresh()
	{
		if ( _label is null )
			return;

		var value = Property.GetValue<float>();
		if ( _shown == value )
			return;

		_shown = value;
		var preset = _presets.FirstOrDefault( x => float.TryParse( x.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number ) && number == value );
		_label.Text = preset.Label ?? "";
		ModelDocNodeUi.SetVisible( _label, !string.IsNullOrEmpty( preset.Label ) );
	}

	private void OpenMenu()
	{
		ModelDocDialog.ContextMenu( this, menu =>
		{
			foreach ( var preset in _presets )
				menu.AddOption( $"{preset.Label} ({preset.Value})", null, () => Apply( preset ) );
		} );
	}

	private void Apply( ModelDocPropertyPreset preset )
	{
		if ( !IsValid || !float.TryParse( preset.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number ) )
			return;

		Property.Parent?.NoteStartEdit( Property );

		if ( Property.PropertyType == typeof( int ) )
			Property.SetValue( (int)number );
		else
			Property.SetValue( number );

		Property.Parent?.NoteFinishEdit( Property );
	}
}
