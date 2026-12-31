using System.IO.Hashing;
using Sandbox.AssetCompiler.Resources;

namespace Sandbox.AssetCompiler;

public enum CompileSeverity
{
	Warning,
	Error,
}

/// <param name="Source">The file it's about.</param>
/// <param name="Node">For a model, the id of the node it's about, which its editor selects.</param>
public sealed record CompileMessage( CompileSeverity Severity, string Source, string Text, string Node = null );

/// <param name="Mod">The mount it belongs in.</param>
/// <param name="Path">Its path there, with _c.</param>
/// <param name="Info">What it was built from.</param>
/// <param name="InputPaths">Full paths of its inputs, in the order <paramref name="Info"/> has them and then its other inputs.</param>
/// <param name="IsChild">Made by the compile of another asset.</param>
public sealed record CompiledOutput( string Mod, string Path, byte[] Data, EditInfo Info, IReadOnlyList<string> InputPaths, bool IsChild );

/// <param name="Source">Full path of the source whose compiled file is read.</param>
/// <param name="Compiled">Full path of that file, or null if there's none yet.</param>
/// <param name="OrderOnly">Built first, but a change to it doesn't make the reader out of date.</param>
public sealed record CompiledRead( string Source, string Compiled, bool OrderOnly );

/// <summary>
/// A resource a compile needs made from <paramref name="Data"/>, which whoever runs the compile makes as an asset of its own.
/// Assets that need the same one share it.
/// </summary>
/// <param name="Source">Full path it's compiled as. No file is there.</param>
public sealed record DeclaredChild( string Source, byte[] Data );

/// <summary>A special dependency that stands for reading <paramref name="Path"/>: that file isn't an input itself.</summary>
public sealed record CoveredRead( string Path, EditSpecial Special );

/// <summary>What the program running the compiles adds to them: the compilers its own code and its projects' have.</summary>
public interface ICompileHost
{
	/// <summary>The compiler for sources with this extension (without the dot) that nothing here compiles, or null.</summary>
	TypeCompiler Find( string extension );

	/// <summary>
	/// Compiles a source before its type's compiler does. False leaves the rest to that one, which adds to what's been written.
	/// </summary>
	bool Compile( CompileContext context );

	/// <summary>What a special dependency none of the compilers here know comes to now, or null.</summary>
	uint? Fingerprint( string compiler, string name, uint data );

	/// <summary>
	/// What models can have by this name as game data or a break command, or null if nothing defines it. Compiles ask on their
	/// own threads.
	/// </summary>
	GameDataClass FindGameData( string name ) => null;
}

public sealed record CompileOptions
{
	public required ContentMounts Mounts { get; init; }

	public CompilerSet Compilers { get; init; } = CompilerSet.Default;

	public ICompileHost Host { get; init; }

	/// <summary>
	/// Generated resources that can be shared are declared (<see cref="CompileSession.Declared"/>) for the caller to compile
	/// once, rather than compiled with each asset that needs them.
	/// </summary>
	public bool DeclareChildren { get; init; }

	/// <summary>
	/// The caller keeps what compiled files don't say they depend on (<see cref="CompileSession.Covered"/>). Without it
	/// that's an input like any other.
	/// </summary>
	public bool KeepsCovered { get; init; }

	/// <summary>Leave a child's compiled file as it is when it's what compiling the child again would make.</summary>
	public bool KeepCurrentChildren { get; init; }

	/// <summary>Only find out what other assets' compiled files the compile would read.</summary>
	public bool Describing { get; init; }

	/// <summary>Compile settings by name, as given on a command line ("maxcompiledtextureres").</summary>
	public IReadOnlyDictionary<string, string> Arguments { get; init; } = new Dictionary<string, string>();

	/// <summary>
	/// A file's bytes by its full path when they aren't what's on disk (edits that aren't saved, outputs that aren't
	/// published). Null for the file itself.
	/// </summary>
	public Func<string, byte[]> Overlay { get; init; }

	public CancellationToken Token { get; init; }

	/// <summary>The compiler for a source file, by its extension with or without the dot. Null if nothing compiles it.</summary>
	public TypeCompiler CompilerFor( string extension )
	{
		extension = extension?.TrimStart( '.' ) ?? "";
		return Compilers.ForExtension( extension ) ?? Host?.Find( extension );
	}

	/// <summary>What a special dependency comes to now, or null if nothing can say, so what has it is out of date.</summary>
	public uint? Fingerprint( string compiler, string name, uint data ) => Compilers.Fingerprint( compiler, name, data ) ?? Host?.Fingerprint( compiler, name, data );
}

/// <summary>
/// One asset's compile: the file it was asked for and the children that one makes. Nothing is written to disk; the outputs
/// are the caller's to publish.
/// </summary>
public sealed class CompileSession( CompileOptions options )
{
	internal const string CompiledReadsCompiler = "ResourceCompiler", CompiledReadsName = "Compiled reads recorded";
	internal const uint CompiledReadsVersion = 1;

