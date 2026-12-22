using Sandbox;
using Sandbox.ModelDoc.Document;
using System.Collections.Generic;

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

	// Gizmos read these every frame. Cache only schema defaults, never the editable node values.
	private static readonly Dictionary<(string ClassName, string Member), Vector3?> s_vectorDefaults = new();

	public static bool TryVector( ModelDocNode node, string member, out Vector3 vector )
	{
		if ( !node.TryGetMember( member, out var value ) && node.Schema is not null )
		{
			var key = (node.ClassName, member);
			if ( !s_vectorDefaults.TryGetValue( key, out var cached ) )
			{
				cached = ModelDocPropertyAdapter.TryGetDisplayDefault( node, member, out var initial ) &&
					initial is Kv3ArrayValue { Values.Count: 3 } ? Vector( initial ) : null;
				s_vectorDefaults[key] = cached;
			}

			vector = cached.GetValueOrDefault();
			return cached.HasValue;
		}

		vector = Vector( value );
		return value is Kv3ArrayValue { Values.Count: >= 3 };
	}

	public static Vector3 Vector( ModelDocNode node, string member, Vector3 fallback = default ) =>
		node.TryGetMember( member, out var value ) ? Vector( value, fallback ) : fallback;

	public static string String( ModelDocNode node, string member ) =>
		node.TryGetMember( member, out var value ) && value is Kv3StringValue text ? text.Value : "";

	public static bool Bool( ModelDocNode node, string member ) =>
		node.TryGetMember( member, out var value ) && value is Kv3BooleanValue { Value: true };
}
