using Sandbox.ModelDoc.Document;

namespace Editor.ModelDoc;

internal static class ModelDocKv3Read
{
	public static float Number( Kv3Value value, float fallback = 0 ) => value switch
	{
		Kv3DoubleValue number => (float)number.Value,
		Kv3IntValue integer => integer.Value,
		Kv3UIntValue unsigned => unsigned.Value,
		_ => fallback
	};

	public static float Number( ModelDocNode node, string member, float fallback = 0 ) =>
		node.TryGetMember( member, out var value ) ? Number( value, fallback ) : fallback;

	public static Vector3 Vector( Kv3Value value, Vector3 fallback = default ) => value is Kv3ArrayValue { Values.Count: >= 3 } array
		? new Vector3( Number( array.Values[0], fallback.x ), Number( array.Values[1], fallback.y ), Number( array.Values[2], fallback.z ) )
		: fallback;

	public static Vector3 Vector( ModelDocNode node, string member, Vector3 fallback = default ) =>
		node.TryGetMember( member, out var value ) ? Vector( value, fallback ) : fallback;

	public static string String( ModelDocNode node, string member ) =>
		node.TryGetMember( member, out var value ) && value is Kv3StringValue text ? text.Value : "";

	public static bool Bool( ModelDocNode node, string member ) =>
		node.TryGetMember( member, out var value ) && value is Kv3BooleanValue { Value: true };
}