	readonly Lock sync = new();
	readonly List<CompiledOutput> outputs = [];
	readonly List<CompileMessage> messages = [];
	readonly List<CompiledRead> reads = [];
	readonly List<DeclaredChild> declared = [];
	readonly List<CoveredRead> covered = [];

	/// <summary>Marks a file whose edit info lists the compiled files it read, which old ones don't.</summary>
	internal static bool IsCompiledReadsMarker( string compiler, string name ) =>
		string.Equals( compiler, CompiledReadsCompiler, StringComparison.OrdinalIgnoreCase ) && name == CompiledReadsName;

	public CompileOptions Options { get; } = options;

	/// <summary>Files to write, children first.</summary>
	public IReadOnlyList<CompiledOutput> Outputs => outputs;

	public IReadOnlyList<CompileMessage> Messages => messages;

	/// <summary>The other assets' compiled files it reads.</summary>
	public IReadOnlyList<CompiledRead> Reads => reads;

	/// <summary>Resources it needs that the caller makes (<see cref="CompileOptions.DeclareChildren"/>).</summary>
	public IReadOnlyList<DeclaredChild> Declared => declared;

	public IReadOnlyList<CoveredRead> Covered => covered;

	public bool Failed { get; private set; }

	/// <summary>Nothing was compiled, as another source file that makes the same asset comes before this one.</summary>
	public bool Skipped { get; private set; }

	/// <summary>
	/// Compiles a source by its full path, or by its path in the mounts. An <paramref name="input"/> is compiled in place of
	/// the file's bytes, which don't have to exist.
	/// </summary>
	/// <param name="input">What to compile instead of the file.</param>
	/// <param name="inputFingerprint">The number that stands for <paramref name="input"/> in the compiled file. Its checksum if zero.</param>
	/// <param name="asChild">Compile it as the asset that declared it would have (<see cref="DeclaredChild"/>).</param>
	public bool Compile( string source, byte[] input = null, uint inputFingerprint = 0, bool asChild = false )
	{
		var file = Options.Mounts.Locate( source, null );
		var compiler = Options.CompilerFor( Path.GetExtension( file.FullPath ) );
		if ( compiler is null )
		{
			Report( new CompileMessage( CompileSeverity.Error, file.FullPath, $"Nothing compiles {Path.GetExtension( file.FullPath )} files" ) );
			return false;
		}

		var alternatives = input is null ? Alternatives( compiler, file ) : [];
		if ( alternatives.Select( Options.Mounts.Find ).FirstOrDefault( x => x is not null ) is { } first && !SamePath( first.FullPath, file.FullPath ) )
		{
			Skipped = true;
			return true;
		}

		if ( inputFingerprint == 0 && input is not null ) inputFingerprint = Checksum( input );
		return new CompileContext( this, null, compiler, file, input, inputFingerprint, asChild ).Run( alternatives );
	}

	/// <summary>
	/// The files that could make the same asset as <paramref name="file"/>, by their paths in the mounts: the first that's
	/// there does. None if it's the only one there could be.
	/// </summary>
	static IReadOnlyList<string> Alternatives( TypeCompiler compiler, ContentFile file )
	{
		if ( compiler.SourceExtensions.Count == 0 || file.Mod is null ) return [];
		return [.. compiler.SourceExtensions.Prepend( compiler.Extension ).Distinct().Select( x => Path.ChangeExtension( file.RelativePath, x ) )];
	}

	static bool SamePath( string a, string b ) => string.Equals( a.Replace( '\\', '/' ), b.Replace( '\\', '/' ), StringComparison.OrdinalIgnoreCase );

	internal void Report( CompileMessage message )
	{
		lock ( sync )
		{
			messages.Add( message );
			Failed |= message.Severity == CompileSeverity.Error;
		}
	}

	internal void Add( CompiledOutput output )
	{
		lock ( sync ) outputs.Add( output );
	}

	internal void Add( CompiledRead read )
	{
		lock ( sync )
		{
			if ( !reads.Contains( read ) ) reads.Add( read );
		}
	}

	internal void Add( DeclaredChild child )
	{
		lock ( sync )
		{
			if ( !declared.Exists( x => SamePath( x.Source, child.Source ) ) ) declared.Add( child );
		}
	}

	internal void Add( CoveredRead read )
	{
		lock ( sync )
		{
			if ( !covered.Contains( read ) ) covered.Add( read );
		}
	}

	/// <summary>A compiled file this session has already made, which reads find before a published one.</summary>
	internal CompiledOutput FindOutput( string path )
	{
		lock ( sync ) return outputs.FindLast( x => string.Equals( x.Path, path, StringComparison.OrdinalIgnoreCase ) );
	}

	internal byte[] ReadFile( string fullPath ) => Options.Overlay?.Invoke( fullPath ) ?? File.ReadAllBytes( fullPath );

	internal bool FileExists( ContentFile file ) => file is not null && File.Exists( file.FullPath );

	/// <summary>How inputs are checked: the low half of XXH3.</summary>
	public static uint Checksum( ReadOnlySpan<byte> data ) => (uint)XxHash3.HashToUInt64( data );
}
