using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sandbox;

public class CodeArchive
{
	/// <summary>
	/// The name of the compiler
	/// </summary>
	public string CompilerName { get; set; }

	/// <summary>
	/// The compiler's configuration settings
	/// </summary>
	public Compiler.Configuration Configuration { get; set; }

	internal readonly record struct SourceFile( string FilePath, string Text, SyntaxTree Tree = null )
	{
		internal static SourceFile FromTree( SyntaxTree tree ) => new( tree.FilePath, tree.GetText().ToString(), tree );

		internal SyntaxTree GetTree( CSharpParseOptions options ) => Tree ?? CSharpSyntaxTree.ParseText( Text, options, FilePath, Encoding.UTF8 );
	}

	volatile List<SourceFile> _sourceFiles;
	CSharpParseOptions _parseOptions;
	Lazy<List<SyntaxTree>> _syntaxTrees = new( () => [] );

	internal void SetSourceFiles( List<SourceFile> files, CSharpParseOptions options )
	{
		files.Sort( CompareSourceOrder );
		InitializeSources( files, options );
	}

	void InitializeSources( List<SourceFile> files, CSharpParseOptions options )
	{
		_sourceFiles = files;
		_parseOptions = options ?? Configuration.GetParseOptions();

		// Reuse trees parsed during collection. A cache lookup only needs the captured text.
		_syntaxTrees = new( () =>
		{
			var trees = ParseTrees( files );
			_sourceFiles = null;
			return trees;
		} );
	}

	List<SyntaxTree> ParseTrees( List<SourceFile> files )
	{
		var trees = new SyntaxTree[files.Count];
		Parallel.For( 0, files.Count, i => trees[i] = files[i].GetTree( _parseOptions ) );
		return [.. trees];
	}

	// Runtime builds borrow trees for one compilation. Keep just the source for rebuilds and joining clients.
	internal List<SyntaxTree> GetBuildTrees( bool cache ) =>
		!cache && _sourceFiles is { } files ? ParseTrees( files ) : SyntaxTrees;

	// Once the public tree list has been accessed it can be edited by the caller.
	internal IEnumerable<SourceFile> Sources => _sourceFiles ?? SyntaxTrees.Select( SourceFile.FromTree );

	/// <summary>
	/// The syntax trees that should be compiled
	/// </summary>
	public List<SyntaxTree> SyntaxTrees => _syntaxTrees.Value;

	/// <summary>
	/// Hashes of source files, used for incremental compiles. Not serialized right now.
	/// </summary>
	public ConcurrentDictionary<string, ulong> FileHashMap { get; } = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// Represents a file to send to the compiler along with all the code. This is usually
	/// something that the generator turns into code, such as a Razor file.
	/// </summary>
	public record AdditionalFile( string Text, string LocalPath );

	/// <summary>
	/// Additional files that the compiler/generator needs. This is going to be .razor files.
	/// </summary>
	public List<AdditionalFile> AdditionalFiles { get; } = new();

