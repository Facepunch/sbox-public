using Sandbox;
using Sandbox.ModelDoc.Document;
using Sandbox.ModelDoc.Editing;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Editor.ModelDoc;

[AttributeUsage( AttributeTargets.All )]
internal sealed class ModelDocChoicesAttribute : Attribute
{
	// Text even for an int property, which parses them back
	public string[] Choices { get; }
	public string[] Labels { get; }
	public bool FreeText { get; }
	public bool PickInViewport { get; }

	public ModelDocChoicesAttribute( string[] choices, bool freeText, bool pickInViewport = false, string[] labels = null )
	{
		Choices = choices;
		Labels = labels ?? choices;
		FreeText = freeText;
		PickInViewport = pickInViewport;
	}

	public string LabelFor( string value )
	{
		var index = Array.IndexOf( Choices, value );
		return index >= 0 ? Labels[index] : value;
	}
}

[AttributeUsage( AttributeTargets.All )]
internal sealed class ModelDocPresetsAttribute : Attribute
{
	public IReadOnlyList<ModelDocPropertyPreset> Presets { get; }

	public ModelDocPresetsAttribute( IReadOnlyList<ModelDocPropertyPreset> presets )
	{
		Presets = presets;
	}
}

internal sealed class ModelDocSerializedObject : SerializedObject
{
	private readonly ModelDocNode _node;

	public override string TypeName => _node.ClassName;
	public override string TypeTitle => ModelDocPropertyAdapter.GetDisplayName( _node.ClassName );
	public override IEnumerable<object> Targets => [_node];

	public IReadOnlyList<ModelDocProperty> Unsupported { get; }

	// Members that only matter for one setting of a sibling. Show keeps the member visible only while the sibling
	// holds the value; otherwise the member hides while it does.
	private static readonly Dictionary<string, (string Controller, object Value, bool Show)> s_conditions = new( StringComparer.Ordinal )
	{
		["global_default_material"] = ("use_global_default", true, true),
		["swing_limit"] = ("enable_swing_limit", true, true),
		["swing_offset_angle"] = ("enable_swing_limit", true, true),
		["min_twist_angle"] = ("enable_twist_limit", true, true),
		["max_twist_angle"] = ("enable_twist_limit", true, true),
		["min_angle"] = ("enable_limit", true, true),
		["max_angle"] = ("enable_limit", true, true),
		["min_offset"] = ("enable_limit", true, true),
		["max_offset"] = ("enable_limit", true, true),
		["placement_bone"] = ("placement_mode", "bone", true),
		["placement_attach"] = ("placement_mode", "attachment", true),
		["up_vector"] = ("up_type", 2, false),
		["mass_center_override"] = ("use_mass_center_override", true, true),
		["meshes"] = ("auto_simplify_mode", 1, false),
		["auto_reduction"] = ("auto_simplify_mode", 0, false),
		["auto_max_error"] = ("auto_simplify_mode", 0, false),
		["auto_regularize"] = ("auto_simplify_mode", 0, false),
		["auto_lock_border_vertices"] = ("auto_simplify_mode", 0, false),
		["auto_permissive_simplification"] = ("auto_simplify_mode", 0, false),
		["auto_protect_uv_seams"] = ("auto_simplify_mode", 0, false),
		["auto_prune_isolated_components"] = ("auto_simplify_mode", 0, false),
		["auto_strip_vertex_color"] = ("auto_simplify_mode", 0, false),
		["auto_material_culling_enabled"] = ("auto_simplify_mode", 0, false)
	};

	public ModelDocSerializedObject( ModelDocPresenter presenter, ModelDocNode node, string[] hide = null )
	{
		_node = node;

		var properties = ModelDocPropertyAdapter.GetProperties( presenter.Document, node, presenter.Archetypes, presenter.ExternalSuggestions );
		var supported = new List<ModelDocSerializedProperty>();
		var unsupported = new List<ModelDocProperty>();
		var order = 0;

		foreach ( var property in properties )
		{
			if ( hide is not null && hide.Contains( property.Name ) )
				continue;

			if ( ModelDocSerializedProperty.GetPropertyType( property ) is null )
				unsupported.Add( property );
			else
				supported.Add( new ModelDocSerializedProperty( this, presenter, node, property, order++ ) );
		}

		// A condition on a sibling that isn't shown would hide the member for good, so only add the ones that can resolve.
		foreach ( var property in supported )
		{
			if ( !s_conditions.TryGetValue( property.Name, out var condition ) ||
				!supported.Any( x => x.Name == condition.Controller ) )
			{
				continue;
			}

			property.AddAttribute( condition.Show
				? new ShowIfAttribute( condition.Controller, condition.Value )
				: new HideIfAttribute( condition.Controller, condition.Value ) );
		}

		PropertyList = [.. supported];
		Unsupported = unsupported;
	}

