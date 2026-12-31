namespace Sandbox.AssetCompiler;

/// <summary>What a KV3 file's data is: the id its header names, which readers upgrade old data by.</summary>
public static class Kv3Format
{
	public static readonly Guid Generic = new( "7412167c-06e9-4698-aff2-e63eb59037e7" );

	/// <summary>A string naming a resource, which the resource that holds it references.</summary>
	public static Kv3Value Resource( string name ) => new Kv3TypedValue( "resource", name ?? "" );

	public static Kv3Value Vector( Vector2 value ) => new Kv3ArrayValue( [value.x, value.y] );

	public static Kv3Value Vector( Vector3 value ) => new Kv3ArrayValue( [value.x, value.y, value.z] );

	public static Kv3Value Vector( Vector4 value ) => new Kv3ArrayValue( [value.x, value.y, value.z, value.w] );

	public static Kv3Value Quaternion( Rotation value ) => new Kv3ArrayValue( [value.x, value.y, value.z, value.w] );

	/// <summary>An array of anything a value can be made from.</summary>
	public static Kv3Value List<T>( IEnumerable<T> items, Func<T, Kv3Value> convert ) => new Kv3ArrayValue( [.. items.Select( convert )] );

	/// <summary>The value without the type and flags around it.</summary>
	public static Kv3Value Untyped( this Kv3Value value )
	{
		while ( value is Kv3TypedValue typed ) value = typed.Value;
		return value;
	}

	/// <summary>Every resource named in the data, in order.</summary>
	public static IEnumerable<string> References( Kv3Value value )
	{
		switch ( value )
		{
			case Kv3TypedValue typed when IsResource( typed ) && typed.Untyped() is Kv3StringValue name:
				yield return name.Value;
				break;
			case Kv3TypedValue typed:
				foreach ( var found in References( typed.Value ) ) yield return found;
				break;
			case Kv3ArrayValue array:
				foreach ( var found in array.Values.SelectMany( References ) ) yield return found;
				break;
			case Kv3ObjectValue obj:
				foreach ( var found in obj.Members.SelectMany( x => References( x.Value ) ) ) yield return found;
				break;
		}
	}

	internal static bool IsResource( Kv3TypedValue typed ) =>
		IsResource( typed.TypeName ) || typed.Flags.Exists( IsResource ) || (typed.Value is Kv3TypedValue inner && IsResource( inner ));

	static bool IsResource( string tag ) => tag.Equals( "resource", StringComparison.OrdinalIgnoreCase );
}
