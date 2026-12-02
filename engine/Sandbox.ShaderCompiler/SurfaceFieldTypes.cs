using System.Globalization;

namespace Sandbox.ShaderCompiler;

/// <summary>
/// The C# type and value literals of a material field's value, by its kind as a surface's description names it
/// (<c>float</c>, <c>int</c>, <c>uint</c>, <c>bool</c>) and its components: one mapping for the engine's typed classes
/// (<c>MaterialClassWriter</c>) and game code's (Sandbox.Generator's <c>SurfaceClassWriter</c>, which compiles this
/// file in), so the two type a field the same. Textures aren't here: each side has its own texture type.
/// </summary>
internal static class SurfaceFieldTypes
{
	/// <summary>The C# type of a <paramref name="kind"/> field of <paramref name="components"/>; null where there's none.</summary>
	public static string TypeOf( string kind, int components ) => (kind, components) switch
	{
		("float", 1 ) => "float",
		("float", 2 ) => "global::Vector2",
		("float", 3 ) => "global::Vector3",
		("float", 4 ) => "global::Vector4",
		("int", 1 ) => "int",
		("uint", 1 ) => "uint",
		("bool", 1 ) => "bool",
		_ => null,
	};

	/// <summary><paramref name="value"/> as a C# literal of the field's type (<see cref="TypeOf"/>), missing components 0.</summary>
	public static string Literal( string kind, int components, float[] value )
	{
		value ??= [];
		string At( int i ) => Number( i < value.Length ? value[i] : 0 );
		var first = value.Length > 0 ? value[0] : 0;
		if ( float.IsNaN( first ) || float.IsInfinity( first ) ) first = 0;
		return (kind, components) switch
		{
			("float", 1 ) => At( 0 ),
			("float", 2 ) => $"new global::Vector2( {At( 0 )}, {At( 1 )} )",
			("float", 3 ) => $"new global::Vector3( {At( 0 )}, {At( 1 )}, {At( 2 )} )",
			("float", 4 ) => $"new global::Vector4( {At( 0 )}, {At( 1 )}, {At( 2 )}, {At( 3 )} )",
			("bool", _ ) => first != 0 ? "true" : "false",
			("uint", _ ) => ((uint)System.Math.Max( 0f, System.Math.Min( first, uint.MaxValue ) )).ToString( CultureInfo.InvariantCulture ) + "u",
			_ => ((int)first).ToString( CultureInfo.InvariantCulture ),
		};
	}

	/// <summary>A float literal (<c>1.0f</c>); not a number, or infinite, as 0.</summary>
	public static string Number( float value )
	{
		if ( float.IsNaN( value ) || float.IsInfinity( value ) ) value = 0;
		var text = value.ToString( "R", CultureInfo.InvariantCulture );
		return (text.Contains( "." ) || text.Contains( "E" ) ? text : text + ".0") + "f";
	}
}
