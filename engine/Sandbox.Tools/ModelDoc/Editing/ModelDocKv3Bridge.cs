using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Sandbox.ModelDoc.Document;
using Sandbox.ModelDoc.Schema;

namespace Sandbox.ModelDoc.Editing;

/// <summary>Maps KV3 values onto the editor's SerializedObject model so nested structs and arrays inside a ModelDoc node can be edited with the normal control widgets.</summary>
public static class ModelDocKv3Bridge
{
	public static Kv3Value Unwrap( Kv3Value value ) => value is Kv3TypedValue typed ? typed.Value : value;

	public static Kv3Value Rewrap( Kv3Value original, Kv3Value value ) =>
		original is Kv3TypedValue typed ? new Kv3TypedValue( typed.TypeName, typed.Flags, value ) : value;

	private static bool IsAngles( string name ) =>
		!string.IsNullOrEmpty( name ) &&
		(name.Contains( "angle", StringComparison.OrdinalIgnoreCase ) ||
			name.Contains( "rotation", StringComparison.OrdinalIgnoreCase ));

	public static bool IsNumber( Kv3Value value ) => value is Kv3DoubleValue or Kv3IntValue or Kv3UIntValue;

	/// <summary>The CLR type a KV3 value is edited as, or null when it cannot be edited.</summary>
	public static Type GetPropertyType( Kv3Value value, string name )
	{
		return Unwrap( value ) switch
		{
			Kv3BooleanValue => typeof( bool ),
			Kv3IntValue or Kv3UIntValue => typeof( int ),
			Kv3DoubleValue => typeof( float ),
			Kv3StringValue => typeof( string ),
			Kv3ObjectValue => typeof( Kv3ObjectValue ),
			Kv3ArrayValue array => GetArrayType( array, name ),
			_ => null
		};
	}

	/// <summary>A float attribute stored as a whole number still gets a float control.</summary>
	public static Type GetPropertyType( Kv3Value value, string name, string dataType )
	{
		var type = GetPropertyType( value, name );
		return type == typeof( int ) && IsFloatType( dataType ) ? typeof( float ) : type;
	}

	private static bool IsFloatType( string dataType ) =>
		!string.IsNullOrEmpty( dataType ) &&
		(dataType.Contains( "float", StringComparison.OrdinalIgnoreCase ) || dataType.Contains( "double", StringComparison.OrdinalIgnoreCase ));

	private static bool IsVectorType( string dataType ) =>
		!string.IsNullOrEmpty( dataType ) &&
		(dataType.Contains( "Vector", StringComparison.Ordinal ) || dataType.Contains( "QAngle", StringComparison.Ordinal ) ||
			dataType.Contains( "DegreeEuler", StringComparison.Ordinal ));

	/// <summary>Keeps the original's KV3 kind where that loses nothing, so ints stay ints and unsigned stays unsigned.</summary>
	public static Kv3Value MatchKind( Kv3Value original, Kv3Value value )
	{
		switch (Unwrap( original ), value)
		{
			case (Kv3IntValue, Kv3DoubleValue number ) when IsWhole( number.Value ):
				return new Kv3IntValue( (long)number.Value );
			case (Kv3UIntValue, Kv3DoubleValue number ) when IsWhole( number.Value ) && number.Value >= 0:
				return new Kv3UIntValue( (ulong)number.Value );
			case (Kv3UIntValue, Kv3IntValue integer ) when integer.Value >= 0:
				return new Kv3UIntValue( (ulong)integer.Value );
			case (Kv3DoubleValue, Kv3IntValue integer ):
				return new Kv3DoubleValue( integer.Value );
			case (Kv3DoubleValue, Kv3UIntValue integer ):
				return new Kv3DoubleValue( integer.Value );
			case (Kv3ArrayValue before, Kv3ArrayValue after ) when before.Values.Count == after.Values.Count &&
				before.Values.Count > 0 && before.Values.All( x => x is Kv3IntValue ) &&
				after.Values.All( x => x is Kv3DoubleValue number && IsWhole( number.Value ) ):
				return new Kv3ArrayValue( after.Values.Select( x => (Kv3Value)new Kv3IntValue( (long)((Kv3DoubleValue)x).Value ) ) );
			default:
				return value;
		}
	}

