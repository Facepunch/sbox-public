using System.Reflection;
using System.Runtime.Loader;
using Sandbox.Internal;

namespace Sandbox;

public static partial class Json
{
	/// <summary>
	/// The method <c>T.JsonWrite</c> runs for <paramref name="type"/>: the implementation of <see cref="IJsonConvert.JsonWrite"/>
	/// in its interface map, which is a base class's when the type inherits it and the type's own when it implements the
	/// interface again.
	/// </summary>
	internal static MethodInfo JsonWriteImplementation( Type type )
	{
		var map = type.GetInterfaceMap( typeof( IJsonConvert ) );
		var index = Array.FindIndex( map.InterfaceMethods, method => method.Name == nameof( IJsonConvert.JsonWrite ) );
		return map.TargetMethods[index];
	}

	/// <summary>
	/// Whether the <c>JsonWrite</c> <paramref name="type"/> runs has to get a writer of its own rather than the serializer's: it can
	/// be package code, and the serializer won't take its cached writer out of reuse for it. The runtime does that before a
	/// converter gets the writer when the converter's type or a type argument of it, recursively, is from a sandboxed context:
	/// for the engine's converter of <paramref name="type"/>, when <paramref name="type"/> or one of its type arguments is. It
	/// doesn't look at <paramref name="type"/>'s base types, so a script class (in no sandboxed context) deriving from a package
	/// class would hand the package's <c>JsonWrite</c> the cached writer. False everywhere on a runtime without the sandbox hook,
	/// whose serializer withholds its writer from no converter.
	/// </summary>
	internal static bool JsonWriteNeedsOwnWriter( Type type ) =>
		JsonWriteImplementation( type ) is not { DeclaringType: { } declaring } || (MayRunSandboxedCode( declaring ) && !UsesSandboxedType( type ));

	/// <summary>
	/// Whether code of <paramref name="type"/>, its base types or their type arguments can come from a sandboxed context.
	/// </summary>
	static bool MayRunSandboxedCode( Type type )
	{
		for ( var current = type; current is not null; current = current.BaseType )
		{
			if ( UsesSandboxedType( current ) )
				return true;
		}

		return false;
	}

	/// <summary>
	/// System.Text.Json's rule (SandboxedCode.UsesSandboxedType): the type, its element type or a type argument, recursively, is
	/// defined in a sandboxed context. Base types aren't walked.
	/// </summary>
	static bool UsesSandboxedType( Type type )
	{
		if ( IsSandboxed( type.Assembly ) )
			return true;

		if ( type.HasElementType )
			return UsesSandboxedType( type.GetElementType() );

		return type.IsConstructedGenericType && type.GenericTypeArguments.Any( UsesSandboxedType );
	}

	static bool IsSandboxed( Assembly assembly )
	{
		if ( assembly == typeof( object ).Assembly || assembly == typeof( System.Text.Json.JsonSerializer ).Assembly )
			return false;

		var context = AssemblyLoadContext.GetLoadContext( assembly );
		if ( context is null )
			return true;

		return context != AssemblyLoadContext.Default && SandboxedLoadContext.Is( context );
	}
}
