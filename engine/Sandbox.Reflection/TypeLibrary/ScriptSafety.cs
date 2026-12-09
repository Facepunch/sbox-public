namespace Sandbox;

/// <summary>
/// Signature rules shared by scripting systems that call reflected members, such as Breen and action graphs.
/// Scripts can reuse argument temporaries, so nothing may hand a script a ref that outlives the call.
/// Scripts never see pointers.
/// </summary>
internal static class ScriptSafety
{
	/// <summary>
	/// Checks the return type and parameters without materializing the parameter list more than once.
	/// </summary>
	public static bool IsScriptSafe( MemberInfo member ) => member switch
	{
		MethodInfo method => IsSafeMethod( method ),
		ConstructorInfo constructor => !constructor.DeclaringType.IsByRefLike && HasSafeParameters( constructor.GetParameters() ),
		MethodBase method => HasSafeParameters( method.GetParameters() ),
		PropertyInfo property => IsSafeValue( property.PropertyType ) && HasSafeParameters( property.GetIndexParameters() ),
		FieldInfo field => IsSafeValue( field.FieldType ),
		_ => true
	};

	private static bool IsSafeMethod( MethodInfo method )
	{
		var result = method.ReturnType;
		if ( result.IsByRef || IsPointerLike( result ) )
		{
			return false;
		}

		// A borrowed result must be independent of the receiver and argument temporaries.
		// Accessors and callbacks cannot make that guarantee.
		if ( result.IsByRefLike && (method.IsSpecialName || (!method.IsStatic && method.DeclaringType.IsValueType)
			|| typeof( Delegate ).IsAssignableFrom( method.DeclaringType )) )
		{
			return false;
		}

		return HasSafeParameters( method.GetParameters(), result.IsByRefLike );
	}

	private static bool HasSafeParameters( ParameterInfo[] parameters, bool borrowedResult = false )
	{
		foreach ( var parameter in parameters )
		{
			var type = parameter.ParameterType;
			if ( IsPointerLike( type ) || IsRefStruct( type ) || (borrowedResult && (type.IsByRef || AllowsRefStruct( type ))) )
			{
				return false;
			}
		}

		return true;
	}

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

	private static bool IsSafeValue( Type type ) => !type.IsByRef && !type.IsByRefLike && !IsPointerLike( type );

	static bool IsRefStruct( Type type ) => (type.IsByRef ? type.GetElementType() : type).IsByRefLike;

	static bool AllowsRefStruct( Type type ) => type.IsGenericParameter
		&& type.GenericParameterAttributes.HasFlag( GenericParameterAttributes.AllowByRefLike );
}
