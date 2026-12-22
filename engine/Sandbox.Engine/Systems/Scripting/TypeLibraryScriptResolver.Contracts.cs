using Breen;
using Sandbox.Internal;
using System.Buffers;
using System.Reflection;

namespace Sandbox;

internal sealed partial class TypeLibraryScriptResolver
{
	// The script resolver exposes only these additional host contracts.
	// SourceLocationAttribute belongs to the compiler. Scripts cannot supply their own declaration locations.
	internal static readonly Type[] NetworkingAttributes =
	[
		typeof( SyncAttribute ), typeof( Rpc.BroadcastAttribute ), typeof( Rpc.HostAttribute ), typeof( Rpc.OwnerAttribute )
	];

	private static readonly Type[] ContractTypes =
	[
		.. NetworkingAttributes,
		typeof( ArrayPool<> ),
		typeof( DescriptionAttribute ), typeof( SkipHotloadAttribute ), typeof( Attribute ),
		typeof( IUpdateSubscriber ), typeof( IFixedUpdateSubscriber ), typeof( IPreRenderSubscriber )
	];

	private static readonly SearchValues<string> NetworkingSourceFragments = SearchValues.Create(
		NetworkingAttributes.Select( GetNetworkingSourceFragment )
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
	/// identifiers can change a resolved attribute name, so those files still require a syntax check.
	/// </summary>
	internal static bool MayContainNetworkingAttribute( ReadOnlySpan<char> source ) =>
		source.Contains( '[' ) && (source.ContainsAny( NetworkingSourceFragments ) || source.ContainsAnyExceptInRange( '\0', '\x7f' ));

	internal static bool IsNetworkingAttribute( Type type ) => NetworkingAttributes.Contains( type );

	/// <summary>
	/// Resolve only explicit host contracts before consulting the game's type catalog.
	/// </summary>
	private static Type ResolveContractType( string name, ResolveFilter filter )
	{
		var normalized = name.Replace( "global::", "", StringComparison.Ordinal ).Replace( '+', '.' );
		foreach ( var type in ContractTypes )
		{
			if ( !filter.Matches( type ) )
			{
				continue;
			}

			var fullName = type.FullName.Replace( '+', '.' );
			if ( normalized == fullName || (!type.IsNested && normalized == type.Name)
				|| (type.Namespace == "Sandbox" && normalized == fullName["Sandbox.".Length..]) )
			{
				return type;
			}
		}

		return null;
	}

	/// <summary>
	/// Exposes the supported members of host contracts without exposing general reflection APIs.
	/// </summary>
	private static void GetContractMembers( Type type, List<MemberInfo> members )
	{
		// A script's ArrayPool<T>.Shared is the runtime's pool for sandboxed code, whose concrete type is private. Allow its
		// buffer operations, and nothing that reaches the pool trusted code rents from or makes pools (Create)
		if ( IsClosedArrayPool( type ) )
		{
			members.Add( GetSandboxedPoolProperty( type ) );
		}
		for ( var contract = type; contract is not null; contract = contract.BaseType )
		{
			if ( !contract.IsGenericType || contract.GetGenericTypeDefinition() != typeof( ArrayPool<> ) )
			{
				continue;
			}

			members.AddRange( contract.GetMethods( BindingFlags.Public | BindingFlags.Instance ).Where( method => method.Name is "Rent" or "Return" ) );
			break;
		}
		var definition = type.IsConstructedGenericType ? type.GetGenericTypeDefinition() : type;
		if ( !ContractTypes.Contains( definition ) )
		{
			return;
		}

		members.AddRange( type.GetProperties( BindingFlags.Public | BindingFlags.Instance ).Where( property => property.DeclaringType != typeof( Attribute ) ) );
		members.AddRange( type.GetFields( BindingFlags.Public | BindingFlags.Instance ) );
		if ( typeof( Attribute ).IsAssignableFrom( type ) && type != typeof( Attribute ) )
		{
			members.AddRange( type.GetConstructors() );
		}
	}
}
