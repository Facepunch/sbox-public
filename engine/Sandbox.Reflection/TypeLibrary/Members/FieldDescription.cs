using Sandbox.Internal;

namespace Sandbox;

/// <summary>
/// Describes a field. We use this class to wrap and return <see cref="FieldInfo">FieldInfo</see>'s that are safe to interact with.
///
/// Returned by <see cref="Internal.TypeLibrary"/> and <see cref="Sandbox.TypeDescription"/>.
/// </summary>
public sealed class FieldDescription : MemberDescription
{
	public override bool IsField => true;

	/// <inheritdoc cref="System.Reflection.FieldInfo.IsInitOnly"/>
	public bool IsInitOnly { get; private set; }

	internal FieldInfo FieldInfo => MemberInfo as FieldInfo;

	/// <summary>
	/// Whether this stores an event that derived types inherit. The field itself is always private.
	/// </summary>
	internal bool IsInheritableEvent { get; private set; }

	internal override bool IsInheritable => !IsStatic && (IsInheritableEvent || FieldInfo is { IsPrivate: false });

	internal static FieldDescription Create( FieldInfo i, TypeDescription td, MemberDescription previous, FieldDescription inherited )
	{
		FieldDescription o = previous as FieldDescription;

		o ??= new FieldDescription( td.library );
		o.TypeDescription = td;

		if ( inherited is not null ) o.InitFrom( i, inherited );
		else o.InitField( i );

		return o;
	}

	static Logger log = new Logger( "FieldDescription" );

	internal FieldDescription( TypeLibrary tl ) : base( tl )
	{

	}

	private void InitField( FieldInfo x )
	{
		base.Init( x );

		FieldType = x.FieldType;
		IsStatic = x.IsStatic;
		IsInitOnly = x.IsInitOnly;
		IsPublic = x.IsPublic;
		IsFamily = x.IsFamily;
		IsInheritableEvent = false;

		if ( x.GetEventInfo() is { } eventInfo )
		{
			IsInheritableEvent = eventInfo.AddMethod is { IsPrivate: false };
			CaptureAttributes( eventInfo );
			displayInfo = DisplayInfo.ForMember( x, false, Attributes );
		}
	}

	private void InitFrom( MemberInfo member, FieldDescription inherited )
	{
		base.InitFrom( member, inherited );

		FieldType = inherited.FieldType;
		IsStatic = inherited.IsStatic;
		IsInitOnly = inherited.IsInitOnly;
		IsPublic = inherited.IsPublic;
		IsFamily = inherited.IsFamily;
		IsInheritableEvent = inherited.IsInheritableEvent;
	}

	/// <summary>
	/// Property type.
	/// </summary>
	public Type FieldType { get; internal set; }

	/// <summary>
	/// Get the value of this property on given object.
	/// </summary>
	public object GetValue( object obj )
	{
		return FieldInfo.GetValue( IsStatic ? null : obj );
	}

	/// <summary>
	/// Set the value of this property on given object.
	/// </summary>
	public void SetValue( object obj, object value )
	{
		if ( (IsStatic || IsInitOnly) && !IsDeclaredInDynamicAssembly )
		{
			log.Warning( $"Can't set field {TypeDescription.FullName}.{Name}, it's static or readonly on an engine type" );
			return;
		}

		if ( FieldInfo.FieldType.IsEnum && value is not null && value.GetType() != FieldInfo.FieldType )
		{
			value = Enum.ToObject( FieldInfo.FieldType, value );
		}

		// correct type
		if ( value == null || value.GetType().IsAssignableTo( FieldInfo.FieldType ) )
		{
			FieldInfo.SetValue( obj, value );
			return;
		}

		if ( value is IConvertible )
		{
			var changedValue = Convert.ChangeType( value, FieldInfo.FieldType );
			if ( changedValue is not null )
			{
				FieldInfo.SetValue( obj, changedValue );
			}
		}
	}
}