	/// <summary>
	/// Converts the syntax tree paths from physical paths to project local paths
	/// </summary>
	public Dictionary<string, string> FileMap { get; } = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// References that this compiler/generator needs to compile the code
	/// </summary>
	public HashSet<string> References { get; } = new HashSet<string>( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// The version of the code archive
	/// 1005 - Inital version
	/// 1006 - Razor updates. Add razor namespaces on older versions.
	/// 1007 - Razor changed to our own Microsoft.AspNetCore.Components assembly
	/// </summary>
	public long Version { get; set; }


	/// <summary>
	/// If true then we shouldn't automatically add @namespace to razor output, we shouldn't
	/// use the folder namespace structure.
	/// </summary>
	internal bool Version_UsesOldRazorNamespaces => Version < 1007;

	public CodeArchive()
	{
		Version = 1007;
	}

	public CodeArchive( byte[] data ) : this( data, MaxUnpackedSize )
	{
	}

	/// <summary>
	/// Throws if the archive unpacks to more than <paramref name="maxUnpackedSize"/> bytes.
	/// </summary>
	internal CodeArchive( byte[] data, int maxUnpackedSize )
	{
		Deserialize( data, maxUnpackedSize );
	}

	/// <summary>
	/// The most an archive can unpack to. They come from servers too, and the code of a big game is a few MB.
	/// </summary>
	internal const int MaxUnpackedSize = 64 * 1024 * 1024;

	/// <summary>
	/// How many bytes this archive unpacked to, 0 if it wasn't read from any.
	/// </summary>
	internal int UnpackedSize { get; private set; }

	/// <summary>
	/// Serialize to a byte array
	/// </summary>
	public byte[] Serialize() => Serialize( null );

	// Steam updates can leave old source files in the install. Compare the complete build
	// with only those extra paths excluded, without changing what a local edit compiles.
	internal bool MatchesShippedSources( CompilerOutput shipped )
	{
		var paths = shipped.Archive.Sources.Select( file => shipped.Archive.SourcePath( file.FilePath ) )
			.Concat( shipped.Archive.AdditionalFiles.Select( file => file.LocalPath ) )
			.ToHashSet( StringComparer.Ordinal );
		return Serialize( paths ).AsSpan().SequenceEqual( shipped.GetArchiveBytes() );
	}

	byte[] Serialize( HashSet<string> shippedPaths )
	{
		using var scope = Compiler.Profile?.Invoke( "Compiler.SerializeArchive" );
		using var bs = ByteStream.Create( 128 );

		bs.Write( "GMCA" ); // gmod code archive
		bs.Write( Version ); // version

		bs.Write( CompilerName );
		var json = CodeArchiveJson.Default;
		bs.WriteArray( JsonSerializer.SerializeToUtf8Bytes( Configuration, json.Configuration ) );
		bs.WriteArray( JsonSerializer.SerializeToUtf8Bytes( References.Order( StringComparer.Ordinal ).ToArray(), json.StringArray ) );

		var files = Sources.ToList();
		files.Sort( CompareSourceOrder );

		var fileMap = new Dictionary<string, string>();
		var sources = new List<AdditionalFile>( files.Count );
		var seen = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var file in files )
		{
			var localPath = SourcePath( file.FilePath );
			if ( shippedPaths is not null && !shippedPaths.Contains( localPath ) ) continue;
			var path = file.FilePath == Generator.Processor.CompilerExtraPath ? file.FilePath : localPath;
			if ( !seen.Add( path ) )
			{
				// Two source roots can contain the same filename. Keep a distinct tree path for Roslyn.
				path = $"/.obj/sources/{sources.Count}/{localPath}";
			}

			if ( path != localPath )
				fileMap.Add( path, localPath );

			sources.Add( new( file.Text, path ) );
		}

		var additional = AdditionalFiles.Select( file => file with { LocalPath = PortablePath( file.LocalPath ) } )
			.Where( file => shippedPaths is null || !file.LocalPath.EndsWith( ".razor", StringComparison.OrdinalIgnoreCase ) || shippedPaths.Contains( file.LocalPath ) )
			.OrderBy( file => file.LocalPath, StringComparer.Ordinal )
			.ThenBy( file => file.Text, StringComparer.Ordinal )
			.ToList();

		bs.WriteArray( JsonSerializer.SerializeToUtf8Bytes( sources, json.ListAdditionalFile ) );
		bs.WriteArray( JsonSerializer.SerializeToUtf8Bytes( additional, json.ListAdditionalFile ) );
		bs.WriteArray( JsonSerializer.SerializeToUtf8Bytes( fileMap, json.DictionaryStringString ) );

		using var compressedBs = bs.Compress();
		var bytes = compressedBs.ToArray();
		bytes[9] = 255; // Gzip's OS field is platform-specific. Use the portable "unknown" value.
		return bytes;
	}