	// The controls poll their values, so refreshing the backing values is enough
	public void Reload()
	{
		foreach ( var property in PropertyList.OfType<ModelDocSerializedProperty>() )
			property.Reload();
	}

	public override void NoteFinishEdit( SerializedProperty childProperty )
	{
		base.NoteFinishEdit( childProperty );
		(childProperty as ModelDocSerializedProperty)?.Finish();
	}
}

internal sealed class ModelDocSerializedProperty : SerializedProperty
{
	private readonly ModelDocSerializedObject _parent;
	private readonly ModelDocPresenter _presenter;
	private readonly ModelDocNode _node;
	private readonly ModelDocProperty _property;
	private Attribute[] _attributes;
	private Kv3Value _value;

	public override SerializedObject Parent => _parent;
	public override bool IsProperty => true;
	public override string Name => _property.Name;
	public override string DisplayName => _property.DisplayName;
	public override string Description => _property.HelpText;
	// Long name lists get their own group after everything else, so the short settings stay at the top
	public override string GroupName => ModelDocListTypes.GetEditorType( _property ) is not null ? _property.DisplayName : _property.GroupName;
	public override int Order { get; }
	public override bool IsEditable => _property.IsEditable || Unwrap( _value ) is Kv3ArrayValue or Kv3ObjectValue;
	public override Type PropertyType => ModelDocListTypes.GetEditorType( _property ) ?? GetPropertyType( _property );

	internal ModelDocNode Node => _node;
	internal ModelDocPresenter Presenter => _presenter;

	internal static readonly string[] BoneMembers =
	[
		"parent_bone", "target_bone", "bone", "bone_name", "parent_body", "child_body", "anchor_bone",
		"constrained_bone", "placement_bone", "original_bone_name"
	];

	public ModelDocSerializedProperty( ModelDocSerializedObject parent, ModelDocPresenter presenter, ModelDocNode node, ModelDocProperty property, int order )
	{
		_parent = parent;
		_presenter = presenter;
		_node = node;
		_property = property;
		// Nested controls mutate their backing value before notifying us, so keep it detached for the transaction
		_value = property.Value.Clone();
		Order = order;
		_attributes = BuildAttributes( property );
	}

	public override IEnumerable<Attribute> GetAttributes() => _attributes;

	internal void AddAttribute( Attribute attribute ) => _attributes = [.. _attributes, attribute];

	public override T GetValue<T>( T defaultValue = default )
	{
		var value = ToClr( Unwrap( _value ), _property.Name );
		if ( value is null )
			return defaultValue;

		if ( value is T typed )
			return typed;

		try
		{
			return (T)Convert.ChangeType( value, typeof( T ), CultureInfo.InvariantCulture );
		}
		catch ( Exception )
		{
			return defaultValue;
		}
	}

	public override void SetValue<T>( T value )
	{
		if ( ToKv3( value ) is not { } kv3 )
			return;

		_value = Rewrap( _value, ModelDocKv3Bridge.MatchKind( _value, kv3 ) );
		Notify();
	}

	public void Reload()
	{
		if ( !_node.TryGetMember( Name, out var current ) &&
			!ModelDocPropertyAdapter.TryGetDisplayDefault( _node, Name, out current ) )
		{
			return;
		}

		if ( !current.SemanticEquals( _value ) )
			_value = current.Clone();
	}

	public void Finish() => _presenter.FinishContinuousEdit();

	public void PickInViewport( Action<string> picked ) =>
		_presenter.PickRequested?.Invoke( $"Pick a bone for {DisplayName}", picked );

	public static Type GetPropertyType( ModelDocProperty property )
	{
		// The KV3 bridge can edit arrays and objects the adapter's text formatter cannot represent.
		if ( !property.IsEditable && ModelDocKv3Bridge.Unwrap( property.Value ) is not (Kv3ArrayValue or Kv3ObjectValue) )
			return null;

		return ModelDocKv3Bridge.GetPropertyType( property.Value, property.Name, property.Attribute?.DataType );
	}

	public override bool TryGetAsObject( out SerializedObject obj )
	{
		obj = null;

		switch ( Unwrap( _value ) )
		{
			case Kv3ObjectValue nested:
				obj = new ModelDocKv3Object( nested, Notify, this );
				return true;

			case Kv3ArrayValue array when PropertyType == typeof( Kv3Value[] ):
				obj = new ModelDocKv3Array( array, _property.Name, Notify, this );
				return true;

			default:
				return ModelDocSerializedValue.TryGetStructObject( this, out obj );
		}
	}

	private void Notify() => _presenter.SetNodeProperty( _node, _property.Name, _value );

