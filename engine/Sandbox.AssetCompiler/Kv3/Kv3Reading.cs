using System.Globalization;

namespace Sandbox.AssetCompiler;

/// <summary>
/// Reading KV3 data someone may have written by hand: a member that's missing or of another type reads as its fallback, and
/// a number, a flag and text saying the same are taken for each other, as the engine takes them.
/// </summary>
public static class Kv3Reading
{
	/// <summary>A member's value, or null. The last one counts if it's there twice.</summary>
	public static Kv3Value Get( this Kv3Value value, string name ) =>
		value?.Untyped() is Kv3ObjectValue data ? data.Members.FindLast( x => x.Name == name )?.Value : null;

	public static bool Has( this Kv3Value value, string name ) => value.Get( name ) is not null;

	/// <summary>An array member's items, or none.</summary>
	public static IReadOnlyList<Kv3Value> GetArray( this Kv3Value value, string name ) => value.Get( name ).Items();

	public static IReadOnlyList<Kv3Value> Items( this Kv3Value value ) => value?.Untyped() is Kv3ArrayValue array ? array.Values : [];

	public static string GetString( this Kv3Value value, string name, string fallback = "" ) => value.Get( name ).AsString( fallback );

	public static float GetFloat( this Kv3Value value, string name, float fallback = 0 ) => (float)value.Get( name ).AsDouble( fallback );

	public static int GetInt( this Kv3Value value, string name, int fallback = 0 ) => (int)value.Get( name ).AsInteger( fallback );

	public static bool GetBool( this Kv3Value value, string name, bool fallback = false ) => value.Get( name ).AsBool( fallback );

	public static Vector2 GetVector2( this Kv3Value value, string name, Vector2 fallback = default ) => value.GetArray( name ) is { Count: >= 2 } v ? new( Number( v[0] ), Number( v[1] ) ) : fallback;

	public static Vector3 GetVector3( this Kv3Value value, string name, Vector3 fallback = default ) => value.Get( name ).AsVector3( fallback );

	public static Vector4 GetVector4( this Kv3Value value, string name, Vector4 fallback = default ) => value.GetArray( name ) is { Count: >= 4 } v ? new( Number( v[0] ), Number( v[1] ), Number( v[2] ), Number( v[3] ) ) : fallback;

	public static Angles GetAngles( this Kv3Value value, string name, Angles fallback = default ) => value.GetArray( name ) is { Count: >= 3 } v ? new( Number( v[0] ), Number( v[1] ), Number( v[2] ) ) : fallback;

	/// <summary>An enum member by its name, without the engine's prefix or by it.</summary>
	public static T GetEnum<T>( this Kv3Value value, string name, T fallback = default ) where T : struct, Enum =>
		Enum.TryParse<T>( value.GetString( name, null ), true, out var parsed ) ? parsed : fallback;

	static float Number( Kv3Value value ) => (float)value.AsDouble();

	public static Vector3 AsVector3( this Kv3Value value, Vector3 fallback = default ) => value.Items() is { Count: >= 3 } v ? new( Number( v[0] ), Number( v[1] ), Number( v[2] ) ) : fallback;

	public static string AsString( this Kv3Value value, string fallback = "" ) => value?.Untyped() switch
	{
		Kv3StringValue text => text.Value,
		Kv3BooleanValue flag => flag.Value ? "true" : "false",
		Kv3IntValue number => number.Value.ToString( CultureInfo.InvariantCulture ),
		Kv3UIntValue number => number.Value.ToString( CultureInfo.InvariantCulture ),
		Kv3DoubleValue number => number.Value.ToString( CultureInfo.InvariantCulture ),
		_ => fallback,
	};

	public static double AsDouble( this Kv3Value value, double fallback = 0 ) => value?.Untyped() switch
	{
		Kv3DoubleValue number => number.Value,
		Kv3IntValue number => number.Value,
		Kv3UIntValue number => number.Value,
		Kv3BooleanValue flag => flag.Value ? 1 : 0,
		Kv3StringValue text when double.TryParse( text.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed ) => parsed,
		_ => fallback,
	};

	public static long AsInteger( this Kv3Value value, long fallback = 0 ) => value?.Untyped() switch
	{
		Kv3IntValue number => number.Value,
		Kv3UIntValue number => unchecked((long)number.Value),
		var other => (long)other.AsDouble( fallback ),
	};

	public static bool AsBool( this Kv3Value value, bool fallback = false ) => value?.Untyped() switch
	{
		Kv3BooleanValue flag => flag.Value,
		Kv3StringValue text when bool.TryParse( text.Value, out var parsed ) => parsed,
		null => fallback,
		var other => other.AsDouble( fallback ? 1 : 0 ) != 0,
	};
}
