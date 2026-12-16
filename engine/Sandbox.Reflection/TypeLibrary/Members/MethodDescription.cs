using Sandbox.Internal;

namespace Sandbox;

/// <summary>
/// Describes a method. We use this class to wrap and return <see cref="MethodInfo">MethodInfo</see>'s that are safe to interact with.
///
/// Returned by <see cref="Internal.TypeLibrary"/> and <see cref="Sandbox.TypeDescription"/>.
/// </summary>
public sealed partial class MethodDescription : MemberDescription
{
	/// <summary>
	/// Returns true - because this is a method
	/// </summary>
	public override bool IsMethod => true;

	/// <inheritdoc cref="MethodBase.IsSpecialName"/>
	public bool IsSpecialName { get; private set; }

	/// <inheritdoc cref="MethodBase.IsVirtual"/>
	public bool IsVirtual { get; private set; }

	private MethodInfo methodInfo => MemberInfo as MethodInfo;

	/// <summary>
	/// Gets the return type of this method.
	/// </summary>
	public Type ReturnType => methodInfo?.ReturnType;

	/// <summary>
	/// Gets a list of parameters expected by this method
	/// </summary>
	public ref readonly ParameterInfo[] Parameters => ref parameters;

	ParameterInfo[] parameters;
	private string _returnTypeName;
	private string _parameterTypeNames;

	internal MethodInfo BaseDefinition { get; private set; }

	internal override bool IsInheritable => !IsStatic && methodInfo is { IsPrivate: false };

	internal static MethodDescription Create( MethodInfo i, TypeDescription td, MemberDescription previous, MethodDescription inherited )
	{
		MethodDescription o = previous as MethodDescription;

		o ??= new MethodDescription( td.library );
		o.TypeDescription = td;

		if ( inherited is not null ) o.InitFrom( i, inherited );
		else o.InitMethod( i );

		return o;
	}

	internal MethodDescription( TypeLibrary tl ) : base( tl )
	{
	}

	private void InitMethod( MethodInfo x )
	{
		IsStatic = x.IsStatic;
		IsPublic = x.IsPublic;
		IsFamily = x.IsFamily;
		IsVirtual = x.IsVirtual;
		IsSpecialName = x.IsSpecialName;
		OperatorKind = ClassifyOperator( x );
		parameters = x.GetParameters();
		BaseDefinition = x.IsVirtual ? x.GetBaseDefinition() : null;
		_returnTypeName = StripGenericArity( x.ReturnType.Name );
		_parameterTypeNames = FormatParameterTypeNames( parameters );

		base.Init( x );
	}

	private void InitFrom( MemberInfo member, MethodDescription inherited )
	{
		IsStatic = inherited.IsStatic;
		IsPublic = inherited.IsPublic;
		IsFamily = inherited.IsFamily;
		IsVirtual = inherited.IsVirtual;
		IsSpecialName = inherited.IsSpecialName;
		OperatorKind = inherited.OperatorKind;
		parameters = inherited.parameters;
		BaseDefinition = inherited.BaseDefinition;
		_returnTypeName = inherited._returnTypeName;
		_parameterTypeNames = inherited._parameterTypeNames;

		base.InitFrom( member, inherited );
	}

	internal override void Dispose()
	{
		base.Dispose();

		parameters = null;
		BaseDefinition = null;
	}

	private static string StripGenericArity( string name )
	{
		int arity = name.IndexOf( '`' );
		return arity >= 0 ? name[..arity] : name;
	}

	private static string FormatParameterTypeNames( ParameterInfo[] parameters )
	{
		if ( parameters.Length == 0 )
		{
			return string.Empty;
		}

		if ( parameters.Length == 1 )
		{
			return StripGenericArity( parameters[0].ParameterType.Name );
		}

		var names = new string[parameters.Length];
		for ( int i = 0; i < parameters.Length; i++ )
		{
			names[i] = StripGenericArity( parameters[i].ParameterType.Name );
		}

		return string.Join( ",", names );
	}

	/// <summary>
	/// Computes the wire identity before a script assembly has entered the type library.
	/// </summary>
	internal static int GetScriptIdentity( MethodInfo method ) => IdentityString( StripGenericArity( method.ReturnType.Name ),
		TypeDescription.NormalizeTypeFullName( method.DeclaringType.FullName ), method.Name, FormatParameterTypeNames( method.GetParameters() ) ).FastHash();

	private static string IdentityString( string result, string owner, string name, string parameters ) =>
		$"{result}.{owner}.{name}.{parameters}";

	private string GetIdentityHashString()
	{
		// Needs to keep in sync with Sandbox.Generator.CodeGen.GetUniqueMethodIdentityString()

		// TODO: this will have conflicts for generic types with different numbers of type params

		var declaringTypeName = TypeDescription?.NormalizedFullName;
		return IdentityString( _returnTypeName, declaringTypeName, Name, _parameterTypeNames );
	}

	/// <inheritdoc />
	protected override int GetIdentityHash()
	{
		return GetIdentityHashString().FastHash();
	}

	/// <summary>
	/// Invokes this method.
	/// </summary>
	/// <param name="targetObject">Should be null if this is static, otherwise should be the object this is a member of.</param>
	/// <param name="parameters">An array of parameters to pass. Should be the same length as Parameters</param>
	public object Invoke( object targetObject, object[] parameters = null )
	{
		var args = new object[Parameters.Length];

		for ( var i = 0; i < Parameters.Length; i++ )
		{
			args[i] = (parameters != null && i < parameters.Length)
				? parameters[i]
				: Parameters[i].HasDefaultValue
					? Parameters[i].DefaultValue
					: throw new ArgumentException( $"No value provided for parameter '{Parameters[i].Name}' and it has no default value." );
		}

		return methodInfo.Invoke( targetObject, args );
	}

	/// <summary>
	/// Invokes this method and returns a value.
	/// </summary>
	/// <param name="targetObject">Should be null if this is static, otherwise should be the object this is a member of.</param>
	/// <param name="parameters">An array of parameters to pass. Should be the same length as Parameters</param>
	public T InvokeWithReturn<T>( object targetObject, object[] parameters = null )
	{
		return (T)Invoke( targetObject, parameters );
	}

	/// <summary>
	/// Creates a delegate bound to this method.
	/// </summary>
	/// <typeparam name="T">Delegate type</typeparam>
	public T CreateDelegate<T>() where T : Delegate
	{
		DelegateSignature.Validate( typeof( T ), methodInfo );
		return methodInfo.CreateDelegate<T>();
	}

	/// <summary>
	/// Creates a delegate bound to this method.
	/// </summary>
	/// <typeparam name="T">Delegate type</typeparam>
	/// <param name="target">Value for the first parameter / target object</param>
	public T CreateDelegate<T>( object target ) where T : Delegate
	{
		DelegateSignature.Validate( typeof( T ), methodInfo );
		return methodInfo.CreateDelegate<T>( target );
	}

	/// <summary>
	/// Creates a delegate bound to this method.
	/// </summary>
	/// <param name="delegateType">Delegate type to create</param>
	public Delegate CreateDelegate( Type delegateType )
	{
		DelegateSignature.Validate( delegateType, methodInfo );
		return methodInfo.CreateDelegate( delegateType );
	}

	/// <summary>
	/// Creates a delegate bound to this method.
	/// </summary>
	/// <param name="delegateType">Delegate type to create</param>
	/// <param name="target">Value for the first parameter / target object</param>
	public Delegate CreateDelegate( Type delegateType, object target )
	{
		DelegateSignature.Validate( delegateType, methodInfo );
		return methodInfo.CreateDelegate( delegateType, target );
	}
}