	private Attribute[] BuildAttributes( ModelDocProperty property )
	{
		var attributes = new List<Attribute>();
		if ( ModelDocListTypes.GetEditorType( property ) is not null )
			attributes.Add( new GroupAttribute( property.DisplayName ) { Order = 1 } );
		var value = Unwrap( property.Value );
		var isNumber = value is Kv3IntValue or Kv3UIntValue or Kv3DoubleValue;

		if ( property.HasRange && isNumber )
			attributes.Add( new RangeAttribute( (float)property.Minimum, (float)property.Maximum ) );

		var enumChoices = ModelDocEnumChoices.Get( property.Attribute );

		if ( value is Kv3StringValue && property.AssetExtensions is { Count: > 0 } )
		{
			var extensions = property.AssetExtensions;
			if ( extensions.Any( IsCompiledResource ) )
				attributes.Add( new ResourceTypeAttribute( extensions.First( IsCompiledResource ) ) );
			else
				attributes.Add( new FilePathAttribute( string.Join( ',', extensions ) ) );
		}
		else if ( enumChoices.Count > 0 && IsSameKind( value, enumChoices[0].Value ) )
		{
			attributes.Add( new EditorAttribute( "modeldoc.choice" ) );
			attributes.Add( new ModelDocChoicesAttribute(
				[.. enumChoices.Select( x => ChoiceText( x.Value ) )],
				false,
				labels: [.. enumChoices.Select( x => x.Label )] ) );
		}
		else if ( value is Kv3StringValue && IsTagMember( property.Name ) )
		{
			attributes.Add( new EditorAttribute( "tags" ) );
		}
		else if ( value is Kv3StringValue && (HasChoices( property ) || IsBoneMember( property )) )
		{
			attributes.Add( new EditorAttribute( "modeldoc.choice" ) );
			attributes.Add( new ModelDocChoicesAttribute( GetChoices( property ), true, IsBoneMember( property ) ) );
		}
		else if ( isNumber && property.Presets.Count > 0 )
		{
			attributes.Add( new EditorAttribute( "modeldoc.presets" ) );
			attributes.Add( new ModelDocPresetsAttribute( property.Presets ) );
		}

		if ( !string.IsNullOrWhiteSpace( property.HelpText ) )
			attributes.Add( new DescriptionAttribute( property.HelpText ) );

		return [.. attributes];
	}

	private static bool IsSameKind( Kv3Value value, Kv3Value choice ) => value switch
	{
		Kv3StringValue => choice is Kv3StringValue,
		Kv3IntValue or Kv3UIntValue => choice is Kv3IntValue,
		_ => false
	};

	private static string ChoiceText( Kv3Value value ) => value switch
	{
		Kv3IntValue integer => integer.Value.ToString( CultureInfo.InvariantCulture ),
		Kv3StringValue text => text.Value,
		_ => ""
	};

	private static bool IsTagMember( string name ) =>
		name is "tags" || name.EndsWith( "_tags", StringComparison.Ordinal );

	private static bool IsBoneMember( ModelDocProperty property ) =>
		ModelDocPropertyAdapter.GetSubtype( property.Attribute, property.Name ) == "MODELDOC_ATTRIBUTE_SUBTYPE_BONE_NAME" ||
		BoneMembers.Contains( property.Name );

	private bool HasChoices( ModelDocProperty property ) => GetChoices( property ).Length > 0;

	private static bool IsStreamMember( string name ) =>
		name is "stream_name" or "from_name" or "to_name";

	private string[] GetChoices( ModelDocProperty property )
	{
		if ( IsStreamMember( property.Name ) )
			return _presenter.SourceMeshStreams?.Invoke() ?? [];

		if ( property.Name == "game_class" )
			return GameDataClassNames();

		return [.. property.Presets.Select( x => x.Value )
			.Concat( property.SuggestedValues )
			.Where( x => !string.IsNullOrWhiteSpace( x ) )
			.Distinct( StringComparer.Ordinal )];
	}

	// Game data is only loaded inside the editor, so anything else just gets free text.
	private static string[] GameDataClassNames()
	{
		try
		{
			return [.. GameData.ModelDataClasses.Select( x => x.Name ).Where( x => !string.IsNullOrWhiteSpace( x ) ).Order( StringComparer.OrdinalIgnoreCase )];
		}
		catch ( Exception )
		{
			return [];
		}
	}

	private static bool IsCompiledResource( string extension ) =>
		AssetType.All.Any( x => string.Equals( x.FileExtension, extension, StringComparison.OrdinalIgnoreCase ) );

	private static Kv3Value Unwrap( Kv3Value value ) => ModelDocKv3Bridge.Unwrap( value );

	private static Kv3Value Rewrap( Kv3Value original, Kv3Value value ) => ModelDocKv3Bridge.Rewrap( original, value );

	private static object ToClr( Kv3Value value, string name ) => ModelDocKv3Bridge.ToClr( value, name );

	private static Kv3Value ToKv3( object value ) => ModelDocKv3Bridge.FromClr( value );
}