	private static bool IsWhole( double value ) =>
		double.IsFinite( value ) && Math.Floor( value ) == value && Math.Abs( value ) < 9.0e15;

	/// <summary>Display only: covers vector and enum initializers that new nodes don't write.</summary>
	public static bool TryGetDisplayDefault( ModelDocAttributeSchema attribute, out Kv3Value value )
	{
		value = null;
		if ( attribute is null || attribute.Kind is ModelDocAttributeKind.InlineStruct )
			return false;

		var expression = attribute.DefaultExpression.Trim();
		if ( ModelDocEnumChoices.TryResolve( attribute, expression, out value ) )
			return true;

		if ( ModelDocValue.TryCreateDefault( attribute, out value ) )
		{
			value = AsDataType( attribute.DataType, value );
			return true;
		}

		if ( ModelDocValue.TryParseVectorExpression( expression, out var vector ) )
		{
			value = vector;
			return true;
		}

		return false;
	}

	private static Kv3Value AsDataType( string dataType, Kv3Value value )
	{
		if ( IsFloatType( dataType ) && value is Kv3IntValue integer )
			return new Kv3DoubleValue( integer.Value );

		if ( IsVectorType( dataType ) && value is Kv3ArrayValue array && array.Values.All( IsNumber ) )
			return new Kv3ArrayValue( array.Values.Select( x => (Kv3Value)new Kv3DoubleValue( ToFloat( x ) ) ) );

		return value;
	}

	private static Type GetArrayType( Kv3ArrayValue array, string name )
	{
		if ( array.Values.Count is 2 or 3 && array.Values.All( IsNumber ) )
		{
			if ( array.Values.Count == 2 )
				return typeof( Vector2 );

			return IsAngles( name ) ? typeof( Angles ) : typeof( Vector3 );
		}

		return typeof( Kv3Value[] );
	}

	public static object ToClr( Kv3Value value, string name )
	{
		switch ( Unwrap( value ) )
		{
			case Kv3BooleanValue boolean:
				return boolean.Value;
			case Kv3IntValue integer:
				return (int)integer.Value;
			case Kv3UIntValue unsigned:
				return (int)unsigned.Value;
			case Kv3DoubleValue number:
				return (float)number.Value;
			case Kv3StringValue text:
				return text.Value;
			case Kv3ArrayValue array when array.Values.Count == 2 && array.Values.All( IsNumber ):
				return new Vector2( ToFloat( array.Values[0] ), ToFloat( array.Values[1] ) );
			case Kv3ArrayValue array when array.Values.Count == 3 && array.Values.All( IsNumber ):
				{
					var vector = new Vector3( ToFloat( array.Values[0] ), ToFloat( array.Values[1] ), ToFloat( array.Values[2] ) );
					return IsAngles( name ) ? new Angles( vector.x, vector.y, vector.z ) : vector;
				}
			case Kv3ObjectValue obj:
				return obj;
			case Kv3ArrayValue array:
				return array;
			default:
				return null;
		}
	}

	public static Kv3Value FromClr( object value )
	{
		return value switch
		{
			bool boolean => new Kv3BooleanValue( boolean ),
			string text => new Kv3StringValue( text ),
			int integer => new Kv3IntValue( integer ),
			long integer => new Kv3IntValue( integer ),
			float number => new Kv3DoubleValue( number ),
			double number => new Kv3DoubleValue( number ),
			Vector2 vector => Numbers( vector.x, vector.y ),
			Vector3 vector => Numbers( vector.x, vector.y, vector.z ),
			Angles angles => Numbers( angles.pitch, angles.yaw, angles.roll ),
			Rotation rotation => Numbers( rotation.Angles().pitch, rotation.Angles().yaw, rotation.Angles().roll ),
			Kv3Value kv3 => kv3,
			_ => null
		};
	}

