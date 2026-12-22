using System.IO;
using System.Text.RegularExpressions;

namespace Borealis.Slang;

// SboxBuild compiles these rules and SlangHeaders directly so checking includes needs no engine assemblies.
public static partial class LegacyShaders
{
	/// <summary>The folder's name under the engine's shaders folder.</summary>
	public const string Folder = "legacy";
}

public static partial class PassSyntax
{
	/// <summary>
	/// The header a kind's import stands for (<c>sbox.pass.v1</c> is <c>sbox/pass/v1.slangh</c>), or null for any other
	/// module name.
	/// </summary>
	public static string ImportHeader( string module ) => KindModule().Match( module ) is { Success: true } m ? $"sbox/{m.Groups["kind"].Value}/v{m.Groups["level"].Value}.slangh" : null;

	[GeneratedRegex( @"^sbox\.(?<kind>compute|pass|post)\.v(?<level>\d+)$" )]
	private static partial Regex KindModule();
}

public static partial class ShaderFormat
{
	/// <summary>
	/// The names of vfx's top-level blocks (src/vfx's parser): a line starting with one of these and a brace, at brace depth
	/// zero, makes a <c>.shader</c> a VFX source.
	/// </summary>
	public static readonly IReadOnlySet<string> VfxBlocks = new HashSet<string>( StringComparer.Ordinal )
	{
		"HEADER", "MODES", "FEATURES", "COMMON", "VS", "PS", "GS", "HS", "DS", "CS", "RTX", "PS_RTX", "PS_RENDER_STATE",
	};

	static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> vfxBlockLookup = ((HashSet<string>)VfxBlocks).GetAlternateLookup<ReadOnlySpan<char>>();

	/// <summary>
	/// Whether <paramref name="text"/> is a VFX source: it has a top-level vfx block (<see cref="VfxBlocks"/>: <c>HEADER</c>,
	/// <c>MODES</c>, <c>FEATURES</c>, <c>COMMON</c>, <c>VS</c>, <c>PS</c>, <c>CS</c>...), a block name starting a line at
	/// brace depth zero, outside comments and strings, followed by <c>{</c>. No Slang file can start a statement with one of
	/// those names and a brace, so anything else (a Slang shader, or blank text) isn't one.
	/// </summary>
	public static bool IsVfxSource( string text )
	{
		if ( string.IsNullOrEmpty( text ) ) return false;
		var depth = 0;
		for ( int i = 0; i < text.Length; i++ )
		{
			var c = text[i];
			if ( c == '/' && i + 1 < text.Length && text[i + 1] == '/' )
			{
				i = text.IndexOf( '\n', i );
				if ( i < 0 ) return false;
				continue;
			}

			if ( c == '/' && i + 1 < text.Length && text[i + 1] == '*' )
			{
				i = text.IndexOf( "*/", i + 2, StringComparison.Ordinal );
				if ( i < 0 ) return false;
				i++;
				continue;
			}

			if ( c == '"' )
			{
				while ( ++i < text.Length && text[i] != '"' && text[i] != '\n' ) if ( text[i] == '\\' ) i++;
				continue;
			}

			if ( c == '{' ) depth++;
			else if ( c == '}' ) depth = Math.Max( 0, depth - 1 );
			else if ( depth == 0 && char.IsLetter( c ) && (i == 0 || !IsWord( text[i - 1] )) )
			{
				var end = i;
				while ( end < text.Length && IsWord( text[end] ) ) end++;
				var word = text.AsSpan( i, end - i );
				if ( vfxBlockLookup.Contains( word ) && StartsLine( text, i ) )
				{
					var after = end;
					while ( after < text.Length && char.IsWhiteSpace( text[after] ) ) after++;
					if ( after < text.Length && text[after] == '{' ) return true;
				}

				i = end - 1;
			}
		}

		return false;
	}

	static bool IsWord( char c ) => char.IsLetterOrDigit( c ) || c == '_';

	/// <summary>Whether only spaces come before <paramref name="at"/> on its line (<c>struct PS {</c> isn't a block).</summary>
	static bool StartsLine( string text, int at )
	{
		for ( int i = at - 1; i >= 0; i-- )
		{
			if ( text[i] == '\n' ) return true;
			if ( text[i] is not (' ' or '\t' or '\r') ) return false;
		}

		return true;
	}

	// Each file's answer while it's unchanged (same size and write time): the asset system and every lookup ask about the
	// same files over and over
	static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Length, DateTime Written, bool Vfx)> vfxFiles = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// Whether the file at <paramref name="path"/> is a VFX source (<see cref="IsVfxSource"/>); false when it can't be read.
	/// Read once while it's unchanged.
	/// </summary>
	public static bool IsVfxSourceFile( string path )
	{
		try
		{
			var info = new FileInfo( path );
			if ( !info.Exists ) return false;
			var (length, written) = (info.Length, info.LastWriteTimeUtc);
			if ( vfxFiles.TryGetValue( path, out var known ) && known.Length == length && known.Written == written ) return known.Vfx;
			var vfx = IsVfxSource( File.ReadAllText( path ) );
			vfxFiles[path] = (length, written, vfx);
			return vfx;
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException )
		{
			return false;
		}
	}

	/// <summary>Whether the file at <paramref name="path"/> is a Slang source: it exists and isn't a VFX source.</summary>
	public static bool IsSlangSourceFile( string path ) => File.Exists( path ) && !IsVfxSourceFile( path );
}