	// Partial type initializers depend on tree order. Use the same order for local builds and archives.
	int CompareSourceOrder( SourceFile a, SourceFile b )
	{
		var order = string.CompareOrdinal( SourcePath( a.FilePath ), SourcePath( b.FilePath ) );
		return order != 0 ? order : string.CompareOrdinal( a.Text, b.Text );
	}

	string SourcePath( string path ) => PortablePath( FileMap.GetValueOrDefault( path, path ) );

	static string PortablePath( string path )
	{
		path = path.Replace( '\\', '/' );
		if ( path != Generator.Processor.CompilerExtraPath && (path.StartsWith( '/' ) || path is [_, ':', ..]) )
			throw new InvalidOperationException( $"Missing project-relative archive path for '{path}'" );

		return path;
	}

	/// <summary>
	/// Deserialize from a byte array
	/// </summary>
	internal void Deserialize( byte[] data, int maxUnpackedSize = MaxUnpackedSize )
	{
		using var compressed = ByteStream.CreateReader( data );
		using var bs = compressed.Decompress( maxUnpackedSize );
		UnpackedSize = bs.Length;

		var ident = bs.Read<string>();
		if ( ident != "GMCA" ) throw new Exception( "Invalid archive" );

		Version = bs.Read<long>();
		if ( Version < 1005 ) throw new Exception( "Invalid archive version" );
		if ( Version > 1007 ) throw new Exception( "Invalid archive version" );

		CompilerName = bs.Read<string>();
		Configuration = JsonSerializer.Deserialize<Compiler.Configuration>( bs.Read<string>() );

		// parse the syntaxtree's using the same options as the creator
		var parseOptions = Configuration.GetParseOptions();

		References.Clear();
		var references = JsonSerializer.Deserialize<List<string>>( bs.Read<string>() );
		foreach ( string reference in references )
		{
			// 7th June 2025 - We removed Sandbox.Game, which held the scene and ui systems. They're in engine now.
			if ( reference.Equals( "Sandbox.Game", StringComparison.OrdinalIgnoreCase ) ) continue;

			References.Add( reference );
		}

		// 14th Nov 2025 - Older archives didn't reference Microsoft.AspNetCore.Components, but they should now.
		if ( Version < 1007 )
		{
			References.Add( "Microsoft.AspNetCore.Components" );
		}

		var sources = JsonSerializer.Deserialize<List<AdditionalFile>>( bs.Read<string>() )
			.Select( file => new SourceFile( file.LocalPath, file.Text ) ).ToList();

		AdditionalFiles.Clear();
		var additionalFiles = JsonSerializer.Deserialize<List<AdditionalFile>>( bs.Read<string>() );
		foreach ( var file in additionalFiles )
		{
			AdditionalFiles.Add( file );
		}

		var fileMap = JsonSerializer.Deserialize<Dictionary<string, string>>( bs.Read<string>() );
		FileMap.Clear();
		foreach ( (string k, string v) in fileMap )
		{
			FileMap[k] = v;
		}

		if ( Version < 1006 )
		{
			// In archives previous to 1006 we didn't define a global using for global using Microsoft.AspNetCore.Components
			// and after that we moved the razor stuff into that namespace to be compatible with visual studio.
			sources.Add( new( "__gen_RazorNamespace.cs", "global using Microsoft.AspNetCore.Components; \nglobal using Microsoft.AspNetCore.Components.Rendering;\n" ) );
		}

		// Preserve the sender's tree order and parse options, including for a subsequent rebuild.
		InitializeSources( sources, parseOptions );
	}
}

[JsonSourceGenerationOptions( GenerationMode = JsonSourceGenerationMode.Serialization )]
[JsonSerializable( typeof( Compiler.Configuration ) )]
[JsonSerializable( typeof( string[] ) )]
[JsonSerializable( typeof( List<CodeArchive.AdditionalFile> ) )]
[JsonSerializable( typeof( Dictionary<string, string> ) )]
internal partial class CodeArchiveJson : JsonSerializerContext { }