	/// <summary>Number entries write their text, so a numeric property reads it back as a number. Null when it isn't one yet.</summary>
	public static Kv3Value FromClr( object value, Type propertyType )
	{
		if ( value is string text )
		{
			if ( propertyType == typeof( float ) )
				return double.TryParse( text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number ) ? new Kv3DoubleValue( number ) : null;

			if ( propertyType == typeof( int ) )
				return long.TryParse( text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integer ) ? new Kv3IntValue( integer ) : null;
		}

		return FromClr( value );
	}


	private static readonly Dictionary<string, string> s_resourceMembers = new( StringComparer.OrdinalIgnoreCase )
	{
		["to"] = "vmat",
		["material"] = "vmat",
		["material_name"] = "vmat",
		["replacement_material"] = "vmat",
		["model"] = "vmdl",
		["model_name"] = "vmdl",
	};

	internal static IEnumerable<Attribute> GetMemberAttributes( string name, Kv3Value value, int siblingCount )
	{
		if ( siblingCount is > 0 and <= 3 )
			yield return new KeyPropertyAttribute();

		if ( Unwrap( value ) is Kv3StringValue && s_resourceMembers.TryGetValue( name ?? "", out var extension ) )
			yield return new ResourceTypeAttribute( extension );
	}

	internal static string GetDisplayName( string name )
	{
		if ( string.IsNullOrWhiteSpace( name ) )
			return "";

		if ( int.TryParse( name, out var index ) )
			return $"[{index}]";

		var words = name
			.Replace( '_', ' ' )
			.Split( ' ', StringSplitOptions.RemoveEmptyEntries )
			.Select( word => word.All( char.IsUpper ) ? word : char.ToUpperInvariant( word[0] ) + word[1..] );

		return string.Join( ' ', words );
	}

	private static Kv3ArrayValue Numbers( params float[] values ) =>
		new( values.Select( x => (Kv3Value)new Kv3DoubleValue( x ) ) );

	private static float ToFloat( Kv3Value value ) => value switch
	{
		Kv3DoubleValue number => (float)number.Value,
		Kv3IntValue integer => integer.Value,
		Kv3UIntValue unsigned => unsigned.Value,
		_ => 0
	};
}

/// <summary>What a caller knows about one member of a KV3 object: how to label, group, explain and gate it.</summary>
public sealed record ModelDocKv3MemberInfo( string Title, string Description, string Group,
	IReadOnlyList<Attribute> Attributes = null );

/// <summary>A member the object may have but doesn't yet; it is only written once edited.</summary>
public sealed record ModelDocKv3DeclaredMember( string Name, Kv3Value Default );

/// <summary>A KV3 object edited as a SerializedObject - one property per member.</summary>
public sealed class ModelDocKv3Object : SerializedObject
{
	private static readonly string[] s_hiddenMembers = ["_class", "children"];

	private readonly Kv3ObjectValue _value;
	private readonly Action _changed;
	private readonly Func<string, ModelDocKv3MemberInfo> _describe;
	private readonly IReadOnlyList<ModelDocKv3DeclaredMember> _declared;

	public override string TypeName => "Kv3Object";
	public override string TypeTitle => "Structured Data";
	public override IEnumerable<object> Targets => [_value];

	// describe is an optional source of friendly names and help text, so callers that know what the object
	// is can label it without this bridge knowing anything about them.
	public ModelDocKv3Object( Kv3ObjectValue value, Action changed, SerializedProperty parent = null,
		Func<string, ModelDocKv3MemberInfo> describe = null,
		IReadOnlyList<ModelDocKv3DeclaredMember> declared = null )
	{
		_value = value;
		_changed = changed;
		_describe = describe;
		_declared = declared;
		ParentProperty = parent;
		Rebuild();
	}

