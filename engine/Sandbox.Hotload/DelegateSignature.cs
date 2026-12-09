using System;
using System.Reflection;

namespace Sandbox;

internal static class DelegateSignature
{
	// The runtime only matches T& types, so ref kinds and lifetime annotations must agree exactly.
	public static void Validate( Type delegateType, MethodInfo method )
	{
		if ( delegateType is null || method is null || !delegateType.IsSubclassOf( typeof( Delegate ) ) )
			return;

		var invoke = delegateType.GetMethod( "Invoke" );
		if ( invoke is null )
			return;

		var delegateParams = invoke.GetParameters();
		var methodParams = method.GetParameters();
		var thisCount = method.IsStatic ? 0 : 1;
		var skip = methodParams.Length + thisCount - delegateParams.Length;

		if ( skip is not (0 or 1) )
			throw new ArgumentException( $"Delegate {delegateType} does not match the parameters of {method.Name}" );

		var usesRefs = IsRefLike( invoke.ReturnType ) || IsRefLike( method.ReturnType );

		if ( GetRefKind( invoke.ReturnParameter ) != GetRefKind( method.ReturnParameter ) )
			throw new ArgumentException( $"Delegate {delegateType} return ref kind does not match {method.Name}" );

		for ( var i = 0; i < delegateParams.Length; i++ )
		{
			var delegateParam = delegateParams[i];
			var index = i + skip - thisCount;
			usesRefs |= IsRefLike( delegateParam.ParameterType );

			if ( index < 0 )
			{
				var thisByRef = method.DeclaringType.IsValueType;
				usesRefs |= thisByRef;

				if ( GetRefKind( delegateParam ) != (thisByRef, false, false, false, false, false, false) )
					throw new ArgumentException( $"Delegate {delegateType} instance parameter ref kind does not match {method.Name}" );

				continue;
			}

			var methodParam = methodParams[index];
			usesRefs |= IsRefLike( methodParam.ParameterType );

			if ( GetRefKind( delegateParam ) != GetRefKind( methodParam ) )
				throw new ArgumentException( $"Delegate {delegateType} parameter '{delegateParam.Name}' ref kind does not match {method.Name}" );
		}

		if ( usesRefs && GetRefSafetyRules( invoke.Module ) != GetRefSafetyRules( method.Module ) )
			throw new ArgumentException( $"Delegate {delegateType} was compiled with different ref safety rules than {method.Name}" );
	}

	private static bool IsRefLike( Type type ) => type.IsByRef || type.IsByRefLike;

	private static (bool ByRef, bool In, bool Out, bool ReadOnly, bool RequiresLocation, bool Scoped, bool Unscoped) GetRefKind( ParameterInfo parameter )
	{
		var byRef = parameter.ParameterType.IsByRef;
		bool readOnly = false, requiresLocation = false, scoped = false, unscoped = false;

		// A DynamicMethod has no metadata to carry these attributes
		var attributes = parameter.Member is System.Reflection.Emit.DynamicMethod ? Array.Empty<CustomAttributeData>() : parameter.CustomAttributes;
		foreach ( var attribute in attributes )
		{
			if ( !IsFramework( attribute ) )
				continue;

			switch ( attribute.AttributeType.FullName )
			{
				case "System.Runtime.CompilerServices.IsReadOnlyAttribute": readOnly = true; break;
				case "System.Runtime.CompilerServices.RequiresLocationAttribute": requiresLocation = true; break;
				case "System.Runtime.CompilerServices.ScopedRefAttribute": scoped = true; break;
				case "System.Diagnostics.CodeAnalysis.UnscopedRefAttribute": unscoped = true; break;
			}
		}

		return (byRef, byRef && parameter.IsIn, byRef && parameter.IsOut, readOnly, requiresLocation, scoped, unscoped);
	}

	// Game code can declare a type with the same name, so only the runtime's own attribute counts
	private static bool IsFramework( CustomAttributeData attribute ) => attribute.AttributeType.Assembly == typeof( object ).Assembly;

	private static int GetRefSafetyRules( Module module )
	{
		foreach ( var attribute in module.CustomAttributes )
		{
			if ( IsFramework( attribute ) && attribute.AttributeType.FullName == "System.Runtime.CompilerServices.RefSafetyRulesAttribute"
				&& attribute.ConstructorArguments.Count == 1
				&& attribute.ConstructorArguments[0].Value is int version )
			{
				return version;
			}
		}

		return 0;
	}
}
