using System.IO;

namespace Sandbox.ShaderCompiler;

/// <summary>
/// Which format a shader file is, told by its content, never its name: a <c>.shader</c> may be a VFX source (the legacy
/// format) or a Slang one, and a <c>.shader_c</c> a vfx resource file (a VCS container) or a Slang compile
/// (<see cref="SlangOutput"/>, <c>SLGC</c>). Every place that picks a route by extension asks here: a
/// Slang shader is a <c>.shader</c>, as a VFX one is.
/// </summary>
public static class ShaderFormat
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

	/// <summary>
	/// What a shader file is, by its extension and, for a <c>.shader</c>, its content: the one rule every route asks
	/// (docs/reference/shaders.md, "File kinds").
	/// </summary>
	public static ShaderFileKind Classify( string path )
	{
		if ( string.IsNullOrEmpty( path ) ) return ShaderFileKind.None;
		if ( path.EndsWith( ".shader", StringComparison.OrdinalIgnoreCase ) )
			return !File.Exists( path ) ? ShaderFileKind.None : IsVfxSourceFile( path ) ? ShaderFileKind.Vfx : ShaderFileKind.Slang;
		if ( path.EndsWith( ".slang", StringComparison.OrdinalIgnoreCase ) ) return ShaderFileKind.SlangModule;
		if ( path.EndsWith( ".slangh", StringComparison.OrdinalIgnoreCase ) ) return ShaderFileKind.SlangHeader;
		return ShaderFileKind.None;
	}

	/// <summary>What <paramref name="text"/>, a <c>.shader</c>'s content, is: <see cref="ShaderFileKind.Vfx"/> or <see cref="ShaderFileKind.Slang"/>.</summary>
	public static ShaderFileKind ClassifyShaderText( string text ) => IsVfxSource( text ) ? ShaderFileKind.Vfx : ShaderFileKind.Slang;

	/// <summary>
	/// Whether a content folder is the engine's own (<c>game/core</c>, with the engine's pass headers): its shaders are all
	/// Slang, so a VFX <c>.shader</c> there is left from an older engine and stands in front of no module.
	/// </summary>
	public static bool IsEngineContent( string root ) => File.Exists( Path.Combine( root, "shaders", "sbox", "pass.slangh" ) );

	static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> engineFolders = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// Whether the shader file at <paramref name="path"/> is one of the engine's own: under the engine's shaders folder (the one
	/// with the engine's pass headers, <c>game/core/shaders</c>). Only those may declare their GPU-driven form themselves
	/// (<see cref="PassModule.GeneratesGpuDriven"/>); the file needn't exist.
	/// </summary>
	public static bool IsEngineShader( string path )
	{
		if ( string.IsNullOrEmpty( path ) ) return false;
		var folder = Path.GetDirectoryName( Path.GetFullPath( path ) );
		return folder is not null && engineFolders.GetOrAdd( folder, static f =>
		{
			for ( var at = f; at is not null; at = Path.GetDirectoryName( at ) )
			{
				if ( File.Exists( Path.Combine( at, "sbox", "pass.slangh" ) ) ) return true;
			}

			return false;
		} );
	}

	/// <summary>Whether the file at <paramref name="path"/> is a Slang source: it exists and isn't a VFX source.</summary>
	public static bool IsSlangSourceFile( string path ) => File.Exists( path ) && !IsVfxSourceFile( path );

	/// <summary>Whether a compiled file starting with <paramref name="start"/> is a Slang compile (<c>SLGC</c>) rather than a vfx resource.</summary>
	public static bool IsSlangCompiled( ReadOnlySpan<byte> start ) => start.Length >= 4 && start[0] == (byte)'S' && start[1] == (byte)'L' && start[2] == (byte)'G' && start[3] == (byte)'C';

	/// <summary>Whether the compiled file at <paramref name="path"/> is a Slang compile (<see cref="IsSlangCompiled"/>); false when it can't be read.</summary>
	public static bool IsSlangCompiledFile( string path )
	{
		try
		{
			if ( !File.Exists( path ) ) return false;
			using var stream = File.OpenRead( path );
			Span<byte> start = stackalloc byte[4];
			return stream.Read( start ) == 4 && IsSlangCompiled( start );
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			return false;
		}
	}

	/// <summary>
	/// The module sources in <paramref name="folder"/>: every <c>.shader</c>, Slang or VFX (a VFX one is the module it converts
	/// to, <see cref="ModuleText"/>). A <c>.slang</c> is a module others import, compiled only through what imports it, so it
	/// isn't one. Nothing when the folder doesn't exist.
	/// </summary>
	public static IEnumerable<string> ModuleSources( string folder, SearchOption option = SearchOption.TopDirectoryOnly )
	{
		if ( !Directory.Exists( folder ) ) return [];
		return Directory.GetFiles( folder, "*.shader", option );
	}

	/// <summary>
	/// The module a <c>.shader</c>'s text stands for: a Slang one's text as it is, a compute, graphics pass or post-process
	/// module's lowered to the pass-module declarations (<see cref="PassSyntax.Lower"/>), a VFX one's as the standalone module
	/// it converts to (<see cref="PassConverter.ConvertStandalone"/>), named for <paramref name="path"/>. Every route that reads
	/// a <c>.shader</c> as a module reads it through here. Throws <see cref="ShaderCompileException"/> with the typed module's
	/// problems, or <see cref="PassConverter.Refuse"/>'s reason for a VFX one it doesn't convert.
	/// </summary>
	public static string ModuleText( string path, string text )
	{
		if ( PassSyntax.KindOf( text ) is not null ) return PassSyntax.Lower( path, text );
		if ( !IsVfxSource( text ) ) return text;
		if ( PassConverter.Refuse( text ) is { } why ) throw new ShaderCompileException( path, $"This VFX shader can't be compiled: {why}" );
		return PassConverter.ConvertStandalone( text, Path.GetFileNameWithoutExtension( path ) );
	}

	/// <summary>
	/// The module source of a shader named by any of its paths (<c>x.shader</c>, <c>x.shader_c</c>): its <c>.shader</c>, Slang
	/// or VFX (<see cref="ModuleText"/>), when it's there; null otherwise. A <c>.slang</c> beside it is a module, never the shader.
	/// </summary>
	public static string ModuleSourceBeside( string path )
	{
		var name = path.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) ? path[..^2] : path;
		var shader = Path.ChangeExtension( name, ".shader" );
		return File.Exists( shader ) ? shader : null;
	}

	/// <summary>
	/// The Slang shaders in <paramref name="folder"/>: every <c>.shader</c> that's Slang by content (<see cref="Classify"/>;
	/// a VFX one isn't). A <c>.slang</c> is a module, compiled only through what imports it, so it isn't one. Nothing when
	/// the folder doesn't exist.
	/// </summary>
	public static IEnumerable<string> SlangSources( string folder, SearchOption option = SearchOption.TopDirectoryOnly )
	{
		if ( !Directory.Exists( folder ) ) return [];
		return Directory.GetFiles( folder, "*.shader", option ).Where( IsSlangSourceFile );
	}

	/// <summary>
	/// The Slang compiles in <paramref name="folder"/> shipped without their source (a package's): every <c>.shader_c</c>
	/// that's a Slang compile by content (<c>SLGC</c>) with no <c>.shader</c> beside it, and every <c>.slang_c</c> (what a
	/// Slang shader compiled to before shaders were <c>.shader</c> files, read as it is) with no <c>.slang</c>, no
	/// <c>.shader</c> and no Slang <c>.shader_c</c> beside it: with either of the last, it's that shader's stale compile
	/// (<see cref="IsStaleSlangCompile"/>). The compiled files' paths; nothing when the folder doesn't exist.
	/// </summary>
	public static IEnumerable<string> CompiledAlone( string folder, SearchOption option = SearchOption.TopDirectoryOnly )
	{
		if ( !Directory.Exists( folder ) ) return [];
		var older = Directory.GetFiles( folder, "*.slang" + SlangOutput.Suffix, option )
			.Where( f => !File.Exists( f[..^SlangOutput.Suffix.Length] ) && !File.Exists( ShaderOf( f ) ) && !IsSlangCompiledFile( ShaderOf( f ) + SlangOutput.Suffix ) );
		return older.Concat( Directory.GetFiles( folder, "*.shader" + SlangOutput.Suffix, option ).Where( f => !File.Exists( f[..^SlangOutput.Suffix.Length] ) && IsSlangCompiledFile( f ) ) );
	}

	/// <summary>The <c>.shader</c> a <c>name.slang_c</c> from before the rename stands for: <c>name.shader</c>.</summary>
	static string ShaderOf( string slangCompiled ) => slangCompiled[..^(".slang" + SlangOutput.Suffix).Length] + ".shader";

	/// <summary>
	/// Whether <paramref name="path"/> is a <c>name.slang_c</c> left from before shaders were <c>.shader</c> files beside what
	/// replaced it: its shader's Slang <c>name.shader</c>, or that shader's Slang compile <c>name.shader_c</c> (a converted
	/// surface's, which has no source). Nothing reads it, and the build deletes it.
	/// </summary>
	public static bool IsStaleSlangCompile( string path ) =>
		path.EndsWith( ".slang" + SlangOutput.Suffix, StringComparison.OrdinalIgnoreCase ) && !File.Exists( path[..^SlangOutput.Suffix.Length] )
		&& (IsSlangSourceFile( ShaderOf( path ) ) || IsSlangCompiledFile( ShaderOf( path ) + SlangOutput.Suffix ));

	/// <summary>
	/// Whether the file at <paramref name="path"/> is a Slang compile by its name and content: a <c>.shader_c</c> starting
	/// <c>SLGC</c>, or a <c>.slang_c</c> from before shaders were <c>.shader</c> files that isn't stale (<see cref="IsStaleSlangCompile"/>).
	/// </summary>
	public static bool IsSlangCompiledPath( string path ) =>
		(path.EndsWith( ".slang" + SlangOutput.Suffix, StringComparison.OrdinalIgnoreCase ) && !IsStaleSlangCompile( path ))
		|| (path.EndsWith( ".shader" + SlangOutput.Suffix, StringComparison.OrdinalIgnoreCase ) && IsSlangCompiledFile( path ));

	/// <summary>
	/// Whether the file at <paramref name="path"/> is Slang source by its name and content: a <c>.slang</c> or <c>.slangh</c>,
	/// or a <c>.shader</c> that isn't a VFX source.
	/// </summary>
	public static bool IsSlangSourcePath( string path ) =>
		path.EndsWith( ".slang", StringComparison.OrdinalIgnoreCase ) || path.EndsWith( ".slangh", StringComparison.OrdinalIgnoreCase )
		|| (path.EndsWith( ".shader", StringComparison.OrdinalIgnoreCase ) && IsSlangSourceFile( path ));

	/// <summary>
	/// The shader name a Slang file stands for, <c>x.shader</c>, from its source or compile (<c>x.slang</c>,
	/// <c>x.slang_c</c>, <c>x.shader</c>, <c>x.shader_c</c>); anything else as it is.
	/// </summary>
	public static string ShaderNameOf( string path )
	{
		foreach ( var extension in (ReadOnlySpan<string>)[".slang" + SlangOutput.Suffix, ".shader" + SlangOutput.Suffix, ".slang", ".shader"] )
			if ( path.EndsWith( extension, StringComparison.OrdinalIgnoreCase ) ) return path[..^extension.Length] + ".shader";
		return path;
	}

	/// <summary>
	/// The Slang source of a shader named by any of its paths (<c>x.shader</c>, <c>x.shader_c</c>): the <c>.shader</c> when
	/// it isn't a VFX source; null otherwise. A <c>.slang</c> beside it is a module, never the shader.
	/// </summary>
	public static string SlangSourceBeside( string path )
	{
		var name = path.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) ? path[..^2] : path;
		var shader = Path.ChangeExtension( name, ".shader" );
		return IsSlangSourceFile( shader ) ? shader : null;
	}
}

/// <summary>What a shader file is (<see cref="ShaderFormat.Classify"/>).</summary>
public enum ShaderFileKind
{
	/// <summary>Not a shader file, or a <c>.shader</c> that isn't there.</summary>
	None,

	/// <summary>A <c>.shader</c> with top-level vfx blocks: the legacy format, compiled by vfx into a resource <c>.shader_c</c>.</summary>
	Vfx,

	/// <summary>Any other <c>.shader</c>: a Slang shader (a surface, raw material module, pass or standalone module), compiled into an <c>SLGC</c> <c>.shader_c</c>.</summary>
	Slang,

	/// <summary>A <c>.slang</c>: a module other Slang files <c>import</c>, compiled only through what imports it.</summary>
	SlangModule,

	/// <summary>A <c>.slangh</c>: a header for <c>#include</c>.</summary>
	SlangHeader,
}