	private void Rebuild()
	{
		PropertyList = [];

		var members = _value.Members
			.ToArray()
			.Where( x => !s_hiddenMembers.Contains( x.Name ) )
			.Where( x => ModelDocKv3Bridge.GetPropertyType( x.Value, x.Name ) is not null )
			.ToArray();

		var order = 0;
		foreach ( var member in members )
		{
			var name = member.Name;

			PropertyList.Add( new ModelDocKv3Property(
				this,
				name,
				order++,
				() => _value.Find( name )?.Value,
				value =>
				{
					if ( _value.Find( name ) is { } target )
						target.Value = value;
				},
				_changed,
				members.Length,
				_describe?.Invoke( name ) ) );
		}

		if ( _declared is null )
			return;

		foreach ( var declared in _declared )
		{
			if ( members.Any( x => x.Name == declared.Name ) )
				continue;

			var name = declared.Name;

			PropertyList.Add( new ModelDocKv3Property(
				this,
				name,
				order++,
				() => _value.Find( name )?.Value ?? declared.Default,
				value =>
				{
					if ( _value.Find( name ) is { } target )
						target.Value = value;
					else
						_value.Members.Add( new Kv3Member( name, value ) );
				},
				_changed,
				members.Length,
				_describe?.Invoke( name ) ) );
		}
	}
}

/// <summary>A KV3 array edited as a SerializedCollection - add, remove and reorder entries.</summary>
public sealed class ModelDocKv3Array : SerializedCollection
{
	private readonly Kv3ArrayValue _value;
	private readonly Action _changed;
	private readonly string _name;

	public override string TypeName => "Kv3Array";
	public override string TypeTitle => "Entries";
	public override IEnumerable<object> Targets => [_value];

	public ModelDocKv3Array( Kv3ArrayValue value, string name, Action changed, SerializedProperty parent = null )
	{
		_value = value;
		_name = name;
		_changed = changed;

		SetTargetObject( value, parent );
		ValueType = value.Values.Count > 0
			? ModelDocKv3Bridge.GetPropertyType( value.Values[0], name ) ?? typeof( string )
			: typeof( string );

		Rebuild();
	}

	protected override void PrepareEnumerator()
	{
		if ( PropertyList is null || PropertyList.Count != _value.Values.Count )
			Rebuild();
	}

	private void Rebuild()
	{
		PropertyList = [];

		for ( var i = 0; i < _value.Values.Count; i++ )
		{
			var index = i;
			PropertyList.Add( new ModelDocKv3Property(
				this,
				index.ToString( CultureInfo.InvariantCulture ),
				index,
				() => index < _value.Values.Count ? _value.Values[index] : null,
				value =>
				{
					if ( index < _value.Values.Count )
						_value.Values[index] = value;
				},
				_changed ) );
		}
	}

	public override bool Add( object value )
	{
		NotePreChange();

		var entry = ModelDocKv3Bridge.FromClr( value )
			?? (_value.Values.Count > 0 ? _value.Values[^1].Clone() : new Kv3StringValue( "" ));

		_value.Values.Add( entry );
		Rebuild();
		OnEntryAdded?.Invoke();
		_changed?.Invoke();
		NoteChanged( null );
		return true;
	}

	public override bool Add( object key, object value )
	{
		if ( key is not int index )
			return Add( value );

		NotePreChange();

		var entry = ModelDocKv3Bridge.FromClr( value )
			?? (_value.Values.Count > 0 ? _value.Values[Math.Clamp( index - 1, 0, _value.Values.Count - 1 )].Clone() : new Kv3StringValue( "" ));

		_value.Values.Insert( Math.Clamp( index, 0, _value.Values.Count ), entry );
		Rebuild();
		OnEntryAdded?.Invoke();
		_changed?.Invoke();
		NoteChanged( null );
		return true;
	}

	public override bool RemoveAt( object index )
	{
		var i = Convert.ToInt32( index, CultureInfo.InvariantCulture );
		if ( i < 0 || i >= _value.Values.Count )
			return false;

		NotePreChange();
		_value.Values.RemoveAt( i );
		Rebuild();
		OnEntryRemoved?.Invoke();
		_changed?.Invoke();
		NoteChanged( null );
		return true;
	}

