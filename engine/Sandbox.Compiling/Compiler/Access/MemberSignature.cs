using System.Linq;
using System.Reflection;
using System.Text;

namespace Sandbox;

// The SymbolSignature strings for reflected members, so code that binds through reflection meets the same rules
static class MemberSignature
{
	public static string Type( System.Type t ) => TypeName( t, false );

	static string TypeName( System.Type t, bool withArgs )
	{
		if ( t.IsArray )
			return TypeName( t.GetElementType(), withArgs ) + "[]";
		if ( t.IsPointer || t.IsByRef )
			return TypeName( t.GetElementType(), withArgs ) + (t.IsPointer ? "*" : "");
		if ( t.IsGenericParameter )
			return t.Name;
		if ( t.IsFunctionPointer )
			return t.ToString();

		return Named( t, withArgs );
	}

	static string Named( System.Type t, bool withArgs )
	{
		string full;
		if ( t.IsNested )
			full = Named( t.DeclaringType, false ) + "/" + t.Name;
		else if ( !string.IsNullOrEmpty( t.Namespace ) )
			full = t.Namespace + "." + t.Name;
		else
			full = t.Name;

		if ( withArgs && t.IsGenericType )
		{
			// Reflection repeats the outer type's arguments on a nested type, the signature lists only its own
			var args = t.GetGenericArguments();
			var outer = t.IsNested ? t.DeclaringType.GetGenericArguments().Length : 0;
			if ( args.Length > outer )
				full += "<" + string.Join( ",", args.Skip( outer ).Select( a => TypeName( a, true ) ) ) + ">";
		}

		return full;
	}

	public static string Method( MethodBase m )
	{
		m = Definition( m );

		var sb = new StringBuilder();
		sb.Append( Type( m.DeclaringType ) ).Append( '.' ).Append( m.Name );

		if ( m.IsGenericMethod )
			sb.Append( '<' ).Append( string.Join( ",", m.GetGenericArguments().Select( p => p.Name ) ) ).Append( '>' );

		var parameters = m.GetParameters();
		if ( parameters.Length > 0 )
			sb.Append( "( " ).Append( string.Join( ", ", parameters.Select( p => TypeName( p.ParameterType, true ) + (p.ParameterType.IsByRef ? "&" : "") ) ) ).Append( " )" );
		else
			sb.Append( "()" );

		return sb.ToString();
	}

	public static string Field( FieldInfo f ) => Type( f.DeclaringType ) + "." + f.Name;

	static MethodBase Definition( MethodBase m )
	{
		if ( m is MethodInfo { IsGenericMethod: true, IsGenericMethodDefinition: false } method )
			m = method.GetGenericMethodDefinition();

		if ( m.DeclaringType is { IsConstructedGenericType: true } declaring )
			m = (MethodBase)declaring.GetGenericTypeDefinition().GetMemberWithSameMetadataDefinitionAs( m );

		return m;
	}
}
