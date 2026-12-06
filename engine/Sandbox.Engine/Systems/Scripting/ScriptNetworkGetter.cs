namespace Sandbox;

/// <summary>
/// Reconstructs generated getter metadata on the CLR stack at the networking boundary.
/// </summary>
internal static class ScriptNetworkGetter
{
	internal static WrappedPropertyGet<T> Create<T>( T value, object owner, bool isStatic, string typeName,
		string propertyName, int memberIdent, Attribute[] attributes )
	{
		return new WrappedPropertyGet<T>
		{
			Value = value,
			Object = owner,
			IsStatic = isStatic,
			TypeName = typeName,
			PropertyName = propertyName,
			MemberIdent = memberIdent,
			Attributes = attributes
		};
	}
}