	public override bool Remove( SerializedProperty property )
	{
		var index = PropertyList?.IndexOf( property ) ?? -1;
		return index >= 0 && RemoveAt( index );
	}
}

/// <summary>One KV3 value inside an object or array, edited through the normal control widgets.</summary>
public sealed class ModelDocKv3Property : SerializedProperty
{
	private readonly SerializedObject _parent;
	private readonly Func<Kv3Value> _get;
	private readonly Action<Kv3Value> _set;
	private readonly Action _changed;
	private readonly int _siblingCount;
	private readonly ModelDocKv3MemberInfo _info;

	public override SerializedObject Parent => _parent;
	public override bool IsProperty => true;
	public override string Name { get; }
	public override string DisplayName { get; }
	public override string Description => _info?.Description ?? "";

	// Game data keys come through dotted, like dmg.explosive, so the prefix makes a natural group.
	public override string GroupName => _info?.Group is { Length: > 0 } group
		? group
		: Name.IndexOf( '.' ) is var dot && dot > 0 ? Name[..dot] : null;
	public override int Order { get; }
	public override bool IsEditable => true;
	public override Type PropertyType => ModelDocKv3Bridge.GetPropertyType( _get() ?? Kv3NullValue.Instance, Name );

	public ModelDocKv3Property(
		SerializedObject parent,
		string name,
		int order,
		Func<Kv3Value> get,
		Action<Kv3Value> set,
		Action changed,
		int siblingCount = 0,
		ModelDocKv3MemberInfo info = null )
	{
		_parent = parent;
		_get = get;
		_set = set;
		_changed = changed;
		_siblingCount = siblingCount;
		_info = info;
		Name = name;
		var dot = name?.IndexOf( '.' ) ?? -1;
		DisplayName = info?.Title is { Length: > 0 } title
			? title
			: ModelDocKv3Bridge.GetDisplayName( dot > 0 ? name[(dot + 1)..] : name );
		Order = order;
	}

	public override IEnumerable<Attribute> GetAttributes() =>
		_info?.Attributes is { Count: > 0 } extra
			? ModelDocKv3Bridge.GetMemberAttributes( Name, _get(), _siblingCount ).Concat( extra )
			: ModelDocKv3Bridge.GetMemberAttributes( Name, _get(), _siblingCount );

	public override T GetValue<T>( T defaultValue = default )
	{
		if ( _get() is not { } value )
			return defaultValue;

		var clr = ModelDocKv3Bridge.ToClr( value, Name );
		if ( clr is null )
			return defaultValue;

		if ( clr is T typed )
			return typed;

		try
		{
			return (T)Convert.ChangeType( clr, typeof( T ), CultureInfo.InvariantCulture );
		}
		catch ( Exception )
		{
			return defaultValue;
		}
	}

	public override void SetValue<T>( T value )
	{
		if ( ModelDocKv3Bridge.FromClr( value, PropertyType ) is not { } kv3 )
			return;

		var original = _get();
		_set( original is null ? kv3 : ModelDocKv3Bridge.Rewrap( original, ModelDocKv3Bridge.MatchKind( original, kv3 ) ) );
		_changed?.Invoke();
		Parent?.NoteChanged( this );
	}

	public override bool TryGetAsObject( out SerializedObject obj )
	{
		obj = null;

		if ( ModelDocKv3Bridge.Unwrap( _get() ) is not { } value )
			return false;

		switch ( value )
		{
			case Kv3ObjectValue nested:
				obj = new ModelDocKv3Object( nested, _changed, this );
				return true;

			case Kv3ArrayValue array when PropertyType == typeof( Kv3Value[] ):
				obj = new ModelDocKv3Array( array, Name, _changed, this );
				return true;

			default:
				return ModelDocSerializedValue.TryGetStructObject( this, out obj );
		}
	}
}

