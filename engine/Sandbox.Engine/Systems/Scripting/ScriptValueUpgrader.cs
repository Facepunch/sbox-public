using Sandbox.Upgraders;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Sandbox;

// Breen keeps a value's type tag, its reference and its inline struct bytes in separate fields. Migrated one by one,
// a tag whose type is gone leaves a reference Breen reads as a type name, and a reloaded struct keeps bytes laid out
// for its old shape. Structs are migrated through a box, everything else is rebuilt from tag and reference or dropped.
[UpgraderGroup( typeof( RootUpgraderGroup ) )]
internal sealed class ScriptValueUpgrader : Hotload.InstanceUpgrader
{
	static readonly FieldInfo TagField = typeof( Breen.Value ).GetField( "type", BindingFlags.Instance | BindingFlags.NonPublic );
	static readonly FieldInfo ReferenceField = typeof( Breen.Value ).GetField( "reference", BindingFlags.Instance | BindingFlags.NonPublic );
	static readonly MethodInfo FromBoxMethod = typeof( ScriptValueUpgrader ).GetMethod( nameof( FromBox ), BindingFlags.Static | BindingFlags.NonPublic );

	[SkipHotload]
	static readonly ConditionalWeakTable<Type, Func<object, Breen.Value>> FromBoxAdapters = new();

	static readonly MethodInfo ContainsReferencesMethod = typeof( RuntimeHelpers ).GetMethod( nameof( RuntimeHelpers.IsReferenceOrContainsReferences ) );

	[SkipHotload]
	static readonly ConditionalWeakTable<Type, object> ContainsReferences = new();

	public override bool ShouldProcessType( Type type ) => type == typeof( Breen.Value );

	protected override bool OnTryCreateNewInstance( object oldInstance, out object newInstance )
	{
		newInstance = Migrate( (Breen.Value)oldInstance );
		return true;
	}

	protected override bool OnTryUpgradeInstance( object oldInstance, object newInstance, bool createdElsewhere )
	{
		// A static readonly box can't be replaced, only overwritten
		if ( createdElsewhere )
		{
			Unsafe.Unbox<Breen.Value>( newInstance ) = Migrate( (Breen.Value)oldInstance );
		}

		return true;
	}

	Breen.Value Migrate( Breen.Value old )
	{
		var oldTag = (Type)TagField.GetValue( old );
		var oldReference = ReferenceField.GetValue( old );

		// Without a tag the value is empty or a type name, and only a type survives as one
		if ( oldTag is null )
		{
			return GetNewInstance( oldReference ) is var name && name is null or Type ? Raw( null, name ) : default;
		}

		if ( GetNewInstance( oldTag ) is not Type tag || tag.IsValueType != oldTag.IsValueType )
		{
			return default;
		}

		if ( !tag.IsValueType )
		{
			var reference = GetNewInstance( oldReference );
			return reference is null || tag.IsInstanceOfType( reference ) ? Raw( tag, reference ) : default;
		}

		if ( tag.IsByRefLike || oldTag.IsByRefLike )
		{
			return default;
		}

		// An unchanged struct can still hold references to objects this hotload replaces
		if ( tag == oldTag && !(bool)ContainsReferences.GetValue( tag, static type => ContainsReferencesMethod.MakeGenericMethod( type ).Invoke( null, null ) ) )
		{
			return old;
		}

		var box = GetNewInstance( old.ToObject() );
		var underlying = Nullable.GetUnderlyingType( tag );
		if ( box is null ? underlying is null : box.GetType() != (underlying ?? tag) )
		{
			return default;
		}

		return FromBoxAdapters.GetValue( tag, static type => FromBoxMethod.MakeGenericMethod( type ).CreateDelegate<Func<object, Breen.Value>>() )( box );
	}

	static Breen.Value FromBox<T>( object box ) => Breen.Value.From( (T)box );

	static Breen.Value Raw( Type tag, object reference )
	{
		object value = default( Breen.Value );
		TagField.SetValue( value, tag );
		ReferenceField.SetValue( value, reference );
		return (Breen.Value)value;
	}
}
