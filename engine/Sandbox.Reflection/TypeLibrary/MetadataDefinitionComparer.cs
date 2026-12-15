using System.Runtime.CompilerServices;

namespace Sandbox.Internal;

/// <summary>Identifies a declaration independently of the type through which it was reflected.</summary>
internal sealed class MetadataDefinitionComparer : IEqualityComparer<MemberInfo>
{
	internal static readonly MetadataDefinitionComparer Instance = new();

	public bool Equals( MemberInfo x, MemberInfo y ) => ReferenceEquals( x, y )
		|| x is not null && y is not null && x.HasSameMetadataDefinitionAs( y );

	public int GetHashCode( MemberInfo member )
	{
		// NativeAOT preserves member identity but doesn't expose ECMA metadata tokens. Names also
		// agree across constructed generic types; overload collisions are resolved by Equals.
		return RuntimeFeature.IsDynamicCodeSupported
			? HashCode.Combine( member.Module, member.MetadataToken )
			: HashCode.Combine( member.Module, member.Name, member.MemberType );
	}
}
