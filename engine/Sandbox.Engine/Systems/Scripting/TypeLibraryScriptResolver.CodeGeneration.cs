using Breen;
using Sandbox.Internal;
using System.Buffers;
using System.Reflection;

namespace Sandbox;

internal sealed partial class TypeLibraryScriptResolver
{
	// Generated wrappers use these contracts without exposing unrelated helper APIs.
	private static readonly Type[] GeneratedTypes =
	[
		typeof( SyncAttribute ), typeof( Rpc.BroadcastAttribute ), typeof( Rpc.HostAttribute ), typeof( Rpc.OwnerAttribute ),
		typeof( WrappedMethod ), typeof( WrappedPropertyGet<> ), typeof( WrappedPropertySet<> ),
		typeof( ChangeCallback ), typeof( ConsoleSystem ), typeof( System.Buffers.ArrayPool<> ),
		typeof( SourceLocationAttribute ), typeof( DescriptionAttribute ), typeof( SkipHotloadAttribute ), typeof( Attribute ),
		typeof( IUpdateSubscriber ), typeof( IFixedUpdateSubscriber ), typeof( IPreRenderSubscriber )
	];

	private static readonly SearchValues<string> NetworkingSourceFragments = SearchValues.Create(
		GeneratedTypes.Where( IsNetworkingAttribute ).Select( GetNetworkingSourceFragment )
			.Concat( [@"\u", @"\U", "::"] ).ToArray(), StringComparison.Ordinal );

	private static string GetNetworkingSourceFragment( Type type )
	{
		if ( type.DeclaringType is { } owner )
		{
			return owner.Name;
		}

		const string suffix = nameof( Attribute );
		return type.Name.EndsWith( suffix, StringComparison.Ordinal ) ? type.Name[..^suffix.Length] : type.Name;
	}

	/// <summary>
	/// Rules out files with no possible networking attribute. Escapes, aliases and non-ASCII
	/// identifiers can change the name Roslyn sees, so those files still require a syntax check.
	/// </summary>
	internal static bool MayContainNetworkingAttribute( ReadOnlySpan<char> source ) =>
		source.Contains( '[' ) && (source.ContainsAny( NetworkingSourceFragments ) || source.ContainsAnyExceptInRange( '\0', '\x7f' ));

	internal static bool IsNetworkingAttribute( Type type ) => type == typeof( SyncAttribute )
		|| type == typeof( Rpc.BroadcastAttribute ) || type == typeof( Rpc.HostAttribute ) || type == typeof( Rpc.OwnerAttribute );

	internal static bool IsNetworkingAttributeName( string name ) => GeneratedTypes.Where( IsNetworkingAttribute )
		.Any( type => MatchesGeneratedType( type, name ) || MatchesGeneratedType( type, name + "Attribute" ) );

	private static bool MatchesGeneratedType( Type type, string name )
	{
		var normalized = name.Replace( "global::", "", StringComparison.Ordinal ).Replace( '+', '.' );
		var fullName = type.FullName.Replace( '+', '.' );
		return normalized == fullName || (!type.IsNested && normalized == type.Name)
			|| (type.Namespace == "Sandbox" && normalized == fullName["Sandbox.".Length..]);
	}

	private static Type ResolveGeneratedType( string name, ResolveFilter filter ) => GeneratedTypes.FirstOrDefault( type => filter.Matches( type ) && MatchesGeneratedType( type, name ) );

	/// <summary>
	/// Supplies generated wrapper payloads and metadata without exposing general reflection APIs.
	/// </summary>
	private static void GetGeneratedMembers( Type type, List<MemberInfo> members )
	{
		if ( type == typeof( Rpc ) )
		{
			members.AddRange( type.GetMethods( BindingFlags.Public | BindingFlags.Static ).Where( method => method.Name == "OnCallRpc" ) );
		}
		if ( type == typeof( ChangeCallback ) )
		{
			members.AddRange( type.GetMethods( BindingFlags.Public | BindingFlags.Static ).Where( method => method.Name == "OnPropertySet" ) );
		}
		if ( type == typeof( ConsoleSystem ) )
		{
			members.AddRange( type.GetMethods( BindingFlags.Public | BindingFlags.Static ).Where( method => method.Name is "OnWrappedGet" or "OnWrappedSet" ) );
		}

		// A script's ArrayPool<T>.Shared is the runtime's pool for sandboxed code, whose concrete type is private. Allow its
		// buffer operations, and nothing that reaches the pool trusted code rents from or makes pools (Create)
		if ( IsClosedArrayPool( type ) )
		{
			members.Add( GetSandboxedPoolProperty( type ) );
		}
		for ( var contract = type; contract is not null; contract = contract.BaseType )
		{
			if ( !contract.IsGenericType || contract.GetGenericTypeDefinition() != typeof( System.Buffers.ArrayPool<> ) ) continue;
			members.AddRange( contract.GetMethods( BindingFlags.Public | BindingFlags.Instance ).Where( method => method.Name is "Rent" or "Return" ) );
			break;
		}
		var definition = type.IsConstructedGenericType ? type.GetGenericTypeDefinition() : type;
		if ( !GeneratedTypes.Contains( definition ) ) return;
		members.AddRange( type.GetProperties( BindingFlags.Public | BindingFlags.Instance ).Where( property => property.DeclaringType != typeof( Attribute ) ) );
		members.AddRange( type.GetFields( BindingFlags.Public | BindingFlags.Instance ) );
		if ( typeof( Attribute ).IsAssignableFrom( type ) && type != typeof( Attribute ) )
		{
			members.AddRange( type.GetConstructors() );
		}
	}

	private static IEnumerable<MethodInfo> GetGeneratedBaseMethods( Type type ) => type.GetMethods( BindingFlags.NonPublic | BindingFlags.Instance )
		.Where( method => method.IsFamily && method.Name is "__sync_SetValue" or "__sync_GetValue" or "__rpc_Wrapper" )
		.Where( method => method.DeclaringType == typeof( Component ) || method.DeclaringType == typeof( GameObject ) || method.DeclaringType == typeof( GameObjectSystem ) );
}
