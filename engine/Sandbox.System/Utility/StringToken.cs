using System.Collections.Concurrent;
namespace Sandbox;

/// <summary>
/// Strings are commonly converted to tokens in engine, to save space and speed up things like comparisons.
/// We wrap this functionality up in the StringToken struct, because we can apply a bunch of compile time 
/// optimizations to speed up the conversion.
/// </summary>
public struct StringToken : IEquatable<StringToken>
{
	// Unicode case variants can have different native hashes. Cache each input spelling.
	static ConcurrentDictionary<string, uint> Cache = new( StringComparer.Ordinal );
	static ConcurrentDictionary<uint, string> CacheReverse = new();

	public uint Value;

	public bool Equals( StringToken other ) => Value == other.Value;
	public override bool Equals( object obj ) => obj is StringToken other && Value == other.Value;
	public override int GetHashCode() => (int)Value;

	public static bool operator ==( StringToken left, StringToken right ) => left.Value == right.Value;
	public static bool operator !=( StringToken left, StringToken right ) => left.Value != right.Value;

	public StringToken( string value )
	{
		if ( value is null || value.Length == 0 )
			return;

		Value = Cache.GetOrAdd( value, Calculate );
	}

	public StringToken( uint token )
	{
		this.Value = token;
	}

	static public implicit operator StringToken( string value ) => new StringToken( value );

	static uint Calculate( string value )
	{
		if ( value is null ) return 0;
		if ( value.Length == 0 ) return 0;

		var token = value.MurmurHash2( true );
		CacheReverse[token] = value;
		return token;
	}

	/// <summary>
	/// called by interop
	/// </summary>
	internal static uint FindOrCreate( string str )
	{
		return new StringToken( str ).Value;
	}

	internal static string GetValue( uint token )
	{
		if ( CacheReverse.TryGetValue( token, out string val ) )
			return val;

		return null;
	}

	/// <summary>
	/// This is used by codegen. String literals are replaced by this function call, which
	/// avoids having to create or lookup the string token.
	/// </summary>
	public static StringToken Literal( string value, uint token )
	{
		// Development builds keep the spelling, so a name nothing else registered (a misspelled attribute) can still be
		// named by what reads it: the renderer's binding checks. Looked up first: an add takes a lock even when the token is
		// there, and literals are made on every draw
		if ( KeepLiteralNames && value is not null && !CacheReverse.ContainsKey( token ) ) CacheReverse.TryAdd( token, value );
		return new StringToken( token );
	}

	/// <summary>Whether <see cref="Literal"/> keeps each literal's spelling for reverse lookups: the engine's development builds.</summary>
	internal static bool KeepLiteralNames { get; set; }

	internal static bool TryLookup( uint token, out string outVal ) => CacheReverse.TryGetValue( token, out outVal );

	/// <summary>
	/// To allow redirecting in the case where a class has both a string and StringToken version of a method.
	/// We should be able to remove this when we're compiling on demand instead of keeping the string versions around for compatibility.
	/// </summary>
	public class ConvertAttribute : System.Attribute
	{

	}

}