/// <summary>Shared helper so both the node-level and nested KV3 properties expose vectors and angles as editable sub-objects, which is what the vector control widgets require.</summary>
public static class ModelDocSerializedValue
{
	public static bool TryGetStructObject( SerializedProperty property, out SerializedObject obj )
	{
		obj = null;

		var type = property.PropertyType;
		if ( type is null || !type.IsValueType || type.IsPrimitive )
			return false;

		var library = Sandbox.Internal.GlobalToolsNamespace.EditorTypeLibrary;
		var typeDescription = library?.GetType( type );
		if ( typeDescription is null )
			return false;

		obj = library.GetSerializedObject(
			() => property.GetValue<object>(),
			typeDescription,
			property );

		return obj is not null;
	}
}

/// <summary>One value of a native enum attribute: its C++ name, the label native shows, and the KV3 value it saves as.</summary>
public sealed record ModelDocEnumChoice( string Constant, string Label, Kv3Value Value );

/// <summary>Mirrors the KV3TRANSFER_ENUM_HELPERS tables in src/public/modeldoc_lib.</summary>
public static class ModelDocEnumChoices
{
	// Keyed by the native choice function, or by member for the LOD settings native edits in its own panel.
	private static readonly Dictionary<string, ModelDocEnumChoice[]> s_choices = new( StringComparer.Ordinal )
	{
		["&GetUpTypeChoices"] = Integers(
			("UP_TYPE_OBJECT_ROTATION", "Object Rotation"),
			("UP_TYPE_VECTOR", "Vector"),
			("UP_TYPE_OBJECT", "Object"),
			("UP_TYPE_PARENT_ROTATION", "Parent Rotation") ),
		["&GetSlaveChannelChoices"] = Integers(
			("CONSTRAINT_TX", "Translate X"),
			("CONSTRAINT_TY", "Translate Y"),
			("CONSTRAINT_TZ", "Translate Z"),
			("CONSTRAINT_RX", "Rotate X"),
			("CONSTRAINT_RY", "Rotate Y"),
			("CONSTRAINT_RZ", "Rotate Z") ),
		["&GetAxisTypeChoices"] = Integers(
			("AXIS_X", "X (Forward)"),
			("AXIS_Y", "Y (Left)"),
			("AXIS_Z", "Z (Up)") ),
		["&GetRbfTypeChoices"] = Integers(
			("RBF_MULTI_QUADRATIC", "Multi Quadratic"),
			("RBF_INVERSE_MULTI_QUADRATIC", "Inverse Multi Quadratic"),
			("RBF_GAUSSIAN", "Gaussian"),
			("RBF_LINEAR", "Linear"),
			("RBF_CUBIC", "Cubic"),
			("RBF_QUINTIC", "Quintic"),
			("RBF_THIN_PLATE", "Thin Plate") ),
		["&GetFalloffChoices"] = Strings(
			("FALLOFF_NORMAL", "normal", "Normal"),
			("FALLOFF_DELAYED", "delayed", "Delayed"),
			("FALLOFF_AGGRESSIVE", "aggressive", "Aggressive") ),
		["&GetHullModeChoices"] = Strings(
			("HULL_MODE_SINGLE_HULL", "SingleHull", "Single Hull"),
			("HULL_MODE_HULL_PER_MESH", "HullPerMesh", "Hull Per Mesh"),
			("HULL_MODE_HULL_PER_ELEMENT", "HullPerElement", "Hull Per Element") ),
		["&GetImportModeChoices"] = Strings(
			("IMPORT_MODE_SINGLE_HULL", "SingleHull", "Single Hull"),
			("IMPORT_MODE_HULL_PER_MESH", "HullPerMesh", "Hull Per Mesh"),
			("IMPORT_MODE_HULL_PER_ELEMENT", "HullPerElement", "Hull Per Element") ),
		["&GetOptAlgoChoices"] = Strings(
			("HULL_SIMPLIFICATION_ALGORITHM_QEM", "QEM", "Quadric Error Metric"),
			("HULL_SIMPLIFICATION_ALGORITHM_IVR", "IVR", "Incremental Vertex Reduction"),
			("HULL_SIMPLIFICATION_ALGORITHM_EXACT", "Exact", "Exact Hull"),
			("HULL_SIMPLIFICATION_ALGORITHM_IFR", "IFR", "Incremental Face Reduction") ),
		["&GetAlignOriginTypeChoices"] = Strings(
			("ALIGN_ORIGIN_NONE", "None", "None"),
			("ALIGN_ORIGIN_BOUNDS_MIN", "BoundsMin", "Bounds Min"),
			("ALIGN_ORIGIN_BOUNDS_CENTER", "BoundsCenter", "Bounds Center"),
			("ALIGN_ORIGIN_BOUNDS_MAX", "BoundsMax", "Bounds Max") ),
		["&GetPhysicsHintChoices"] = Strings(
			("PHYSICS_HINT_NONE", "None", "None"),
			("PHYSICS_HINT_HULL", "Hull", "Hull"),
			("PHYSICS_HINT_MESH", "Mesh", "Mesh"),
			("PHYSICS_HINT_ALL", "All", "All") ),
		["&GetPlacementModeChoices"] = Strings(
			("PLACEMENT_MODE_DEFAULT", "default", "Default"),
			("PLACEMENT_MODE_BONE", "bone", "Place On Bone"),
			("PLACEMENT_MODE_ATTACHMENT", "attachment", "Place On Attachment") ),
		["&GetBoneCullTypeChoices"] = Strings(
			("BONE_CULL_AGGRESSIVE", "Aggressive", "Aggressive"),
			("BONE_CULL_LEAF_ONLY", "Leaf Only", "Leaf Only"),
			("BONE_CULL_NONE", "None", "None") ),
		["auto_simplify_mode"] = Integers(
			("LOD_AUTO_SIMPLIFY_OFF", "Manual"),
			("LOD_AUTO_SIMPLIFY_FROM_PREVIOUS", "Auto (From Previous LOD)"),
			("LOD_AUTO_SIMPLIFY_FROM_MESH_LIST", "Auto (Mesh List)") ),
		["auto_regularize"] = Integers(
			("", "Off"),
			("", "Light"),
			("", "Full") ),
	};

