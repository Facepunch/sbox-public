namespace Sandbox;

/// <summary>
/// Signature rules shared by scripting systems that call reflected members, such as Breen and action graphs.
/// Scripts can reuse argument temporaries, so nothing may hand a script a ref that outlives the call.
/// Scripts never see pointers.
/// </summary>
internal static class ScriptSafety
{
	public static bool IsScriptSafe( MemberInfo member ) => !HasPointerInSignature( member ) && member switch
	{
		// A stack-only value returned by value cannot refer to a call temporary when the method takes no
		// by-reference or stack-only arguments and is not called on a value-type receiver. A generic
		// parameter that allows ref structs counts as stack-only: the result could hold the argument.
		// Property accessors stay excluded: a stack-only property usually exposes the receiver's own
		// storage. So do callbacks, whose target is unknown.
		MethodInfo method when IsRefStruct( method.ReturnType ) && !method.ReturnType.IsByRef
			=> !method.IsSpecialName && (method.IsStatic || !method.DeclaringType.IsValueType)
				&& !typeof( Delegate ).IsAssignableFrom( method.DeclaringType )
				&& method.GetParameters().All( p => !p.ParameterType.IsByRef && !IsRefStruct( p.ParameterType ) && !AllowsRefStruct( p.ParameterType ) ),
		// Constructing a stack-only type returns it, which could hold a by-reference argument.
		ConstructorInfo constructor when constructor.DeclaringType.IsByRefLike => false,
		MethodBase method => (method is not MethodInfo info || !IsRefLike( info.ReturnType ))
			&& method.GetParameters().All( p => !IsRefStruct( p.ParameterType ) ),
		PropertyInfo property => !IsRefLike( property.PropertyType )
			&& property.GetIndexParameters().All( p => !IsRefStruct( p.ParameterType ) ),
		FieldInfo field => !IsRefLike( field.FieldType ),
		_ => true
	};

	static bool HasPointerInSignature( MemberInfo member ) => member switch
	{
		MethodBase method => (method is MethodInfo info && IsPointerLike( info.ReturnType ))
			|| method.GetParameters().Any( p => IsPointerLike( p.ParameterType ) ),
		PropertyInfo property => IsPointerLike( property.PropertyType )
			|| property.GetIndexParameters().Any( p => IsPointerLike( p.ParameterType ) ),
		FieldInfo field => IsPointerLike( field.FieldType ),
		_ => false
	};

	/// <summary>
	/// Pointers and function pointers, including as array or by-reference element types.
	/// </summary>
	static bool IsPointerLike( Type type )
	{
		while ( type.HasElementType )
		{
			if ( type.IsPointer )
				return true;

			type = type.GetElementType();
		}

		return type.IsFunctionPointer;
	}

	static bool IsRefLike( Type type ) => type.IsByRef || IsRefStruct( type );

	static bool IsRefStruct( Type type ) => (type.IsByRef ? type.GetElementType() : type).IsByRefLike;

	static bool AllowsRefStruct( Type type ) => type.IsGenericParameter
		&& type.GenericParameterAttributes.HasFlag( GenericParameterAttributes.AllowByRefLike );
}