	/// <summary>The labelled values for an attribute, or empty when it isn't a known enum.</summary>
	public static IReadOnlyList<ModelDocEnumChoice> Get( ModelDocAttributeSchema attribute )
	{
		if ( attribute is null )
			return [];

		foreach ( var choice in attribute.Choices )
		{
			if ( s_choices.TryGetValue( choice, out var values ) )
				return values;
		}

		return s_choices.GetValueOrDefault( attribute.SerializedName ) ?? [];
	}

	/// <summary>Resolves an enum constant default, like CModelDocImportFilter::ALIGN_ORIGIN_NONE, to the value it saves as.</summary>
	public static bool TryResolve( ModelDocAttributeSchema attribute, string expression, out Kv3Value value )
	{
		value = null;
		if ( string.IsNullOrWhiteSpace( expression ) )
			return false;

		var separator = expression.LastIndexOf( "::", StringComparison.Ordinal );
		var constant = separator >= 0 ? expression[(separator + 2)..].Trim() : expression.Trim();

		var choice = Get( attribute ).FirstOrDefault( x => x.Constant.Length > 0 && x.Constant == constant );
		if ( choice is null )
			return false;

		value = choice.Value.Clone();
		return true;
	}

	private static ModelDocEnumChoice[] Integers( params (string Constant, string Label)[] values ) =>
		[.. values.Select( ( x, i ) => new ModelDocEnumChoice( x.Constant, x.Label, new Kv3IntValue( i ) ) )];

	private static ModelDocEnumChoice[] Strings( params (string Constant, string Saved, string Label)[] values ) =>
		[.. values.Select( x => new ModelDocEnumChoice( x.Constant, x.Label, new Kv3StringValue( x.Saved ) ) )];
}
